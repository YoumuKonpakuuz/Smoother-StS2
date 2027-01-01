using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using MegaCrit.Sts2.Core.Modding;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Godot;

namespace Sts2PerfCompatFix {
    internal static class Diagnostics {
        public static readonly long InitTicks = MainThreadFrameClock.InitTicks;
        public static readonly double TicksToMs = MainThreadFrameClock.TicksToMs;

        public static int MainThreadId {
            get { return MainThreadFrameClock.MainThreadId; }
            set { MainThreadFrameClock.MainThreadId = value; }
        }

        private static BoundedAsyncLogWriter _writer;
        private static ClrGcMonitor _clrGcMonitor;
        private static CombatPacing _combatPacing;
        private static CombatFrameWindowRecorder _combatFrameRecorder;
        private static long _combatRecorderFrameSeq;
        private static volatile bool _shutDown;

        public static bool IsShuttingDown {
            get { return _shutDown; }
        }

        // Per-frame monitor state (Main Thread only)
        private static bool _frameHookAttached;
        private static long _lastFrameTicks;
        private static long _lastFrameAllocBytes, _lastFramePaused;
        private static int _lastGc0;
        private static int _lastGc1;
        private static int _lastGc2;
        private static long _lastDiagWorkTicks;
        private static long _lastDrainWorkTicks;
        private static long _lastSummaryTicks;

        private static readonly FrameStatsTracker _frameStats = new FrameStatsTracker();
        public static readonly FinalizeCostStats FinalizeStats = new FinalizeCostStats(Stopwatch.Frequency);
        public static readonly SaveStageStats SaveStats = new SaveStageStats(Stopwatch.Frequency);

        public static void RecordFinalizeItem(long getTicks, bool hasGetMeasured, long addCacheTicks, bool hasAddMeasured) {
            FinalizeStats.RecordItemSample(getTicks, hasGetMeasured, addCacheTicks, hasAddMeasured);
        }

        public static void RecordFinalizeCall(int itemCount, long callTotalTicks, long measuredGetTicks, bool hasGetProbe, long measuredAddTicks, bool incomplete) {
            FinalizeStats.RecordCallSummary(itemCount, callTotalTicks, measuredGetTicks, hasGetProbe, measuredAddTicks, incomplete);
        }

        // Cumulative whole-session metrics across ALL frames (normal + hitch)
        private static long _cumAllocBytes;
        private static int _cumGc0;
        private static int _cumGc1;
        private static int _cumGc2;
        private static long _cumResLoadCount;
        private static long _cumFindChildrenCount;
        private static long _cumDiagWorkTicks;
        private static long _cumDrainWorkTicks;

        // Per-frame drained accumulators (Main Thread only)
        public static long AccSaveProgTicks;
        public static long AccSaveRunSyncTicks;
        public static long AccSteamIoTicks;
        public static long AccPreloadSyncTicks;
        public static long AccAssetLoadTicks;
        public static int AccAssetLoadCount;
        public static string LastSlowAsset;
        public static long AccUnloadTicks;
        public static long AccCardUiTicks;
        public static int AccCardUiCount;
        public static long AccSpireTickTicks;
        public static long AccSpirePumpTicks;
        public static long AccSpireFxTicks;
        public static int AccSpireFxCount;
        public static long AccSpireFxAllocBytes;
        public static string LastSlowSpireFx;
        public static long AccGpuImgTicks;
        public static int AccGpuImgCount;
        public static long AccShSetCodeTicks;
        public static int AccShSetCodeCount;
        public static long AccResLoadTicks;
        public static int AccResLoadCount;
        public static string LastSlowRes;
        public static long AccReplayTicks;
        public static long AccCombatSetupTicks;
        public static long AccFindChTicks;
        public static int AccFindChCount;
        public static string LastSlowFind;
        public static long AccFinalizeTicks;
        public static int AccFinalizeCount;
        public static string LastSlowFinalize;

        // Atomically paired background SolverGC correlation (multi-thread wall time)
        private static readonly object SolverSync = new object();
        private static long _accSolverGcTicks;
        private static int _accSolverGcCount;
        private static int _accSolverLastTid;

        // Depth counters for C03 Finalizer recovery (Main Thread)
        public static int DepthSaveRun;
        public static int DepthPreload;
        public static int DepthCardUi;
        public static int DepthSpireFx;
        public static int DepthResLoad;
        public static int DepthCombatSetup;

        // Categorized skip/recovery counters
        private static long _qrIdleSkipped;

        internal static long QrIdleSkipCountForTest {
            get { return Interlocked.Read(ref _qrIdleSkipped); }
        }

        public static string LogFilePath {
            get { return _writer != null ? _writer.FilePath : null; }
        }

        public static void InitClrGcMonitor() {
            if (_clrGcMonitor != null || !CompatConfig.EnableBasicDiagnostics || !CompatConfig.EnableClrGcTelemetry) return;
            try {
                _clrGcMonitor = new ClrGcMonitor();
                GD.Print("[Sts2PerfCompatFix] CLR GC EventListener attached (subscribed=" + _clrGcMonitor.IsSubscribed + ").");
            } catch (Exception ex) {
                GD.PushWarning("[Sts2PerfCompatFix] Failed to init CLR GC EventListener: " + ex.Message);
            }
        }

        public static void RecordSolverGcEvent(long elapsedTicks, int threadId) {
            lock (SolverSync) {
                if (elapsedTicks > 0L) _accSolverGcTicks += elapsedTicks;
                _accSolverGcCount++;
                _accSolverLastTid = threadId;
            }
        }

        private static void DrainSolverGc(out long wallTicks, out int count, out int lastTid) {
            lock (SolverSync) {
                wallTicks = _accSolverGcTicks;
                count = _accSolverGcCount;
                lastTid = _accSolverLastTid;
                _accSolverGcTicks = 0L;
                _accSolverGcCount = 0;
                _accSolverLastTid = 0;
            }
        }

        public static void RecordSkip(string category, string firstDetail) {
            if (category == "QrIdleSkip") {
                Interlocked.Increment(ref _qrIdleSkipped);
            }
        }

