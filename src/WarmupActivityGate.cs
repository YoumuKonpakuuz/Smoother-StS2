using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Sts2PerfCompatFix {
    /// <summary>
    /// Shared, non-diagnostic activity gate for background warmup consumers
    /// (SpirePoker main-menu warmup and run-scoped external portrait warmup).
    /// Operates independently of EnableBasicDiagnostics and EnableVanillaTelemetry.
    /// </summary>
    internal static class WarmupActivityGate {
        private static readonly object InstallSync = new object();

        public static readonly WarmupActivityTracker Tracker = new WarmupActivityTracker();

        private static int _gateAttempted;
        private static int _combatSetupReady;
        private static int _combatSetupDepth;
        private static int _trackSpirePoker;
        private static int _trackRunPortrait;

        public static bool TrackSpirePokerActivities {
            get { return Volatile.Read(ref _trackSpirePoker) != 0; }
            set { Volatile.Write(ref _trackSpirePoker, value ? 1 : 0); }
        }

        public static bool TrackRunPortraitActivities {
            get { return Volatile.Read(ref _trackRunPortrait) != 0; }
            set { Volatile.Write(ref _trackRunPortrait, value ? 1 : 0); }
        }

        public static bool IsAnyTrackingActive {
            get { return TrackSpirePokerActivities || TrackRunPortraitActivities; }
        }

        public static bool CombatSetupTrackerReady {
            get { return Volatile.Read(ref _combatSetupReady) != 0; }
        }

        public static int CombatSetupDepth {
            get { return Volatile.Read(ref _combatSetupDepth); }
        }

        public static bool IsReady {
            get { return Tracker.IsTrackersReady && CombatSetupTrackerReady; }
        }

        public static bool IsBusyForBackgroundWarmup {
            get {
                if (!IsReady) return true;
                return Tracker.ActivePreloadCount > 0 || Tracker.ActiveSaveCount > 0 || CombatSetupDepth > 0;
            }
        }

        public static bool EnsureInstalled(PatchRegistry registry) {
            if (registry == null) return false;
            lock (InstallSync) {
                string gateKey = PatchRegistry.BuildModuleKey("WarmupActivityGate", typeof(PreloadManager).Assembly);
                if (registry.IsAdapterCompleted(gateKey)) {
                    Tracker.SetPreloadTrackerReady(true);
                    Tracker.SetSaveTrackerReady(true);
                    Volatile.Write(ref _combatSetupReady, 1);
                    return true;
                }
                if (_gateAttempted != 0) {
                    return IsReady;
                }
                _gateAttempted = 1;

                bool preloadReady = false;
                bool saveReady = false;
                bool combatReady = false;

                registry.InstallAdapter(gateKey, delegate(List<AppliedHarmonyPatch> applied) {
                    string lookupErr;
                    MethodInfo mLoadAssets = MethodLookup.ResolveNonGenericMethodExact(
                        typeof(PreloadManager),
                        "LoadAssets",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                        true,
                        typeof(AssetLoadingSession),
                        new Type[] { typeof(IEnumerable<string>), typeof(string) },
                        out lookupErr
                    );
                    MethodInfo prePreload = typeof(SpirePokerVfxWarmup).GetMethod("BeforeTrackPreload", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo postPreload = typeof(SpirePokerVfxWarmup).GetMethod("AfterTrackPreload", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo finPreload = typeof(SpirePokerVfxWarmup).GetMethod("FinalizerTrackPreload", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mLoadAssets != null && registry.TryPatchExact(gateKey, "PreloadManager.LoadAssets[WarmGate]", mLoadAssets, true, typeof(AssetLoadingSession), new Type[] { typeof(IEnumerable<string>), typeof(string) }, prePreload, postPreload, finPreload, applied)) {
                        preloadReady = true;
                    } else if (mLoadAssets == null) {
                        registry.Record(gateKey, "PreloadManager.LoadAssets[WarmGate]", HookInstallStatus.Unsupported, lookupErr ?? "Method missing");
                    }

                    MethodInfo preSave = typeof(SpirePokerVfxWarmup).GetMethod("BeforeTrackSave", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo postSaveTask = typeof(SpirePokerVfxWarmup).GetMethod("AfterTrackSave", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo finSave = typeof(SpirePokerVfxWarmup).GetMethod("FinalizerTrackSave", BindingFlags.NonPublic | BindingFlags.Static);

                    MethodInfo[] saveRunMethods = typeof(RunSaveManager).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    int saveRunMatched = 0;
                    int saveRunPatched = 0;
                    for (int i = 0; i < saveRunMethods.Length; i++) {
                        MethodInfo m = saveRunMethods[i];
                        if (!m.IsAbstract && !m.IsGenericMethodDefinition && m.Name == "SaveRun" && m.ReturnType == typeof(Task)) {
                            saveRunMatched++;
                            if (registry.TryPatch(gateKey, "RunSaveManager.SaveRun(argc=" + m.GetParameters().Length + ")[WarmGate]", m, preSave, postSaveTask, finSave, applied)) {
                                saveRunPatched++;
                            }
                        }
                    }
                    if (saveRunMatched != 2) {
                        registry.Record(gateKey, "RunSaveManager.SaveRun[WarmGate]", HookInstallStatus.Unsupported, "Expected 2 Task overloads, found " + saveRunMatched);
                    }

                    MethodInfo mSaveProg = MethodLookup.ResolveNonGenericMethodExact(
                        typeof(ProgressSaveManager),
                        "SaveProgress",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                        false,
                        typeof(void),
                        Type.EmptyTypes,
                        out lookupErr
                    );
                    bool progPatched = false;
                    if (mSaveProg != null) {
                        progPatched = registry.TryPatchExact(gateKey, "ProgressSaveManager.SaveProgress[WarmGate]", mSaveProg, false, typeof(void), Type.EmptyTypes, preSave, null, finSave, applied);
                    } else {
                        registry.Record(gateKey, "ProgressSaveManager.SaveProgress[WarmGate]", HookInstallStatus.Unsupported, lookupErr ?? "Method missing");
                    }

                    saveReady = (saveRunMatched == 2 && saveRunPatched == 2 && progPatched);

                    MethodInfo mSetUpCombat = MethodLookup.ResolveNonGenericMethodExact(
                        typeof(CombatManager),
                        "SetUpCombat",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                        false,
                        typeof(void),
                        new Type[] { typeof(CombatState) },
                        out lookupErr
                    );
                    MethodInfo preCombatSetup = typeof(WarmupActivityGate).GetMethod("BeforeTrackCombatSetup", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo finCombatSetup = typeof(WarmupActivityGate).GetMethod("FinalizerTrackCombatSetup", BindingFlags.NonPublic | BindingFlags.Static);
                    if (mSetUpCombat != null) {
                        combatReady = registry.TryPatchExact(gateKey, "CombatManager.SetUpCombat[WarmGate]", mSetUpCombat, false, typeof(void), new Type[] { typeof(CombatState) }, preCombatSetup, null, finCombatSetup, applied);
                    } else {
                        registry.Record(gateKey, "CombatManager.SetUpCombat[WarmGate]", HookInstallStatus.Unsupported, lookupErr ?? "Method missing");
                    }

                    Tracker.SetPreloadTrackerReady(preloadReady);
                    Tracker.SetSaveTrackerReady(saveReady);
                    Volatile.Write(ref _combatSetupReady, combatReady ? 1 : 0);

                    if (!preloadReady || !saveReady || !combatReady) {
                        return (preloadReady || saveReady || combatReady) ? AdapterInstallResult.Degraded : AdapterInstallResult.Failed;
                    }
                    return AdapterInstallResult.Completed;
                });

                return IsReady;
            }
        }

        internal static void EnterCombatSetupForTest() {
            Interlocked.Increment(ref _combatSetupDepth);
        }

        internal static void ExitCombatSetupForTest() {
            int val = Interlocked.Decrement(ref _combatSetupDepth);
            if (val < 0) Interlocked.Exchange(ref _combatSetupDepth, 0);
        }

        internal static void SetCombatSetupReadyForTest(bool ready) {
            Volatile.Write(ref _combatSetupReady, ready ? 1 : 0);
        }

        private static void BeforeTrackCombatSetup(out WarmGateScope __state) {
            CombatCodeWarmup.PauseForCombat();
            bool active = IsAnyTrackingActive;
            __state = new WarmGateScope { Active = active };
            if (active) Interlocked.Increment(ref _combatSetupDepth);
        }

        private static Exception FinalizerTrackCombatSetup(ref WarmGateScope __state, Exception __exception) {
            if (__state.Active) {
                __state.Active = false;
                int val = Interlocked.Decrement(ref _combatSetupDepth);
                if (val < 0) Interlocked.Exchange(ref _combatSetupDepth, 0);
            }
            return __exception;
        }
    }
}
