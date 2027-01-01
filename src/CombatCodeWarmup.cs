using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Combat;

namespace Sts2PerfCompatFix {
    // Workers keep their current ticket while parked. Only workers wait, never
    // the main thread. Closing the queue wakes lanes parked by a reduced budget.
    internal sealed class CompileBudget {
        private readonly object sync = new object();
        private volatile int limit;
        private volatile bool closed, drained;
        internal void Set(int value) {
            if (value == limit || closed) return;
            lock (sync) {
                if (closed) return;
                limit = value;
                if (value > 0) Monitor.PulseAll(sync);
            }
        }
        internal bool Wait(int lane) {
            if (closed || (drained && lane != 0)) return false;
            if (lane < limit) return true;
            lock (sync) {
                while (!closed && !(drained && lane != 0) && lane >= limit) Monitor.Wait(sync);
                return !closed && !(drained && lane != 0);
            }
        }
        internal void Drain() {
            lock (sync) {
                drained = true;
                Monitor.PulseAll(sync);
            }
        }
        internal void Close() {
            lock (sync) {
                closed = true;
                Monitor.PulseAll(sync);
            }
        }
    }

    internal static class CombatCodeWarmup {
        private static volatile bool _finished, _started;
        private static readonly CompileBudget Budget = new CompileBudget();
        private static int _pauses, _resumes;
        private static bool _paused;
        private static double _idleSince, _retryAfter, _lastFrame;
        private static string _summary;
        private static volatile string _result;

        internal static int Slots(int maximum, bool combat, bool loading, bool inRun, double stableMs) {
            if (combat) return 0;
            if (inRun || stableMs < 150) return 1;
            // Leave one lane for the engine while Common is loading.
            return loading ? Math.Max(1, maximum - 1) : maximum;
        }

        // Called by existing combat setup hooks, also checked every frame for
        // setups that do not use the standard patches. Already running JIT calls
        // finish naturally. Never interrupt CLR internals.
        internal static void PauseForCombat() {
            TemporaryTimers.CombatStarted();
            if (_finished || !_started || _result != null) return;
            Budget.Set(0);
        }

        internal static bool WaitForSlot(int lane) { return Budget.Wait(lane); }
        internal static void DrainPeers() { Budget.Drain(); }

        internal static void Shutdown() {
            Budget.Close();
            if (!_finished && _result == null && _started &&
                Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                try { Godot.GD.Print("[Sts2PerfCompatFix] CodeWarmup interrupted at shutdown pauses=" + _pauses); }
                catch (Exception) { }
            }
        }

        internal static void Pump(double now) {
            if (_finished || now < _retryAfter || Stopping) return;
            string completed = _result;
            if (completed != null) {
                _finished = true;
                Diagnostics.EnqueueNote(completed);
                Godot.GD.Print("[Sts2PerfCompatFix] " + (_summary ?? completed) +
                    " pauses=" + _pauses + " resumes=" + _resumes);
                return;
            }
            int slots;
            try {
                if (!_started) {
                    var game = NGame.Instance;
                    if (game == null || !Godot.GodotObject.IsInstanceValid(game)) return;
                    var startup = game.GameStartupComplete;
                    if (startup == null || !startup.IsCompletedSuccessfully) return;
                }
                var combat = CombatManager.Instance;
                bool fighting = WarmupActivityGate.CombatSetupDepth > 0 ||
                    (combat != null && (combat.IsInProgress || combat.IsStarting)) ||
                    SpirePokerVfxWarmup.IsCombatRoomActiveSafe();
                var run = RunManager.Instance;
                bool inRun = run != null && (run.IsInProgress || run.IsChangingRooms);
                bool loading = !fighting && !inRun && SpirePokerVfxWarmup.IsAssetLoaderBusy();
                if (fighting || inRun || _idleSince == 0 || now - _lastFrame > 25) _idleSince = now;
                _lastFrame = now;
                slots = Slots(CommonPreparation.WorkerCount(Environment.ProcessorCount),
                    fighting, loading, inRun, now - _idleSince);
            } catch (Exception) {
                Budget.Set(0);
                _retryAfter = now + 100;
                return;
            }
            if ((slots == 0) != _paused) {
                _paused = slots == 0;
                if (_paused) _pauses++; else _resumes++;
                Godot.GD.Print("[Sts2PerfCompatFix] CodeWarmup " + (_paused ? "paused for combat" : "resumed"));
            }
            Budget.Set(slots);
            if (_started) return;
            try {
                Module module = typeof(RunManager).Module;
                if (Environment.GetEnvironmentVariable("STS2_COMBAT_PREPARE") == "0" ||
                    module.Assembly.IsCollectible) {
                    _finished = true;
                    return;
                }
                string mode = Environment.GetEnvironmentVariable("STS2_TEST_COMMON");
                Module[] active = null;
                if (mode != "0") {
                    AdaptiveCapture.Begin();
                    try { active = CommonPreparation.CaptureActive(); }
                    catch(Exception) { active = new Module[0]; }
                }
                var worker = new Thread(delegate() { Prepare(module, active, mode); }) {
                    IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Smoother combat JIT"
                };
                worker.Start();
                _started = true;
            } catch (Exception e) {
                _finished = true;
                AdaptiveCapture.CancelCapture();
                string message = "CodeWarmup skipped " + e.GetType().Name;
                Diagnostics.EnqueueNote(message);
                Godot.GD.Print("[Sts2PerfCompatFix] " + message);
            }
        }

        internal static bool Eligible(MethodInfo method) {
            return method != null && !method.IsAbstract && !method.ContainsGenericParameters &&
                !method.IsGenericMethod && (method.Attributes & MethodAttributes.PinvokeImpl) == 0 &&
                (method.GetMethodImplementationFlags() & (MethodImplAttributes.CodeTypeMask | MethodImplAttributes.InternalCall)) == 0;
        }

        internal static bool Settled { get { return _finished; } }

        internal static bool Stopping {
            get { return Diagnostics.IsShuttingDown; }
        }

        private static void Prepare(Module module, Module[] active, string mode) {
            long started = Stopwatch.GetTimestamp();
            if (active != null && !Stopping) {
                try {
                    int threads = mode == "1" ? 1 : CommonPreparation.WorkerCount(Environment.ProcessorCount);
                    var prepared = new CommonPreparation(module,active);
                    _result = prepared.Prepare(threads, started, out _summary);
                    // Optional lifetime discovery never delays the worker result or starts a second JIT pass.
                    try { TemporaryTimers.Discover(active); } catch (Exception) { }
                    return;
                } catch (Exception) {
                    AdaptiveCapture.CancelCapture();
                    // A missing runtime dependency leaves the original game profile usable.
                }
            }
            if (!CombatCodeProfile.Matches(module.ModuleVersionId)) {
                _result="CodeWarmup no matching fallback";
                return;
            }
            int count = 0, skipped = 0;
            string error = "none";
            try {
                foreach (int row in CombatCodeProfile.Rows) {
                    if (Stopping || !WaitForSlot(0)) break;
                    MethodInfo method = module.ResolveMethod(0x06000000 | row) as MethodInfo;
                    if (!Eligible(method)) { skipped++; continue; }
                    if (!WaitForSlot(0)) break;
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    count++;
                }
            } catch (Exception ex) { error = ex.GetType().Name; }
            _result = string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "CodeWarmup prepared={0} skip={1} cancelled={2} error={3} elapsed={4:F1}",
                count, skipped, Stopping, error, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
    }
}