        public static void InitSessionWriter() {
            if (_writer != null || !CompatConfig.EnableBasicDiagnostics) return;
            try {
                int pid = 0;
                try { pid = Process.GetCurrentProcess().Id; } catch {}
                string fileName = "hitch_diag_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_pid" + pid + ".log";
                var files = ModFiles.Current;
                Func<ILogLineSink> sink = null;
                string fullPath;
                if (files != null && files.CanLog) {
                    string name = "logs/" + fileName;
                    fullPath = "ModStorage/" + PerfModConfig.ModConfigId + "/data/" + name;
                    sink = delegate { return files.OpenLog(name); };
                } else if (!ModFiles.HasGameApi) {
                    string logDir = Path.Combine(OS.GetUserDataDir(), "logs");
                    if (!Directory.Exists(logDir)) Directory.CreateDirectory(logDir);
                    RotateOldSessionLogs(logDir, 8);
                    fullPath = Path.Combine(logDir, fileName);
                } else {
                    GD.PushWarning("[Sts2PerfCompatFix] ModStorage unavailable. Diagnostics log disabled.");
                    return;
                }

                string backend = DetectRenderBackendSafe();
                string effective = CompatConfig.BuildEffectiveSummary(backend);
                string modBin = GetModBinaryIdentity();
                string header = "=== Sts2PerfCompatFix " + CompatConfig.ModVersion + " started " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " | " + modBin + " | " + effective + " ===";
                _writer = new BoundedAsyncLogWriter(fullPath, 1024, header, OnWriterWarning, sink);
                GD.Print("[Sts2PerfCompatFix] Diagnostics log: " + fullPath);
                GD.Print("[Sts2PerfCompatFix] Effective config: " + effective);
                // Detailed hitch reports also cover loading and post-combat saves.
                _watchDraw = CompatConfig.EnableDetailedHitchTrace ||
                    (CompatConfig.EnableCombatPerfTelemetry && System.Environment.GetEnvironmentVariable("STS2_COMBAT_SLICES") == "1");
                if (CompatConfig.EnableCombatPerfTelemetry) {
                    _combatPacing = new CombatPacing(EnqueueNote, true);
                    string combatFramePath = System.Environment.GetEnvironmentVariable("STS2_COMBAT_FRAME_LOG");
                    if (!string.IsNullOrWhiteSpace(combatFramePath)) {
                        _combatFrameRecorder = new CombatFrameWindowRecorder(combatFramePath.Trim(), 65536);
                        GD.Print("[Sts2PerfCompatFix] CombatFrameLog armed: " + _combatFrameRecorder.OutputPath);
                    }
                }
            } catch (Exception ex) {
                GD.PushWarning("[Sts2PerfCompatFix] Failed to init async hitch logger: " + ex.Message);
            }
        }

