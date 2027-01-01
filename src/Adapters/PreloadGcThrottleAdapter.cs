using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2PerfCompatFix {
    internal enum PreloadGcSite {
        Run = 0,
        Act = 1,
        Room = 2
    }

    internal enum PreloadGcFlowKind {
        StartRun = 0,
        LoadRun = 1
    }

    internal enum PreloadGcDecision {
        PassOutsideMainThread = 0,
        PassOutsideFlow = 1,
        PassUnknownSite = 2,
        KeepFirstAct = 3,
        KeepFallbackRoom = 4,
        SkipInFlowRun = 5,
        SkipDuplicateAct = 6,
        SkipInFlowRoom = 7,
        ForceHeap = 8,
        ForceTimeout = 9,
        PassUnattributedCall = 10,
        PassExtraRunInFlow = 11,
        PassExtraActInFlow = 12,
        PassExtraRoomInFlow = 13
    }

    internal struct PreloadGcFlowScope {
        public bool Active;
        public long FlowId;
        public long PreviousFlowId;
        public bool HandedOffToTask;
        public bool ContextRestored;
    }

    internal struct PreloadGcThrottleStats {
        public string StatusTag;
        public long FlowCount;
        public long RunSkipCount;
        public long ActSkipCount;
        public long RoomSkipCount;
        public long KeptCount;
        public long ForcedHeapCount;
        public long ForcedTimeoutCount;
        public long NormalRoomPassCount;
        public long BackgroundRoomCount;
        public long TimedRoomCount;
        public double TimedRoomMs;
        public long OutsideFlowPassCount;
        public long UnattributedPassCount;
        public long ExtraInFlowPassCount;
        public long MaxHeapMB;
        public long TranspilerApplyCount;
    }

    internal sealed class PreloadGcThrottlePolicy {
        public const double DefaultMaxFlowWindowMs = 5000.0;
        public const long DefaultHeapFallbackBytes = 256L * 1024L * 1024L;

        private readonly object _sync = new object();
        private readonly double _maxFlowWindowMs;
        private readonly long _heapFallbackBytes;
        private readonly double _ticksToMs;

        private long _nextFlowId;
        private long _activeFlowId;
        private long _activeStartTicks;
        private bool _keptVanillaGc;
        private bool _runSeenInFlow;
        private bool _actSkippedInFlow;
        private bool _roomSeenInFlow;

        private long _flowCount;
        private long _runSkipCount;
        private long _actSkipCount;
        private long _roomSkipCount;
        private long _keptCount;
        private long _forcedHeapCount;
        private long _forcedTimeoutCount;
        private long _normalRoomPassCount;
        private long _outsideFlowPassCount;
        private long _unattributedPassCount;
        private long _extraInFlowPassCount;
        private long _maxHeapBytes;

        public PreloadGcThrottlePolicy(double maxFlowWindowMs, long heapFallbackBytes, double ticksToMs) {
            _maxFlowWindowMs = maxFlowWindowMs > 0.0 ? maxFlowWindowMs : DefaultMaxFlowWindowMs;
            _heapFallbackBytes = heapFallbackBytes > 0L ? heapFallbackBytes : DefaultHeapFallbackBytes;
            _ticksToMs = ticksToMs > 0.0 ? ticksToMs : (1000.0 / Stopwatch.Frequency);
        }

        public bool HasActiveFlow {
            get {
                lock (_sync) {
                    return _activeFlowId != 0L;
                }
            }
        }

        public long BeginLaunchFlow(long nowTicks) {
            lock (_sync) {
                long id = ++_nextFlowId;
                _activeFlowId = id;
                _activeStartTicks = nowTicks;
                _keptVanillaGc = false;
                _runSeenInFlow = false;
                _actSkippedInFlow = false;
                _roomSeenInFlow = false;
                _flowCount++;
                return id;
            }
        }

        public void EndLaunchFlow(long flowId) {
            if (flowId == 0L) return;
            lock (_sync) {
                if (_activeFlowId == flowId) {
                    _activeFlowId = 0L;
                    _keptVanillaGc = false;
                    _runSeenInFlow = false;
                    _actSkippedInFlow = false;
                    _roomSeenInFlow = false;
                }
            }
        }

        public bool ShouldExecuteVanillaGc(
            PreloadGcSite site,
            long callerFlowId,
            long nowTicks,
            long totalMemoryBytes,
            bool isMainThread,
            out PreloadGcDecision decision
        ) {
            lock (_sync) {
                if (totalMemoryBytes > _maxHeapBytes) {
                    _maxHeapBytes = totalMemoryBytes;
                }

                if (!isMainThread) {
                    _outsideFlowPassCount++;
                    decision = PreloadGcDecision.PassOutsideMainThread;
                    return true;
                }

                if (_activeFlowId == 0L) {
                    if (site == PreloadGcSite.Room) {
                        _normalRoomPassCount++;
                    } else {
                        _outsideFlowPassCount++;
                    }
                    decision = PreloadGcDecision.PassOutsideFlow;
                    return true;
                }

                if (callerFlowId == 0L || callerFlowId != _activeFlowId) {
                    if (site == PreloadGcSite.Room) {
                        _normalRoomPassCount++;
                    } else {
                        _outsideFlowPassCount++;
                    }
                    _unattributedPassCount++;
                    decision = PreloadGcDecision.PassUnattributedCall;
                    return true;
                }

                double elapsedMs = (nowTicks - _activeStartTicks) * _ticksToMs;
                if (elapsedMs >= _maxFlowWindowMs) {
                    _activeFlowId = 0L;
                    _keptVanillaGc = false;
                    _runSeenInFlow = false;
                    _actSkippedInFlow = false;
                    _roomSeenInFlow = false;
                    _forcedTimeoutCount++;
                    decision = PreloadGcDecision.ForceTimeout;
                    return true;
                }

                if (totalMemoryBytes >= _heapFallbackBytes) {
                    _keptVanillaGc = true;
                    if (site == PreloadGcSite.Run) {
                        _runSeenInFlow = true;
                    } else if (site == PreloadGcSite.Room) {
                        _roomSeenInFlow = true;
                    }
                    _forcedHeapCount++;
                    decision = PreloadGcDecision.ForceHeap;
                    return true;
                }

                switch (site) {
                    case PreloadGcSite.Run:
                        if (!_runSeenInFlow) {
                            _runSeenInFlow = true;
                            _runSkipCount++;
                            decision = PreloadGcDecision.SkipInFlowRun;
                            return false;
                        }
                        _extraInFlowPassCount++;
                        _outsideFlowPassCount++;
                        decision = PreloadGcDecision.PassExtraRunInFlow;
                        return true;
                    case PreloadGcSite.Act:
                        if (!_keptVanillaGc) {
                            _keptVanillaGc = true;
                            _keptCount++;
                            decision = PreloadGcDecision.KeepFirstAct;
                            return true;
                        }
                        if (!_actSkippedInFlow) {
                            _actSkippedInFlow = true;
                            _actSkipCount++;
                            decision = PreloadGcDecision.SkipDuplicateAct;
                            return false;
                        }
                        _extraInFlowPassCount++;
                        _outsideFlowPassCount++;
                        decision = PreloadGcDecision.PassExtraActInFlow;
                        return true;
                    case PreloadGcSite.Room:
                        if (_roomSeenInFlow) {
                            _normalRoomPassCount++;
                            _extraInFlowPassCount++;
                            decision = PreloadGcDecision.PassExtraRoomInFlow;
                            return true;
                        }
                        _roomSeenInFlow = true;
                        if (_keptVanillaGc) {
                            _roomSkipCount++;
                            decision = PreloadGcDecision.SkipInFlowRoom;
                            return false;
                        }
                        _keptVanillaGc = true;
                        _keptCount++;
                        decision = PreloadGcDecision.KeepFallbackRoom;
                        return true;
                    default:
                        _outsideFlowPassCount++;
                        decision = PreloadGcDecision.PassUnknownSite;
                        return true;
                }
            }
        }

        public PreloadGcThrottleStats CopyCounters(string statusTag, long transpilerApplyCount) {
            lock (_sync) {
                PreloadGcThrottleStats stats = new PreloadGcThrottleStats();
                stats.StatusTag = statusTag;
                stats.FlowCount = _flowCount;
                stats.RunSkipCount = _runSkipCount;
                stats.ActSkipCount = _actSkipCount;
                stats.RoomSkipCount = _roomSkipCount;
                stats.KeptCount = _keptCount;
                stats.ForcedHeapCount = _forcedHeapCount;
                stats.ForcedTimeoutCount = _forcedTimeoutCount;
                stats.NormalRoomPassCount = _normalRoomPassCount;
                stats.OutsideFlowPassCount = _outsideFlowPassCount;
                stats.UnattributedPassCount = _unattributedPassCount;
                stats.ExtraInFlowPassCount = _extraInFlowPassCount;
                stats.MaxHeapMB = _maxHeapBytes / (1024L * 1024L);
                stats.TranspilerApplyCount = transpilerApplyCount;
                return stats;
            }
        }
    }

    // The launch policy keeps a blocking full collection. A later ordinary room still
    // requests its full GC but may let the workstation runtime perform it concurrently.
    public static class PreloadGcThrottleBridge {
        // Updated only by the main thread at a verified, out-of-flow room call site.
        internal static long TimedRooms, TotalRoomTicks, BackgroundRequests;

        internal static bool CanUseBackground(long heap, long memoryLoad, long threshold,
            bool server, System.Runtime.GCLatencyMode latency, bool roomOnly = false, long completedRooms = 0) {
            // When another mod owns startup, preserve the engine's first ordinary
            // room collection. Avoid shifting this pause onto the first input.
            // TimedRooms counts only completed out-of-flow requests on the main thread.
            if (roomOnly && completedRooms <= 0) return false;
            return !server && latency == System.Runtime.GCLatencyMode.Interactive &&
                heap > 0 && heap < PreloadGcThrottlePolicy.DefaultHeapFallbackBytes &&
                // Compare like-for-like readings from the last collection.
                // The runtime already accounts for the machine's memory budget.
                memoryLoad > 0 && memoryLoad < threshold;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void HandlePreloadGc(int siteValue) {
            bool main = Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId;
            long heap = GC.GetTotalMemory(false);
            long flow = PreloadGcThrottleAdapter.GetCurrentCallerFlowId();
            PreloadGcDecision decision;
            if (!PreloadGcThrottleAdapter.Policy.ShouldExecuteVanillaGc(
                (PreloadGcSite)siteValue, flow, Stopwatch.GetTimestamp(), heap, main, out decision)) return;

            if (!main || flow != 0 || (PreloadGcSite)siteValue != PreloadGcSite.Room ||
                decision != PreloadGcDecision.PassOutsideFlow) {
                GC.Collect();
                return;
            }

            long start = Stopwatch.GetTimestamp();
            GCMemoryInfo info = GC.GetGCMemoryInfo();
            if (CanUseBackground(heap, info.MemoryLoadBytes, info.HighMemoryLoadThresholdBytes,
                System.Runtime.GCSettings.IsServerGC, System.Runtime.GCSettings.LatencyMode,
                PreloadGcThrottleAdapter.RoomOnly, TimedRooms)) {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, false, false);
                BackgroundRequests++;
            } else {
                GC.Collect();
            }
            TimedRooms++;
            TotalRoomTicks += Stopwatch.GetTimestamp() - start;
        }
    }

    /// <summary>
    /// PreloadManager launch deduplication and ordinary room scheduling.
    /// Brackets NGame.StartRun and NGame.LoadRun (covering new game, save load, and QuickRestart)
    /// and replaces only the single verified GC.Collect() instruction inside PreloadManager.LoadRunAssets,
    /// LoadActAssets, and LoadRoomAssets async state machines. Guarantees at least 1 vanilla GC.Collect()
    /// per launch sequence, caps the launch window at 5.0s, falls back to vanilla at >= 256 MiB heap,
    /// and preserves the full GC request on each ordinary room transition.
    /// </summary>
    internal static class PreloadGcThrottleAdapter {
        internal static readonly PreloadGcThrottlePolicy Policy = new PreloadGcThrottlePolicy(
            PreloadGcThrottlePolicy.DefaultMaxFlowWindowMs,
            PreloadGcThrottlePolicy.DefaultHeapFallbackBytes,
            MainThreadFrameClock.TicksToMs
        );

        private static readonly AsyncLocal<long> CurrentLaunchFlowId = new AsyncLocal<long>();

        internal static long GetCurrentCallerFlowId() {
            return CurrentLaunchFlowId.Value;
        }

        private static bool _installAttempted;
        private static bool _installed;
        private static string _statusTag = "NotInstalled";
        private static long _transpilerApplyCount;

        internal static bool RoomOnly { get { return _targetRunMoveNext == null; } }
        private static MethodInfo _targetRunMoveNext;
        private static MethodInfo _targetActMoveNext;
        private static MethodInfo _targetRoomMoveNext;
        private static MethodInfo _targetGcCollect;
        private static MethodInfo _bridgeHandlePreloadGc;

        public static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnablePreloadGcThrottle || registry == null) return;
            if (_installAttempted) return;
            _installAttempted = true;

            string adapterKey = "PreloadGcThrottle:" + PatchRegistry.BuildModuleKey("sts2", typeof(PreloadManager).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) {
                _installed = true;
                _statusTag = "Active(Reused)";
                return;
            }

            MethodInfo mStartRun = null;
            MethodInfo mLoadRun = null;
            MethodInfo mLoadRunAssets = null;
            MethodInfo mLoadActAssets = null;
            MethodInfo mLoadRoomAssets = null;
            MethodInfo runMoveNext = null;
            MethodInfo actMoveNext = null;
            MethodInfo roomMoveNext = null;

            string resolveErr;
            if (!ResolveTargets(
                out mStartRun,
                out mLoadRun,
                out mLoadRunAssets,
                out mLoadActAssets,
                out mLoadRoomAssets,
                out runMoveNext,
                out actMoveNext,
                out roomMoveNext,
                out resolveErr)) {
                _statusTag = "Skipped(" + resolveErr + ")";
                registry.Record(adapterKey, "PreloadGcThrottle.Targets", HookInstallStatus.Unsupported, resolveErr);
                return;
            }

            // A mod may own the launch task and call it again asynchronously.
            // Never rewrite that chain. A verified room state machine can still
            // schedule normal room GC, without skipping a single launch GC.
            string guardErr;
            bool roomOnly;
            if (!SelectSites(mLoadRunAssets, mLoadActAssets, mLoadRoomAssets,
                runMoveNext, actMoveNext, roomMoveNext, out roomOnly, out guardErr)) {
                _statusTag = "Skipped(" + guardErr + ")";
                registry.Record(adapterKey, "PreloadGcThrottle.ExternalGuard", HookInstallStatus.Unsupported, guardErr);
                return;
            }

            MethodInfo mGcCollect = typeof(GC).GetMethod("Collect", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            MethodInfo mBridge = typeof(PreloadGcThrottleBridge).GetMethod("HandlePreloadGc", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null, new Type[] { typeof(int) }, null);
            if (mGcCollect == null || mBridge == null) {
                _statusTag = "Skipped(BridgeResolveFailed)";
                registry.Record(adapterKey, "PreloadGcThrottle.Bridge", HookInstallStatus.Unsupported, "GC.Collect or bridge missing");
                return;
            }

            if (!VerifyExactlyOneGcCollectCall(roomMoveNext, mGcCollect) ||
                (!roomOnly && (!VerifyExactlyOneGcCollectCall(runMoveNext, mGcCollect) ||
                               !VerifyExactlyOneGcCollectCall(actMoveNext, mGcCollect)))) {
                _statusTag = "Skipped(UnexpectedGcCollectCount)";
                registry.Record(adapterKey, "PreloadGcThrottle.IL", HookInstallStatus.Unsupported, "Expected exactly 1 zero-arg GC.Collect() in each selected MoveNext");
                return;
            }

            _targetRunMoveNext = roomOnly ? null : runMoveNext;
            _targetActMoveNext = roomOnly ? null : actMoveNext;
            _targetRoomMoveNext = roomMoveNext;
            _targetGcCollect = mGcCollect;
            _bridgeHandlePreloadGc = mBridge;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                MethodInfo preFlow = typeof(PreloadGcThrottleAdapter).GetMethod("BeforeLaunchFlow", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo postFlow = typeof(PreloadGcThrottleAdapter).GetMethod("AfterLaunchFlow", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finFlow = typeof(PreloadGcThrottleAdapter).GetMethod("FinalizerLaunchFlow", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo trans = typeof(PreloadGcThrottleAdapter).GetMethod("MoveNextTranspiler", BindingFlags.NonPublic | BindingFlags.Static);

                if (!registry.TryPatchExact(adapterKey, "NGame.StartRun(RunState)[B3]", mStartRun, false, typeof(Task), new Type[] { typeof(RunState) }, preFlow, postFlow, finFlow, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryPatchExact(adapterKey, "NGame.LoadRun(RunState,SerializableRoom)[B3]", mLoadRun, false, typeof(Task), new Type[] { typeof(RunState), typeof(SerializableRoom) }, preFlow, postFlow, finFlow, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!roomOnly && !registry.TryTranspile(adapterKey, "PreloadManager.LoadRunAssets.MoveNext[B3]", runMoveNext, trans, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!roomOnly && !registry.TryTranspile(adapterKey, "PreloadManager.LoadActAssets.MoveNext[B3]", actMoveNext, trans, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryTranspile(adapterKey, "PreloadManager.LoadRoomAssets.MoveNext[B3]", roomMoveNext, trans, applied)) {
                    return AdapterInstallResult.Failed;
                }
                return roomOnly ? AdapterInstallResult.Degraded : AdapterInstallResult.Completed;
            });

            if (ok) {
                _installed = true;
                _statusTag = roomOnly ? "Active(BackgroundRoomsOnly:" + guardErr + ")" : "Active(BackgroundRooms)";
            } else {
                _installed = false;
                _statusTag = "Failed(Rollback)";
            }
        }

        internal static bool ResolveTargets(
            out MethodInfo mStartRun,
            out MethodInfo mLoadRun,
            out MethodInfo mLoadRunAssets,
            out MethodInfo mLoadActAssets,
            out MethodInfo mLoadRoomAssets,
            out MethodInfo runMoveNext,
            out MethodInfo actMoveNext,
            out MethodInfo roomMoveNext,
            out string err
        ) {
            mStartRun = null;
            mLoadRun = null;
            mLoadRunAssets = null;
            mLoadActAssets = null;
            mLoadRoomAssets = null;
            runMoveNext = null;
            actMoveNext = null;
            roomMoveNext = null;

            mStartRun = MethodLookup.ResolveNonGenericMethodExact(
                typeof(NGame),
                "StartRun",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false,
                typeof(Task),
                new Type[] { typeof(RunState) },
                out err
            );
            if (mStartRun == null) { err = "MissingStartRun"; return false; }

            mLoadRun = MethodLookup.ResolveNonGenericMethodExact(
                typeof(NGame),
                "LoadRun",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false,
                typeof(Task),
                new Type[] { typeof(RunState), typeof(SerializableRoom) },
                out err
            );
            if (mLoadRun == null) { err = "MissingLoadRun"; return false; }

            mLoadRunAssets = MethodLookup.ResolveNonGenericMethodExact(
                typeof(PreloadManager),
                "LoadRunAssets",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                typeof(Task),
                new Type[] { typeof(IEnumerable<CharacterModel>) },
                out err
            );
            if (mLoadRunAssets == null) { err = "MissingLoadRunAssets"; return false; }

            mLoadActAssets = MethodLookup.ResolveNonGenericMethodExact(
                typeof(PreloadManager),
                "LoadActAssets",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                typeof(Task),
                new Type[] { typeof(ActModel) },
                out err
            );
            if (mLoadActAssets == null) { err = "MissingLoadActAssets"; return false; }

            mLoadRoomAssets = MethodLookup.ResolveNonGenericMethodExact(
                typeof(PreloadManager),
                "LoadRoomAssets",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                typeof(Task),
                new Type[] { typeof(string), typeof(IEnumerable<string>) },
                out err
            );
            if (mLoadRoomAssets == null) { err = "MissingLoadRoomAssets"; return false; }

            runMoveNext = ResolveAsyncMoveNext(mLoadRunAssets);
            actMoveNext = ResolveAsyncMoveNext(mLoadActAssets);
            roomMoveNext = ResolveAsyncMoveNext(mLoadRoomAssets);
            if (runMoveNext == null || actMoveNext == null || roomMoveNext == null) {
                err = "MissingAsyncMoveNext";
                return false;
            }

            err = null;
            return true;
        }

        internal static MethodInfo ResolveAsyncMoveNext(MethodInfo asyncMethod) {
            if (asyncMethod == null) return null;
            AsyncStateMachineAttribute attr = asyncMethod.GetCustomAttribute<AsyncStateMachineAttribute>(false);
            if (attr == null || attr.StateMachineType == null) return null;
            return attr.StateMachineType.GetMethod(
                "MoveNext",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null
            );
        }

        internal static bool SelectSites(
            MethodInfo mRun, MethodInfo mAct, MethodInfo mRoom,
            MethodInfo runMoveNext, MethodInfo actMoveNext, MethodInfo roomMoveNext,
            out bool roomOnly, out string reason
        ) {
            roomOnly = false;
            // Room conflicts take precedence even if a launch patch is present.
            if (Conflicts(mRoom, out reason) || Conflicts(roomMoveNext, out reason)) return false;
            roomOnly = Conflicts(mRun, out reason) || Conflicts(runMoveNext, out reason) ||
                       Conflicts(mAct, out reason) || Conflicts(actMoveNext, out reason);
            return true;
        }

        private static bool Conflicts(MethodInfo method, out string reason) {
            Patches p = Harmony.GetPatchInfo(method);
            if (p != null && (p.Prefixes.Count != 0 || p.Transpilers.Count != 0 || p.Finalizers.Count != 0)) {
                reason = "ExternalPatchOn:" + method.Name;
                return true;
            }
            reason = null;
            return false;
        }

        internal static bool VerifyExactlyOneGcCollectCall(MethodInfo moveNext, MethodInfo mGcCollect) {
            if (moveNext == null || mGcCollect == null) return false;
            IList<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(moveNext, null);
            if (instructions == null) return false;
            int count = 0;
            for (int i = 0; i < instructions.Count; i++) {
                if (IlGuardHelper.IsCallTo(instructions[i], OpCodes.Call, mGcCollect)) {
                    count++;
                }
            }
            return count == 1;
        }

        internal static void BeforeLaunchFlow(out PreloadGcFlowScope __state) {
            if (Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) {
                __state = new PreloadGcFlowScope();
                return;
            }
            long prev = CurrentLaunchFlowId.Value;
            long id = Policy.BeginLaunchFlow(Stopwatch.GetTimestamp());
            CurrentLaunchFlowId.Value = id;
            __state = new PreloadGcFlowScope {
                Active = true,
                FlowId = id,
                PreviousFlowId = prev,
                HandedOffToTask = false,
                ContextRestored = false
            };
        }

        internal static void AfterLaunchFlow(Task __result, ref PreloadGcFlowScope __state) {
            if (!__state.Active) return;
            if (!__state.ContextRestored) {
                CurrentLaunchFlowId.Value = __state.PreviousFlowId;
                __state.ContextRestored = true;
            }
            if (__result != null && !__result.IsCompleted) {
                long capturedId = __state.FlowId;
                __state.HandedOffToTask = true;
                __result.ContinueWith(
                    delegate { Policy.EndLaunchFlow(capturedId); },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            } else {
                Policy.EndLaunchFlow(__state.FlowId);
                __state.Active = false;
            }
        }

        internal static Exception FinalizerLaunchFlow(ref PreloadGcFlowScope __state, Exception __exception) {
            if (__state.Active) {
                if (!__state.ContextRestored) {
                    CurrentLaunchFlowId.Value = __state.PreviousFlowId;
                    __state.ContextRestored = true;
                }
                if (!__state.HandedOffToTask) {
                    Policy.EndLaunchFlow(__state.FlowId);
                    __state.Active = false;
                }
            }
            return __exception;
        }

        private static IEnumerable<CodeInstruction> MoveNextTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase originalMethod) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            PreloadGcSite site;
            if (IlGuardHelper.MethodEquals(originalMethod as MethodInfo, _targetRunMoveNext)) {
                site = PreloadGcSite.Run;
            } else if (IlGuardHelper.MethodEquals(originalMethod as MethodInfo, _targetActMoveNext)) {
                site = PreloadGcSite.Act;
            } else if (IlGuardHelper.MethodEquals(originalMethod as MethodInfo, _targetRoomMoveNext)) {
                site = PreloadGcSite.Room;
            } else {
                throw new InvalidOperationException("PreloadGcThrottle transpiler invoked on unexpected method.");
            }

            List<CodeInstruction> rewritten = RewriteMoveNextInstructions(original, site, _targetGcCollect, _bridgeHandlePreloadGc);
            Interlocked.Increment(ref _transpilerApplyCount);
            return rewritten;
        }

        internal static List<CodeInstruction> RewriteMoveNextInstructions(
            IList<CodeInstruction> original,
            PreloadGcSite site,
            MethodInfo mGcCollect,
            MethodInfo mBridge
        ) {
            if (original == null || mGcCollect == null || mBridge == null) {
                throw new InvalidOperationException("Invalid PreloadGcThrottle transpiler inputs.");
            }

            int matchIndex = -1;
            int matchCount = 0;
            for (int i = 0; i < original.Count; i++) {
                if (IlGuardHelper.IsCallTo(original[i], OpCodes.Call, mGcCollect)) {
                    matchIndex = i;
                    matchCount++;
                }
            }
            if (matchCount != 1) {
                throw new InvalidOperationException("Expected exactly 1 GC.Collect() call in MoveNext, found " + matchCount);
            }

            List<CodeInstruction> output = new List<CodeInstruction>(original.Count + 1);
            for (int i = 0; i < original.Count; i++) {
                if (i == matchIndex) {
                    CodeInstruction callInsn = original[i];
                    CodeInstruction loadSite = new CodeInstruction(OpCodes.Ldc_I4, (int)site);
                    if (callInsn.labels != null && callInsn.labels.Count > 0) {
                        loadSite.labels.AddRange(callInsn.labels);
                    }
                    if (callInsn.blocks != null && callInsn.blocks.Count > 0) {
                        loadSite.blocks.AddRange(callInsn.blocks);
                    }
                    output.Add(loadSite);
                    output.Add(new CodeInstruction(OpCodes.Call, mBridge));
                } else {
                    output.Add(original[i]);
                }
            }
            return output;
        }

        public static PreloadGcThrottleStats GetStatsSnapshot() {
            PreloadGcThrottleStats stats = Policy.CopyCounters(
                _installed ? _statusTag : (_statusTag ?? "NotInstalled"),
                Interlocked.Read(ref _transpilerApplyCount)
            );
            stats.BackgroundRoomCount = PreloadGcThrottleBridge.BackgroundRequests;
            stats.TimedRoomCount = PreloadGcThrottleBridge.TimedRooms;
            stats.TimedRoomMs = PreloadGcThrottleBridge.TotalRoomTicks * (1000.0 / Stopwatch.Frequency);
            return stats;
        }
    }
}
