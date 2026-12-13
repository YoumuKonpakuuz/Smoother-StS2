using System;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    // Spend a short idle window at the main menu preparing managed methods
    // observed in combat. The worker never calls a game method or touches Godot.
    internal static class CombatCodeWarmup {
        private static bool _finished, _started;
        private static volatile bool _cancel;
        private static volatile string _result;
        private static double _idleSince;
        private static double _checkAfter = 3000;

        internal static void Pump(double now) {
            if (_finished || now < _checkAfter) return;
            if (_started) {
                string message = _result;
                if (message != null) {
                    _finished = true;
                    Diagnostics.EnqueueNote(message);
                } else if (!_cancel && !SpirePokerVfxWarmup.IsIdleMainMenuSafe()) _cancel = true;
                return;
            }
            _checkAfter = now + 100;
            if (!SpirePokerVfxWarmup.IsIdleMainMenuSafe()) { _idleSince = 0; return; }
            if (_idleSince == 0) _idleSince = now;
            if (now - _idleSince < 700) return;
            try {
                Module module = typeof(RunManager).Module;
                if (Environment.GetEnvironmentVariable("STS2_COMBAT_PREPARE") == "0" ||
                    !CombatCodeProfile.Matches(module.ModuleVersionId) || module.Assembly.IsCollectible) {
                    _finished = true;
                    return;
                }
                string mode = Environment.GetEnvironmentVariable("STS2_TEST_COMMON");
                Module[] active = null;
                if (mode != "0") {
                    try { active = CommonPreparation.CaptureActive(); }
                    catch(Exception) { active = new Module[0]; }
                }
                var worker = new Thread(delegate() { Prepare(module, active, mode); }) {
                    IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "Smoother combat JIT"
                };
                worker.Start();
                _started = true;
                _checkAfter = 0;
            } catch (Exception e) {
                _finished = true;
                Diagnostics.EnqueueNote("CodeWarmup skipped " + e.GetType().Name);
            }
        }

        internal static bool Eligible(MethodInfo method) {
            return method != null && !method.IsAbstract && !method.ContainsGenericParameters &&
                !method.IsGenericMethod && (method.Attributes & MethodAttributes.PinvokeImpl) == 0 &&
                (method.GetMethodImplementationFlags() & (MethodImplAttributes.CodeTypeMask | MethodImplAttributes.InternalCall)) == 0;
        }

        internal static bool Stopping {
            get { return _cancel || Diagnostics.IsShuttingDown; }
        }

        private static void Prepare(Module module, Module[] active, string mode) {
            long started = Stopwatch.GetTimestamp();
            if (active != null && !Stopping) {
                try {
                    int threads = mode == "1" ? 1 : CommonPreparation.WorkerCount(Environment.ProcessorCount);
                    var prepared = new CommonPreparation(module,active);
                    _result = prepared.Prepare(threads, started);
                    return;
                } catch (Exception) {
                    // A missing runtime dependency leaves the original game profile usable.
                }
            }
            int count = 0, skipped = 0;
            string error = "none";
            try {
                foreach (int row in CombatCodeProfile.Rows) {
                    if (_cancel || Diagnostics.IsShuttingDown) break;
                    MethodInfo method = module.ResolveMethod(0x06000000 | row) as MethodInfo;
                    if (!Eligible(method)) { skipped++; continue; }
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