        private static void OnWriterWarning(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        public static void EnqueueNote(string text) {
            if (_writer != null && !string.IsNullOrEmpty(text)) {
                _writer.Enqueue("[" + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + text);
            }
        }

        public static void LogHookSummary(PatchRegistry registry) {
            if (registry == null) return;
            string s = registry.BuildStatusSummary();
            GD.Print("[Sts2PerfCompatFix] Hooks: " + s);
            EnqueueNote("HOOKS " + s);
        }

        private static DrawClock _clock;
        private static bool _watchDraw, _drawAttached;

        private static void PreDraw() {
            if (Thread.CurrentThread.ManagedThreadId == MainThreadId) _clock.Pre(Stopwatch.GetTimestamp());
        }

        private static void PostDraw() {
            if (Thread.CurrentThread.ManagedThreadId == MainThreadId) _clock.Post(Stopwatch.GetTimestamp());
        }

        // Detailed logging uses two signals. A missing/repeated pair is unknown,
        // including the first interval at the transition into combat.
        private static void TrackDraw(bool active) {
            if (_drawAttached == active || !_watchDraw) return;
            _clock = default(DrawClock);
            try {
                if (active) {
                    RenderingServer.FramePreDraw += PreDraw;
                    RenderingServer.FramePostDraw += PostDraw;
                } else {
                    RenderingServer.FramePreDraw -= PreDraw;
                    RenderingServer.FramePostDraw -= PostDraw;
                }
                _drawAttached = active;
            } catch (Exception e) {
                _watchDraw = false;
                try { RenderingServer.FramePreDraw -= PreDraw; } catch {}
                try { RenderingServer.FramePostDraw -= PostDraw; } catch {}
                _drawAttached = false;
                EnqueueNote("Draw timing unavailable " + e.GetType().Name);
            }
        }

        // RenderingServer outlives CSharpLanguage. A static signal handler
        // left on it can still be queried after the managed bridge is gone.
        // Only the root window's final exit calls this, never room or menu changes.
        internal static bool IsModDrawAction(Delegate callback, int flags, HashSet<Assembly> loaded) {
            return flags == 0 && callback is Action && callback.Target == null &&
                callback.Method.IsStatic && callback.GetInvocationList().Length == 1 &&
                loaded.Contains(callback.Method.Module.Assembly);
        }

        private static void DetachModDrawActions() {
            int detached = 0, errors = 0;
            try {
                var loaded = new HashSet<Assembly>();
                foreach (var mod in ModManager.Mods) {
                    if (mod.state != ModLoadState.Loaded || mod.assemblies == null) continue;
                    foreach (var assembly in mod.assemblies)
                        if (assembly != null && assembly != typeof(Diagnostics).Assembly && assembly != typeof(ModManager).Assembly &&
                            assembly != typeof(GodotObject).Assembly) loaded.Add(assembly);
                }
                var renderer = RenderingServer.Singleton;
                foreach (string name in new[] { "frame_pre_draw", "frame_post_draw" }) {
                    using (var signal = new StringName(name))
                    using (var snapshot = (Godot.Collections.Array)renderer.GetSignalConnectionList(signal)) {
                        for (int i = 0; i < snapshot.Count; ++i) {
                            try {
                                using (var item = snapshot[i])
                                using (var row = item.AsGodotDictionary())
                                using (var value = row["callable"])
                                using (var flags = row["flags"]) {
                                    var call = value.AsCallable();
                                    if (!IsModDrawAction(call.Delegate, flags.AsInt32(), loaded) ||
                                        !renderer.IsConnected(signal, call)) continue;
                                    renderer.Disconnect(signal, call);
                                    if (renderer.IsConnected(signal, call)) errors++;
                                    else detached++;
                                }
                            } catch (Exception) { errors++; }
                        }
                    }
                }
            } catch (Exception) { errors++; }
            if (detached > 0 || errors > 0)
                EnqueueNote("RenderExit detached=" + detached + " errors=" + errors);
        }

        public static void AttachFrameMonitor(Action onEachFrameDrain) {
            if (_frameHookAttached || _shutDown) return;
            SceneTree tree = Engine.GetMainLoop() as SceneTree;
            if (tree == null) {
                Callable.From(new Action(delegate { AttachFrameMonitor(onEachFrameDrain); })).CallDeferred();
                return;
            }

            _frameHookAttached = true;
            SpineMeshGroups.Attach(tree);
            MainThreadFrameClock.Attach(Thread.CurrentThread.ManagedThreadId);
            _lastFrameTicks = Stopwatch.GetTimestamp();
            _lastSummaryTicks = _lastFrameTicks;
            _lastFrameAllocBytes = GC.GetAllocatedBytesForCurrentThread();
            _lastFramePaused = GC.GetTotalPauseDuration().Ticks;
            _lastGc0 = GC.CollectionCount(0);
            _lastGc1 = GC.CollectionCount(1);
            _lastGc2 = GC.CollectionCount(2);

            // A managed callback can outlive the scene tree in the common
            // signal proxy. Unsubscribe our own delegates while the source and
            // root are still live, on the scene thread. ProcessExit may run
            // after the engine is gone and must never attempt this cleanup.
            Action frame = delegate { OnProcessFrame(onEachFrameDrain); };
            tree.ProcessFrame += frame;
            Window root = tree.Root;
            if (root != null) {
                Action exit = null;
                exit = delegate {
                    _frameHookAttached = false;
                    try {
                        if (GodotObject.IsInstanceValid(tree)) tree.ProcessFrame -= frame;
                    } catch (Exception e) { EnqueueNote("Frame monitor detach skipped " + e.GetType().Name); }
                    try {
                        if (GodotObject.IsInstanceValid(root)) root.TreeExiting -= exit;
                    } catch (Exception e) { EnqueueNote("Root exit detach skipped " + e.GetType().Name); }
                    try {
                        DetachModDrawActions();
                        ClaudeFoolAdapter.OnRootExiting();
                    } finally {
                        Shutdown("RootTreeExiting");
                    }
                };
                root.TreeExiting += exit;
            }
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            GD.Print("[Sts2PerfCompatFix] Frame clock & monitor attached to SceneTree.ProcessFrame (diag=" + CompatConfig.EnableBasicDiagnostics + ").");
        }

        private static void OnProcessExit(object sender, EventArgs args) {
            Shutdown("ProcessExit");
        }

        public static void Shutdown(string reason) {
            if (_shutDown) return;
            _shutDown = true;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
            ModEntry.DetachAssemblyHook();
            CombatCodeWarmup.Shutdown();
            AdaptiveCapture.Stop();
            if (Thread.CurrentThread.ManagedThreadId == MainThreadId) {
                TrackDraw(false);
                SpineMeshGroups.Shutdown();
                LabelMetrics.Shutdown();
                RunAssets.Release();
            }
            SpirePokerLiteralCacheBridge.ShutdownCleanup();
            SpirePokerSilhouetteMaskBridge.ShutdownCleanup();
            SpirePokerVfxWarmup.ShutdownDrain();
            SharedVisualPreloadManager.Shutdown(reason);
            HarmonyModuleCacheAdapter.Shutdown(reason);
            SpirePokerAsyncLogAdapter.Shutdown(reason);
            if (CompatConfig.EnableSpinePtrcallPoc) {
                try { GD.Print("[Sts2PerfCompatFix] SpinePtrcallPoc " + SpinePtrcallPoc.GetStatusSummaryForLog()); } catch {}
            }
            SpinePtrcallPoc.WriteReportSafe("Shutdown:" + reason);
            if (_combatPacing != null && Thread.CurrentThread.ManagedThreadId == MainThreadId)
                EnqueueNote(_combatPacing.Finish());
            if (_combatFrameRecorder != null && _combatFrameRecorder.IsEnabled) {
                string flushErr;
                bool flushedOk = _combatFrameRecorder.FlushToFile(out flushErr);
                string cfMsg = "[Sts2PerfCompatFix] CombatFrameLog: " + _combatFrameRecorder.OutputPath +
                    " (rows=" + _combatFrameRecorder.RecordedCount +
                    ", dropped=" + _combatFrameRecorder.DroppedCount +
                    ", ok=" + flushedOk +
                    (string.IsNullOrEmpty(flushErr) ? "" : ", err=" + flushErr) + ")";
                try { GD.Print(cfMsg); } catch {}
                EnqueueNote(cfMsg);
            }
            EmitSessionSummary("FINAL(" + reason + ")");
            if (_clrGcMonitor != null) {
                try { _clrGcMonitor.Dispose(); } catch {}
                _clrGcMonitor = null;
            }
            if (_writer != null) {
                _writer.Shutdown(350);
                if (_writer.IsFaulted || _writer.FlushTimedOut || _writer.UnflushedOnShutdown > 0) {
                    try {
                        GD.PushWarning(
                            "[Sts2PerfCompatFix] Logger shutdown detail: state=" + _writer.State +
                            " fault=" + (_writer.FaultReason ?? "none") +
                            " timedOut=" + _writer.FlushTimedOut +
                            " unflushed=" + _writer.UnflushedOnShutdown
                        );
                    } catch {}
                }
            }
        }

        private static void OnProcessFrame(Action onEachFrameDrain) {
            if (!_frameHookAttached) return;

            // 1. Always advance the main-thread frame clock FIRST, even when EnableBasicDiagnostics is false,
            //    so late assembly drains and SpirePoker warmup never stall without telemetry.
            long callbackStart = Stopwatch.GetTimestamp();
            MainThreadFrameClock.AdvanceFrame(Thread.CurrentThread.ManagedThreadId);
            FoolShaders.Tick();
            FoolWarmPacing.Tick();
            if (PerfModConfig.NeedsLocalizationHook) {
                PerfModConfig.EnsureLocalizationReadySafe();
            }
            if (SpinePtrcallPoc.IsActiveForFrameSampling) {
                SpinePtrcallPoc.RecordFrameBoundary(callbackStart);
            }
            double sinceInitMs = (callbackStart - InitTicks) * TicksToMs;
            CombatCodeWarmup.Pump(sinceInitMs);
            AdaptiveCapture.Pump(sinceInitMs);
            CacheDiscovery.Tick(callbackStart);

            if (!CompatConfig.EnableBasicDiagnostics) {
                if (onEachFrameDrain != null) {
                    onEachFrameDrain();
                }
                SpirePokerVfxWarmup.PumpFrame(sinceInitMs);
                SharedVisualPreloadManager.PumpFrame();
                return;
            }

            long frameTicks = callbackStart - _lastFrameTicks;
            DrawInterval draw = default(DrawInterval);
            LightBand band = _drawAttached ? _clock.Read(_lastFrameTicks, callbackStart, out draw) : LightBand.Unknown;
            // The event listener reports GC reasons asynchronously. Sample the
            // cumulative clock at the frame boundary for the light-frame marker.
            long framePaused = -1;
            if (_clrGcMonitor != null) {
                long pause = GC.GetTotalPauseDuration().Ticks;
                framePaused = pause - _lastFramePaused;
                _lastFramePaused = pause;
            }
            _lastFrameTicks = callbackStart;

            long curAlloc = GC.GetAllocatedBytesForCurrentThread();
            long frameAllocBytes = curAlloc >= _lastFrameAllocBytes ? (curAlloc - _lastFrameAllocBytes) : 0L;
            _lastFrameAllocBytes = curAlloc;

            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            int dGc0 = gc0 - _lastGc0;
            int dGc1 = gc1 - _lastGc1;
            int dGc2 = gc2 - _lastGc2;
            _lastGc0 = gc0;
            _lastGc1 = gc1;
            _lastGc2 = gc2;

            // 2. Drain all frame accumulators cleanly BEFORE running next-interval queue drain
            long tSaveProg = AccSaveProgTicks; AccSaveProgTicks = 0L;
            long tSaveRun = AccSaveRunSyncTicks; AccSaveRunSyncTicks = 0L;
            long tSteam = AccSteamIoTicks; AccSteamIoTicks = 0L;
            long tPreload = AccPreloadSyncTicks; AccPreloadSyncTicks = 0L;
            long tAsset = AccAssetLoadTicks; AccAssetLoadTicks = 0L;
            int cAsset = AccAssetLoadCount; AccAssetLoadCount = 0;
            string slowAsset = LastSlowAsset; LastSlowAsset = null;
            long tUnload = AccUnloadTicks; AccUnloadTicks = 0L;
            long tCard = AccCardUiTicks; AccCardUiTicks = 0L;
            int cCard = AccCardUiCount; AccCardUiCount = 0;
            long tSpireTick = AccSpireTickTicks; AccSpireTickTicks = 0L;
            long tSpirePump = AccSpirePumpTicks; AccSpirePumpTicks = 0L;
            long tSpireFx = AccSpireFxTicks; AccSpireFxTicks = 0L;
            int cSpireFx = AccSpireFxCount; AccSpireFxCount = 0;
            long bSpireFxAlloc = AccSpireFxAllocBytes; AccSpireFxAllocBytes = 0L;
            string slowFx = LastSlowSpireFx; LastSlowSpireFx = null;
            long tGpuImg = AccGpuImgTicks; AccGpuImgTicks = 0L;
            int cGpuImg = AccGpuImgCount; AccGpuImgCount = 0;
            long tShSet = AccShSetCodeTicks; AccShSetCodeTicks = 0L;
            int cShSet = AccShSetCodeCount; AccShSetCodeCount = 0;
            long tResLoad = AccResLoadTicks; AccResLoadTicks = 0L;
            int cResLoad = AccResLoadCount; AccResLoadCount = 0;
            string slowRes = LastSlowRes; LastSlowRes = null;
            long tReplay = AccReplayTicks; AccReplayTicks = 0L;
            long tCombat = AccCombatSetupTicks; AccCombatSetupTicks = 0L;
            long tFind = AccFindChTicks; AccFindChTicks = 0L;
            int cFind = AccFindChCount; AccFindChCount = 0;
            string slowFind = LastSlowFind; LastSlowFind = null;
            long tFin = AccFinalizeTicks; AccFinalizeTicks = 0L;
            int cFin = AccFinalizeCount; AccFinalizeCount = 0;
            string slowFin = LastSlowFinalize; LastSlowFinalize = null;
            long tSolverGc;
            int cSolverGc;
            int solverTid;
            DrainSolverGc(out tSolverGc, out cSolverGc, out solverTid);
            ClrGcFrameSnapshot clrGc = _clrGcMonitor != null ? _clrGcMonitor.DrainFrame() : default(ClrGcFrameSnapshot);

            double sToSaveMs, sRunSyncMs, sCloudMs, sSteamMs, sLocalMs;
            long sCloudBytes, sSteamBytes, sLocalBytes;
            SaveStats.DrainFrameBreakdown(
                out sToSaveMs, out sRunSyncMs,
                out sCloudMs, out sCloudBytes,
                out sSteamMs, out sSteamBytes,
                out sLocalMs, out sLocalBytes
            );

            // 3. Heuristic interval classification: interval with synchronous PreloadManager.LoadAssets entry vs Other intervals
            // (async preload progression across subsequent frames falls under Other until full async session tracking).
            double frameMs = frameTicks * TicksToMs;
            bool hasSyncPreloadCall = (DepthPreload > 0 || tPreload > 0L);

            _cumAllocBytes += frameAllocBytes;
            _cumGc0 += dGc0;
            _cumGc1 += dGc1;
            _cumGc2 += dGc2;
            _cumResLoadCount += cResLoad;
            _cumFindChildrenCount += cFind;

            FrameSampleOutcome sample = _frameStats.RecordFrame(sinceInitMs, frameMs, hasSyncPreloadCall);

            // 4. Execute assembly-load adapter drain & incremental warmup (belongs strictly inside NEXT frameTicks interval)
            long drainStart = Stopwatch.GetTimestamp();
            if (onEachFrameDrain != null) {
                onEachFrameDrain();
            }
            SpirePokerVfxWarmup.PumpFrame(sinceInitMs);
            SharedVisualPreloadManager.PumpFrame();
            long drainElapsed = Stopwatch.GetTimestamp() - drainStart;

            CombatPerfFrameSample combatSample;
            bool hasCombatSample = CombatPerfTelemetry.CaptureFrameSampleIfEnabled(out combatSample);
            if (_watchDraw) TrackDraw(sample.PastBoot && (CompatConfig.EnableDetailedHitchTrace ||
                (hasCombatSample && combatSample.Phase == CombatWindowPhase.CombatPlay)));
            if (hasCombatSample && sample.PastBoot && _combatPacing != null) {
                string complete = _combatPacing.Observe(combatSample.Phase, combatSample.ActiveCombatToken,
                    combatSample.CardPlayCount, frameMs, combatSample.PipeDelta.Canvas, combatSample.CardDrawCount,
                    framePaused, tSpirePump * TicksToMs, band);
                if (complete != null) EnqueueNote(complete);
            }
            if (hasCombatSample && sample.PastBoot && _combatFrameRecorder != null && _combatFrameRecorder.IsEnabled) {
                _combatRecorderFrameSeq++;
                _combatFrameRecorder.TryRecord(
                    _combatRecorderFrameSeq,
                    sinceInitMs,
                    frameMs,
                    combatSample.ActiveCombatToken,
                    combatSample.Phase,
                    combatSample.CardPlayCount,
                    combatSample.CardDrawCount,
                    hasSyncPreloadCall,
                    combatSample.FirstCardPlayId
                );
            }

            if (CompatConfig.EnableDetailedHitchTrace && sample.PastBoot && frameMs >= CompatConfig.HitchThresholdMs) {
                StringBuilder sb = new StringBuilder(384);
                sb.AppendFormat(
                    "[{0}] [{1} {2:F1}ms] dGC(+{3}/+{4}/+{5}) Heap={6}MB MainAlloc={7}KB PrevDiagFull={8:F2}ms(drain={9:F2}ms) | SaveProg={10:F1}ms SaveRunSync={11:F1}ms SteamIO={12:F1}ms PreloadSync={13:F1}ms AssetMiss={14:F1}ms(x{15}) Unload={16:F1}ms CardUi[incl]={17:F1}ms(x{18}) SpireTick={19:F1}ms SpirePump={20:F1}ms SpireFx[incl]={21:F1}ms(x{22},{23}KB) GpuImg={24:F1}ms(x{25}) ShSetCode={26:F1}ms(x{27}) ResLoad={28:F1}ms(x{29}) FindCh={30:F1}ms(x{31})",
                    DateTime.Now.ToString("HH:mm:ss.fff"),
                    frameMs > 15000.0 ? "PAUSE_15S+" : (hasSyncPreloadCall ? "HITCH_SYNC_PRELOAD" : "HITCH"),
                    frameMs,
                    dGc0, dGc1, dGc2,
                    GC.GetTotalMemory(false) / (1024L * 1024L),
                    frameAllocBytes / 1024L,
                    _lastDiagWorkTicks * TicksToMs,
                    _lastDrainWorkTicks * TicksToMs,
                    tSaveProg * TicksToMs,
                    tSaveRun * TicksToMs,
                    tSteam * TicksToMs,
                    tPreload * TicksToMs,
                    tAsset * TicksToMs,
                    cAsset,
                    tUnload * TicksToMs,
                    tCard * TicksToMs,
                    cCard,
                    tSpireTick * TicksToMs,
                    tSpirePump * TicksToMs,
                    tSpireFx * TicksToMs,
                    cSpireFx,
                    bSpireFxAlloc / 1024L,
                    tGpuImg * TicksToMs,
                    cGpuImg,
                    tShSet * TicksToMs,
                    cShSet,
                    tResLoad * TicksToMs,
                    cResLoad,
                    tFind * TicksToMs,
                    cFind
                );
                draw.AppendTo(sb, TicksToMs);
                if (tReplay > 0L) sb.AppendFormat(" Replay={0:F1}ms", tReplay * TicksToMs);
                if (tCombat > 0L) sb.AppendFormat(" CombatSetup[incl]={0:F1}ms", tCombat * TicksToMs);
                if (cFin > 0 || tFin > 0L) sb.AppendFormat(" Fin={0:F1}ms(x{1})", tFin * TicksToMs, cFin);
                if (sToSaveMs > 0.0 || sCloudMs > 0.0 || sLocalMs > 0.0 || sCloudBytes > 0L || sLocalBytes > 0L) {
                    sb.AppendFormat(
                        " SaveDetail[incl](ToSave={0:F1}ms,RunSync={1:F1}ms,CloudW={2:F1}ms/{3}KB,SteamW={4:F1}ms/{5}KB,LocalW={6:F1}ms/{7}KB)",
                        sToSaveMs, sRunSyncMs, sCloudMs, sCloudBytes / 1024L, sSteamMs, sSteamBytes / 1024L, sLocalMs, sLocalBytes / 1024L
                    );
                }
                if (cSolverGc > 0) sb.AppendFormat(" BgSolverGC[procWall]={0:F1}ms(x{1}@tid{2})", tSolverGc * TicksToMs, cSolverGc, solverTid);
                if (clrGc.PauseCount > 0 || clrGc.Pause100Ns > 0L || clrGc.Gen0Starts > 0 || clrGc.Gen1Starts > 0 || clrGc.Gen2Starts > 0) {
                    sb.AppendFormat(
                        " ClrGcObsPause[sinceLastDrain]={0:F1}ms(x{1},max={2:F1}ms,gen={3}/{4}/{5},apiInd={6},lowMem={7},rsn={8})",
                        clrGc.Pause100Ns * ClrGcMonitor.HundredNsToMs,
                        clrGc.PauseCount,
                        clrGc.MaxSinglePause100Ns * ClrGcMonitor.HundredNsToMs,
                        clrGc.Gen0Starts,
                        clrGc.Gen1Starts,
                        clrGc.Gen2Starts,
                        clrGc.ApiInducedStarts,
                        clrGc.LowMemStarts,
                        clrGc.HasLastReason ? (ClrGcMonitor.FormatReasonName(clrGc.LastReason) + "#" + clrGc.LastReason) : "none"
                    );
                }
                if (!string.IsNullOrEmpty(slowFx)) sb.Append(" SlowFx=").Append(slowFx);
                if (!string.IsNullOrEmpty(slowFin)) sb.Append(" SlowFin=").Append(slowFin);
                if (!string.IsNullOrEmpty(slowRes)) sb.Append(" SlowRes=").Append(slowRes);
                if (!string.IsNullOrEmpty(slowAsset)) sb.Append(" SlowAsset=").Append(slowAsset);
                if (!string.IsNullOrEmpty(slowFind)) sb.Append(" SlowFind=").Append(slowFind);
                if (hasCombatSample) {
                    string combatSuffix = CombatPerfTelemetry.FormatHitchSuffix(ref combatSample);
                    if (!string.IsNullOrEmpty(combatSuffix)) sb.Append(combatSuffix);
                }

                if (_writer != null) {
                    _writer.Enqueue(sb.ToString());
                }
            }

            if ((callbackStart - _lastSummaryTicks) * TicksToMs >= 30000.0) {
                _lastSummaryTicks = callbackStart;
                EmitSessionSummary("PERIODIC");
            }

            long diagTotalElapsed = Stopwatch.GetTimestamp() - callbackStart;
            _lastDiagWorkTicks = diagTotalElapsed;
            _lastDrainWorkTicks = drainElapsed;
            _cumDiagWorkTicks += diagTotalElapsed;
            _cumDrainWorkTicks += drainElapsed;
        }

        private static void EmitSessionSummary(string tag) {
            if (_writer == null) return;
            long qDropped = _writer.DroppedLines;
            int qLen = _writer.QueueLength;
            int inFlight = _writer.InFlightUncommitted;
            long heapMb = 0L;
            try { heapMb = GC.GetTotalMemory(false) / (1024L * 1024L); } catch {}

            string p95Other = _frameStats.GetOtherQuantileLabel(0.95);
            string p99Other = _frameStats.GetOtherQuantileLabel(0.99);
            string p95Preload = _frameStats.GetSyncPreloadQuantileLabel(0.95);

            StringBuilder sb = new StringBuilder(480);
            sb.AppendFormat(
                "[{0}] [SUMMARY:{1}] Frames={2}(boot={3},other={4},syncPreloadCall={5},over15s={6}/max{7:F0}ms) Other(H35={8},H60={9},H100={10},Max={11:F1}ms,P95{12},P99{13}) SyncPreloadCall(H35={14},Max={15:F1}ms,P95{16}) | OtherBins=[{17},{18},{19},{20},{21},{22},{23},{24},{25},{26}] | Heap={27}MB CumMainAlloc={28}MB CumGC=({29}/{30}/{31}) CumResLoad={32} CumFindCh={33} | QrCache(H={34},M={35},Inv={36},IdleSkip={37}) SpScan(Exec={38},Skip={39}) | Diag(Work={40:F1}ms,Drain={41:F1}ms,State={42},Q={43},InFlight={44},FlushCommit={45},Drop={46},Fail={47})",
                DateTime.Now.ToString("HH:mm:ss.fff"),
                tag,
                _frameStats.TotalFrames,
                _frameStats.WarmupFrames,
                _frameStats.OtherFrames,
                _frameStats.SyncPreloadFrames,
                _frameStats.Over15sCount,
                _frameStats.MaxOver15sMs,
                _frameStats.OtherHitch35,
                _frameStats.OtherHitch60,
                _frameStats.OtherHitch100,
                _frameStats.MaxOtherFrameMs,
                p95Other,
                p99Other,
                _frameStats.SyncPreloadHitch35,
                _frameStats.MaxSyncPreloadFrameMs,
                p95Preload,
                _frameStats.GetOtherBucketCount(0), _frameStats.GetOtherBucketCount(1), _frameStats.GetOtherBucketCount(2), _frameStats.GetOtherBucketCount(3), _frameStats.GetOtherBucketCount(4),
                _frameStats.GetOtherBucketCount(5), _frameStats.GetOtherBucketCount(6), _frameStats.GetOtherBucketCount(7), _frameStats.GetOtherBucketCount(8), _frameStats.GetOtherBucketCount(9),
                heapMb,
                _cumAllocBytes / (1024L * 1024L),
                _cumGc0, _cumGc1, _cumGc2,
                _cumResLoadCount,
                _cumFindChildrenCount,
                QuickRestartAdapter.CacheHits,
                QuickRestartAdapter.CacheMisses,
                QuickRestartAdapter.CacheInvalidations,
                Interlocked.Read(ref _qrIdleSkipped),
                SpirePokerAdapter.ExecutedScans,
                SpirePokerAdapter.SkippedScans,
                _cumDiagWorkTicks * TicksToMs,
                _cumDrainWorkTicks * TicksToMs,
                _writer.State,
                qLen,
                inFlight,
                _writer.WrittenLines,
                qDropped,
                _writer.FailedWriteCount
            );
            ClrGcCumulativeSnapshot clrCum = _clrGcMonitor != null ? _clrGcMonitor.GetCumulativeSnapshot() : default(ClrGcCumulativeSnapshot);
            sb.AppendFormat(
                " | ClrGc(Act={0},Pauses={1},Tot={2:F1}ms,Max={3:F1}ms,Gen={4}/{5}/{6},ApiInd={7},LowMem={8}) | SpWarm(Commit={9}/{10},ReqLoad={11},Valid={12},InvalidCache={13},Skip={14},Fail={15},Lost={16},PendOwn={17},Unconf={18},Abort={19},Halted={20},Comp={21},Gate={22}) | ",
                clrCum.Active,
                clrCum.CumPauseCount,
                clrCum.CumPause100Ns * ClrGcMonitor.HundredNsToMs,
                clrCum.CumMaxPause100Ns * ClrGcMonitor.HundredNsToMs,
                clrCum.CumGen0Starts,
                clrCum.CumGen1Starts,
                clrCum.CumGen2Starts,
                clrCum.CumApiInducedStarts,
                clrCum.CumLowMemStarts,
                SpirePokerVfxWarmup.WarmCommittedCount,
                SpirePokerVfxWarmup.TotalAssets,
                SpirePokerVfxWarmup.RequestLoadedCount,
                SpirePokerVfxWarmup.AlreadyValidCacheCount,
                SpirePokerVfxWarmup.ExistingInvalidCacheCount,
                SpirePokerVfxWarmup.SkippedMissingCount + SpirePokerVfxWarmup.SkippedBusyCount,
                SpirePokerVfxWarmup.WarmFailedCount,
                SpirePokerVfxWarmup.MismatchLostCount,
                SpirePokerVfxWarmup.OwnedPendingCount,
                SpirePokerVfxWarmup.UnconfirmedCount,
                SpirePokerVfxWarmup.AbortRequested,
                SpirePokerVfxWarmup.IsHalted,
                SpirePokerVfxWarmup.Completed,
                SpirePokerVfxWarmup.IsTrackersReady
            );
            sb.Append(FinalizeStats.FormatSummary());
            sb.Append(" | ");
            sb.Append(SaveStats.FormatSummary());
            if (CompatConfig.EnableCombatPerfTelemetry) {
                string combatSum = CombatPerfTelemetry.BuildSessionSummaryLineIfEnabled();
                if (!string.IsNullOrEmpty(combatSum)) {
                    sb.Append(" | ").Append(combatSum);
                }
            }
            if (CompatConfig.EnableSharedVisualPreload) {
                SharedPreloadSnapshot ps = SharedVisualPreloadManager.GetSnapshot();
                sb.AppendFormat(
                    " | Preload[act={0},hookFail={1}({2}),gen={3},enq={4},dup={5},cached={6},miss={7},busy={8},req={9},claim={10}({11:F1}ms),drain={12},fail={13},unexp={14},unconf={15},evict={16},stale={17},qDrop={18},hDrop={19},bOvf={20},maxPump={21:F2}ms,hitHeld={22},heldMis={23},hitCache={24},unmatch={25},asyncDef={26},asyncEnq={27},asyncSkp={28},liveQ={29},liveIn={30},liveRdy={31},liveDr={32},liveHold={33}({34}KB),peakQ={35},peakIn={36},peakRdy={37},peakDr={38},peakHold={39}({40}KB),unsettledExit={41},liveUnconf={42},halted={43}({44}),oversize={45}]",
                    SharedVisualPreloadManager.IsActive,
                    SharedVisualPreloadManager.DisabledByHookFailure,
                    SharedVisualPreloadManager.HookFailureReason ?? "none",
                    ps.Generation,
                    ps.EnqueuedCount,
                    ps.DedupSkippedCount,
                    ps.AlreadyCachedCount,
                    ps.SkippedMissingCount,
                    ps.SkippedBusyCount,
                    ps.RequestStartedCount,
                    ps.ClaimedCount,
                    ps.ClaimTotalTicks * TicksToMs,
                    ps.DrainedCount,
                    ps.FailedCount,
                    ps.UnexpectedTypeCount,
                    ps.UnconfirmedCount,
                    ps.EvictedCount,
                    ps.StaleDroppedCount,
                    ps.QueueDroppedCount,
                    ps.HistoryDroppedCount,
                    ps.BudgetOverrunCount,
                    ps.MaxPumpDurationMs,
                    ps.ConsumeMatchedHeldCount,
                    ps.ConsumeHeldMismatchCount,
                    ps.ConsumeMatchedCacheCount,
                    ps.ConsumeUnmatchedCount,
                    CombatPerfTelemetry.P2AsyncGenDeferredCount,
                    CombatPerfTelemetry.P2AsyncGenEnqueuedCount,
                    CombatPerfTelemetry.P2AsyncGenStaleSkippedCount,
                    ps.QueuedCount,
                    ps.InFlightCount,
                    ps.ReadyToClaimCount,
                    ps.DrainingCount,
                    ps.RetainedCount,
                    ps.RetainedBytes / 1024L,
                    ps.PeakQueuedCount,
                    ps.PeakInFlightCount,
                    ps.PeakReadyCount,
                    ps.PeakDrainingCount,
                    ps.PeakRetainedCount,
                    ps.PeakRetainedBytes / 1024L,
                    ps.UnsettledOnShutdownCount,
                    ps.LiveUnconfirmedCount,
                    ps.HaltedByUnconfirmed,
                    ps.HaltReason ?? "none",
                    ps.OversizedSkippedCount
                );
            }
            if (CompatConfig.EnableHarmonyModuleCache) {
                HarmonyModuleCacheStats hcs = HarmonyModuleCacheAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | HarModCache[st={0},gen={1},snapGen={2},mods={3}(s={4},w={5}),unsup={6}(dup={7},unld={8},dyn={9}),hit={10}(s={11},w={12}),fb={13}(dis={14},re={15},guid={16},stale={17},dup={18},unld={19},dyn={20},wLost={21},miss={22}),alc(sub={23},err={24},ev={25}),bld={26}(err={27},abort={28},tot={29:F2}ms,max={30:F2}ms,main={31:F2}ms),transApply={32}]",
                    hcs.StatusTag ?? "unknown",
                    hcs.CurrentGeneration,
                    hcs.SnapshotGeneration,
                    hcs.UniqueModuleCount,
                    hcs.StrongModuleCount,
                    hcs.WeakModuleCount,
                    hcs.UnsupportedMvidCount,
                    hcs.DuplicateMvidCount,
                    hcs.UnloadingMvidCount,
                    hcs.DynamicMvidCount,
                    hcs.Hits,
                    hcs.StrongHits,
                    hcs.WeakHits,
                    hcs.Fallbacks,
                    hcs.FbDisabled,
                    hcs.FbReentrancy,
                    hcs.FbBadGuid,
                    hcs.FbStaleOrNotReady,
                    hcs.FbDuplicateMvid,
                    hcs.FbUnloadingObserved,
                    hcs.FbDynamicOrUnsupported,
                    hcs.FbWeakTargetLost,
                    hcs.FbNotFound,
                    hcs.AlcSubNewCount,
                    hcs.AlcSubErrorCount,
                    hcs.AlcUnloadingEvents,
                    hcs.RebuildCount,
                    hcs.BuildErrorCount,
                    hcs.StaleAbortedBuildCount,
                    hcs.TotalBuildTicks * TicksToMs,
                    hcs.MaxBuildTicks * TicksToMs,
                    hcs.TotalMainThreadBuildTicks * TicksToMs,
                    hcs.TranspilerApplyCount
                );
            }
            {
                CombatHookCapacityStats chs = CombatStateHookCapacityAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | CombatHookCap[st={0},sm={1},transApply={2}]",
                    chs.StatusTag ?? "unknown",
                    chs.StateMachineTypeName ?? "none",
                    chs.TranspilerApplyCount
                );
            }
            {
                CombatPlayersSnapshotStats cps = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | CombatPlayersSnap[st={0},transApply={1}]",
                    cps.StatusTag ?? "unknown",
                    cps.TranspilerApplyCount
                );
            }
            if (CompatConfig.EnableRegentFontLookup) {
                RegentFontLookupStats rfl = RegentFontLookupAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | RegentLookup[st={0},mode={1},slashSkip={2},nameFb={3},nodes={4},transApply={5}]",
                    rfl.StatusTag ?? "unknown",
                    rfl.Mode ?? "SlashAndChildIndex",
                    rfl.SlashMissSkips,
                    rfl.ValidNameFallbacks,
                    rfl.IndexedNodesVisited,
                    rfl.TranspilerApplyCount
                );
                RegentEmptyFontScopeStats rfs = RegentScopeAdapter.GetEmptyFontStatsSnapshot();
                RegentHighlightScopeStats rhs = RegentScopeAdapter.GetHighlightStatsSnapshot();
                RegentPortraitScopeStats rps = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                RegentTextScopeStats rts = RegentTextAndTinyCardAdapter.GetTextStatsSnapshot();
                sb.AppendFormat(
                    " | RegentScope[font={0},fontSkip={1},hl={2},hlSkip={3},hlHit={4},hlRest={5},port={6}(skip={7},hit={8},reAnim={9},rest={10},ambig={11}),txt={12}(appSkip={13},clrSkip={14},pass={15})]",
                    rfs.StatusTag ?? "unknown",
                    rfs.SkipCalls,
                    rhs.StatusTag ?? "unknown",
                    rhs.MissSkipCalls,
                    rhs.HitPassThroughCalls,
                    rhs.StateRestoredCalls,
                    rps.StatusTag ?? "unknown",
                    rps.MissSkipCalls,
                    rps.HitApplyCalls,
                    rps.AnimReusedCalls,
                    rps.StateRestoredCalls,
                    rps.AmbiguousPreservedCalls,
                    rts.StatusTag ?? "unknown",
                    rts.ApplySkipCalls,
                    rts.ClearAllSkipCalls,
                    rts.PassthroughCalls
                );
            }
            if (CompatConfig.EnableRegentResourceSafety) {
                RegentTextureCacheSafetyStats rcs = RegentPortraitAdapter.GetCacheSafetyStatsSnapshot();
                RegentPortraitSafetyStats rpss = RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot();
                RegentFrameSafetyStats rcfs = RegentFrameMaskSafetyAdapter.GetFrameSafetyStatsSnapshot();
                RegentMaskSafetyStats rmss = RegentFrameMaskSafetyAdapter.GetMaskSafetyStatsSnapshot();
                sb.AppendFormat(
                    " | RegentSafe[cache={0}(evict={1}),port={2}(skip={3},purge={4}),cf={5}(skip={6}),mask={7}(skip={8},purge={9})]",
                    rcs.StatusTag ?? "unknown",
                    rcs.CacheEvictions,
                    rpss.StatusTag ?? "unknown",
                    rpss.SkippedDisposed,
                    rpss.PurgedStateEntries,
                    rcfs.StatusTag ?? "unknown",
                    rcfs.SkippedDisposed,
                    rmss.StatusTag ?? "unknown",
                    rmss.SkippedDisposed,
                    rmss.PurgedMaskEntries
                );
            }
            if (CompatConfig.EnableRegentFxDemandGate) {
                RegentFxDemandGateStats rfx = RegentFxAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | RegentFx[st={0},omit={1},create={2},apply={3}]",
                    rfx.StatusTag ?? "unknown",
                    rfx.OmittedCalls,
                    rfx.AllowedCreateCalls,
                    rfx.TranspilerApplyCount
                );
            }
            if (CompatConfig.EnableGodotStringNameAsciiFastPath) {
                GodotStringNameAsciiStats gsa = GodotStringNameAsciiAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | StringNameAscii[st={0},calls={1},fast={2},fb={3},transApply={4}]",
                    gsa.StatusTag ?? "unknown",
                    gsa.TotalCalls,
                    gsa.AsciiFastHits,
                    gsa.FallbackCalls,
                    gsa.TranspilerApplyCount
                );
            }
            if (CompatConfig.EnableRichTextSineFastPath) {
                RichTextSineStats rts = RichTextSineAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | RichTextSine[st={0},calls={1},empty={2},nonEmpty={3},fb={4},selfTest={5},transApply={6}]",
                    rts.StatusTag ?? "unknown",
                    rts.TotalCalls,
                    rts.FastEmptyHits,
                    rts.FastNonEmptyHits,
                    rts.FallbackCalls,
                    rts.NativeSelfTestState ?? "NotRun",
                    rts.TranspilerApplyCount
                );
            }
            {
                SpirePokerSilhouetteMaskStats ssm = SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | SpSilhouette[st={0},calls={1},fast={2},fb={3},selfTest={4}]",
                    ssm.StatusTag ?? "unknown",
                    ssm.TotalCalls,
                    ssm.NativeFastHits,
                    ssm.FallbackCalls,
                    ssm.NativeSelfTestState ?? "NotRun"
                );
            }
            if (CompatConfig.EnableSpirePokerAdapter) {
                SpirePokerLiteralCacheStats spLit = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | SpLitCache[st={0},m={1}/{2},s={3}/{4},fb={5}]",
                    spLit.StatusTag ?? "unknown",
                    spLit.PatchedMethods,
                    spLit.ExpectedMethods,
                    spLit.RewrittenSites,
                    spLit.ExpectedSites,
                    spLit.FallbackCalls
                );
            }
            {
                SpirePokerAsyncLogStats spLog = SpirePokerAsyncLogAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | SpirePokerLog[st={0},enq={1},wr={2},dropQ={3},dropSz={4},dropFlt={5},trunc={6},fb={7},rot={8},bat={9},peakQ={10}/{11}B,unflush={12},to={13}]",
                    spLog.StatusTag ?? "unknown",
                    spLog.EnqueuedCount,
                    spLog.WrittenCount,
                    spLog.DroppedQueueFullCount,
                    spLog.DroppedOversizedCount,
                    spLog.DroppedFaultOrTimeoutCount,
                    spLog.TruncatedCount,
                    spLog.FallbackCalls,
                    spLog.RotationsPerformed,
                    spLog.BatchesFlushed,
                    spLog.PeakQueueEntries,
                    spLog.PeakQueueBytes,
                    spLog.UnflushedOnShutdownCount,
                    spLog.FlushTimedOut
                );
            }
            {
                CombatModSubscribersStats cms = CombatModSubscribersAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | CombatModSubs[fused={0}(skip={1},pass={2}),cardMod={3}(skip={4},hit={5}),singleton={6}(transApply={7})]",
                    cms.FusedStatusTag ?? "unknown",
                    cms.FusedSkipCount,
                    cms.FusedPassThroughCount,
                    cms.CardModStatusTag ?? "unknown",
                    cms.CardModSkipCount,
                    cms.CardModHitCount,
                    cms.SingletonStatusTag ?? "unknown",
                    cms.SingletonTranspilerApplyCount
                );
            }
            if (CompatConfig.EnableRunExternalPortraitWarmup) {
                RunExternalPortraitStats rps = RunExternalPortraitWarmupAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | RunPortWarm[st={0},packs={1},launch={2},clean={3},skipOther={4},skipClaim={5},gen={6},enq={7}(deck={8},pool={9}),dup={10},cached={11},req={12},claim={13}({14:F1}ms),evict={15},fail={16},oversize={17},liveQ={18},liveIn={19},liveRdy={20},liveDr={21},hold={22}({23}KB),peakHold={24}({25}KB),maxPump={26:F2}ms,halt={27}({28})]",
                    rps.StatusTag ?? "unknown",
                    rps.PacksTag ?? "none",
                    rps.RunLaunchCount,
                    rps.RunCleanUpCount,
                    rps.SkippedNonVerifiedCount,
                    rps.SkippedClaimedByOtherCount,
                    rps.Warmup.RunGeneration,
                    rps.Warmup.EnqueuedCount,
                    rps.Warmup.DeckEnqueuedCount,
                    rps.Warmup.PoolEnqueuedCount,
                    rps.Warmup.DedupSkippedCount,
                    rps.Warmup.AlreadyCachedCount,
                    rps.Warmup.RequestStartedCount,
                    rps.Warmup.ClaimedCount,
                    rps.Warmup.ClaimTotalTicks * TicksToMs,
                    rps.Warmup.EvictedCount,
                    rps.Warmup.FailedCount,
                    rps.Warmup.OversizedSkippedCount,
                    rps.Warmup.QueuedCount,
                    rps.Warmup.InFlightCount,
                    rps.Warmup.ReadyToClaimCount,
                    rps.Warmup.DrainingCount,
                    rps.Warmup.RetainedCount,
                    rps.Warmup.RetainedBytes / 1024L,
                    rps.Warmup.PeakRetainedCount,
                    rps.Warmup.PeakRetainedBytes / 1024L,
                    rps.Warmup.MaxPumpDurationMs,
                    rps.Warmup.HaltedByUnconfirmed,
                    rps.Warmup.HaltReason ?? "none"
                );
            }
            if (CompatConfig.EnablePreloadGcThrottle) {
                PreloadGcThrottleStats pgc = PreloadGcThrottleAdapter.GetStatsSnapshot();
                sb.AppendFormat(
                    " | PreloadGc[st={0},flows={1},runSkip={2},actSkip={3},roomSkip={4},kept={5},forcedHeap={6},forcedTo={7},normRoom={8},outPass={9},unattr={10},extra={11},maxHeapMB={12},transApply={13},roomGcCalls={14},roomGcMs={15:F2},bgRequests={16}]",
                    pgc.StatusTag ?? "unknown",
                    pgc.FlowCount,
                    pgc.RunSkipCount,
                    pgc.ActSkipCount,
                    pgc.RoomSkipCount,
                    pgc.KeptCount,
                    pgc.ForcedHeapCount,
                    pgc.ForcedTimeoutCount,
                    pgc.NormalRoomPassCount,
                    pgc.OutsideFlowPassCount,
                    pgc.UnattributedPassCount,
                    pgc.ExtraInFlowPassCount,
                    pgc.MaxHeapMB,
                    pgc.TranspilerApplyCount, pgc.TimedRoomCount, pgc.TimedRoomMs, pgc.BackgroundRoomCount
                );
            }
            if (ModLookupAdapter.MissHits > 0 || ModLookupAdapter.NameHits > 0)
                sb.AppendFormat(" | ModLookup[merchant={0},options={1}]", ModLookupAdapter.MissHits, ModLookupAdapter.NameHits);
            if (CardPoolAdapter.Empty > 0) sb.Append(" | CardPool[empty=").Append(CardPoolAdapter.Empty).Append("]");
            if (CardPoolAdapter.Batches > 0) sb.Append(" | CardPrefetch[groups=").Append(CardPoolAdapter.Batches).Append("]");
            if (CardColorAdapter.Skipped > 0) sb.Append(" | CardColor[skipped=").Append(CardColorAdapter.Skipped).Append("]");
            if (BackupTextAdapter.DecodedCount > 0) sb.Append(" | ProgressText[reads=").Append(BackupTextAdapter.DecodedCount).Append("]");
            if (ClaudeFoolAdapter.Labels > 0) sb.AppendFormat(" | CrownFont[labels={0}]", ClaudeFoolAdapter.Labels);
            if (ListenerSnapshotPool.Enabled) sb.AppendFormat(" | ListenerPool[reuse={0},new={1}]", ListenerSnapshotPool.Hits, ListenerSnapshotPool.Misses);
            _writer.Enqueue(sb.ToString());
        }

        private static string _cachedBinaryIdentity;

        public static string GetModBinaryIdentity() {
            if (_cachedBinaryIdentity != null) return _cachedBinaryIdentity;
            try {
                string loc = typeof(Diagnostics).Assembly.Location;
                if (string.IsNullOrEmpty(loc) || !File.Exists(loc)) {
                    _cachedBinaryIdentity = "ModBin[src=inmem]";
                    return _cachedBinaryIdentity;
                }
                FileInfo fi = new FileInfo(loc);
                using (SHA256 sha = SHA256.Create())
                using (FileStream fs = File.OpenRead(loc)) {
                    byte[] hash = sha.ComputeHash(fs);
                    StringBuilder hex = new StringBuilder(64);
                    for (int i = 0; i < hash.Length; i++) {
                        hex.Append(hash[i].ToString("X2"));
                    }
                    _cachedBinaryIdentity = "ModBin[bytes=" + fi.Length + ",sha256=" + hex.ToString() + ",path=" + loc + "]";
                    return _cachedBinaryIdentity;
                }
            } catch (Exception ex) {
                _cachedBinaryIdentity = "ModBin[err=" + ex.GetType().Name + "]";
                return _cachedBinaryIdentity;
            }
        }

        private static string DetectRenderBackendSafe() {
            try {
                RenderingDevice rd = RenderingServer.GetRenderingDevice();
                return rd != null ? "RenderingDevice(Vulkan/D3D)" : "Compatibility";
            } catch {
                return "unknown";
            }
        }

        private static void RotateOldSessionLogs(string logDir, int keepNewest) {
            try {
                string[] files = Directory.GetFiles(logDir, "hitch_diag_*.log");
                if (files == null || files.Length <= keepNewest) return;
                Array.Sort(files, StringComparer.Ordinal);
                int toDelete = files.Length - keepNewest;
                for (int i = 0; i < toDelete; i++) {
                    try { File.Delete(files[i]); } catch {}
                }
            } catch {}
        }
    }
}
