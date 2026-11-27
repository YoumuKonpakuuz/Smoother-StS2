using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Platform.Steam;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Sts2PerfCompatFix {
    internal struct AllocCallScope {
        public bool Entered;
        public bool IsTopLevel;
        public bool TaskHandled;
        public long StartTicks;
        public long StartAllocBytes;
        public CallScope DepthScope;
    }

    internal struct FinalizeObsScope {
        public bool Active;
        public long StartTicks;
    }

    internal struct AddToCacheObsScope {
        public bool Entered;
        public bool InsideFinalize;
        public long StartTicks;
    }

    internal struct LocalWriteScope {
        public bool Entered;
        public bool IsTopLevel;
        public bool IsMainThread;
        public long StartTicks;
    }

    internal static class VanillaTelemetryAdapter {
        private static Action _onAttachMonitor;
        public static bool CardSignalsReady { get; private set; }

        private static bool _inFinalizeObs;
        private static bool _finObsHasGetProbe;
        private static long _finObsGetTicks;
        private static long _finObsAddTicks;
        private static int _finObsItems;
        private static long _finObsLastItemGetTicks;
        private static bool _finObsLastItemHasGet;
        [ThreadStatic]
        private static int _tlLocalLogicalDepth;

        internal static void ResetObsStateForTest(bool hasGetProbe) {
            _inFinalizeObs = false;
            _finObsHasGetProbe = hasGetProbe;
            _finObsGetTicks = 0L;
            _finObsAddTicks = 0L;
            _finObsItems = 0;
            _finObsLastItemGetTicks = 0L;
            _finObsLastItemHasGet = false;
            _tlLocalLogicalDepth = 0;
        }

        public static void TryInstallVanilla(PatchRegistry registry, Action onAttachMonitor) {
            if (registry == null) return;
            _onAttachMonitor = onAttachMonitor;

            if (CompatConfig.EnableBasicDiagnostics) {
                InstallCardSignals(registry);
            }
            if (CompatConfig.EnableBasicDiagnostics && CompatConfig.EnableVanillaTelemetry) {
                InstallTelemetry(registry);
            }
        }

        internal static void InstallCardSignals(PatchRegistry registry) {
            string cardKey = PatchRegistry.BuildModuleKey("VanillaCardSignals", typeof(NCard).Assembly);
            if (registry.IsAdapterCompleted(cardKey)) return;

            bool ok = registry.InstallAdapter(cardKey, delegate(List<AppliedHarmonyPatch> applied) {
                CardSignalsReady = false;
                MethodInfo preCard = typeof(VanillaTelemetryAdapter).GetMethod("BeforeCardUi", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finCard = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerCardUi", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo postCardExit = typeof(VanillaTelemetryAdapter).GetMethod("AfterCardExitTree", BindingFlags.NonPublic | BindingFlags.Static);

                MethodInfo mReady = typeof(NCard).GetMethod("_Ready", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo mReload = typeof(NCard).GetMethod("Reload", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo mExit = typeof(NCard).GetMethod("_ExitTree", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);

                if (!registry.TryPatchExact(cardKey, "NCard._Ready()", mReady, false, typeof(void), Type.EmptyTypes, preCard, null, finCard, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(cardKey, "NCard.Reload()", mReload, false, typeof(void), Type.EmptyTypes, preCard, null, finCard, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(cardKey, "NCard._ExitTree()", mExit, false, typeof(void), Type.EmptyTypes, null, postCardExit, null, applied)) return AdapterInstallResult.Failed;

                CardSignalsReady = true;
                return AdapterInstallResult.Completed;
            });

            if (!ok) {
                CardSignalsReady = false;
            }
        }

        private static void InstallTelemetry(PatchRegistry registry) {
            string adapterKey = PatchRegistry.BuildModuleKey("VanillaTelemetry", typeof(NCard).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                bool degraded = false;
                int installed = 0;

                MethodInfo preSimple = typeof(VanillaTelemetryAdapter).GetMethod("BeforeSimple", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preAnySimple = typeof(VanillaTelemetryAdapter).GetMethod("BeforeAnyThreadSimple", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preAlloc = typeof(VanillaTelemetryAdapter).GetMethod("BeforeAllocSimple", BindingFlags.NonPublic | BindingFlags.Static);

                if (PatchOptionalExact(registry, adapterKey, "NGame._Ready()", typeof(NGame), "_Ready", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), Type.EmptyTypes, null, typeof(VanillaTelemetryAdapter).GetMethod("AfterNGameReady", BindingFlags.NonPublic | BindingFlags.Static), null, applied)) installed++; else degraded = true;

                try {
                    MethodInfo mToSave = FindUniqueInstanceMethodByArgCount(typeof(RunManager), "ToSave", 1);
                    if (registry.TryPatch(adapterKey, "RunManager.ToSave(AbstractRoom)", mToSave, preAlloc, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerToSave", BindingFlags.NonPublic | BindingFlags.Static), applied)) {
                        installed++;
                    } else {
                        degraded = true;
                    }
                } catch (Exception exToSave) {
                    registry.Record(adapterKey, "RunManager.ToSave(AbstractRoom)", HookInstallStatus.Unsupported, "Lookup error: " + exToSave.GetType().Name + ": " + exToSave.Message);
                    degraded = true;
                }

                if (PatchOptionalExact(registry, adapterKey, "ProgressSaveManager.SaveProgress()", typeof(ProgressSaveManager), "SaveProgress", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, null, Type.EmptyTypes, preAlloc, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerSaveProgress", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                try {
                    MethodInfo preSaveRun = typeof(VanillaTelemetryAdapter).GetMethod("BeforeSaveRun", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo postSaveRun = typeof(VanillaTelemetryAdapter).GetMethod("AfterSaveRun", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo finSaveRun = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerSaveRun", BindingFlags.NonPublic | BindingFlags.Static);
                    int saveRunOk = PatchExpectedTaskOverloads(registry, adapterKey, typeof(RunSaveManager), "SaveRun", false, 2, preSaveRun, postSaveRun, finSaveRun, applied);
                    installed += saveRunOk;
                    if (saveRunOk != 2) degraded = true;
                } catch (Exception exSaveRun) {
                    registry.Record(adapterKey, "RunSaveManager.SaveRun", HookInstallStatus.Unsupported, "Lookup error: " + exSaveRun.GetType().Name + ": " + exSaveRun.Message);
                    degraded = true;
                }

                if (PatchOptionalExact(registry, adapterKey, "SteamRemoteSaveStore.WriteFile(string,byte[])", typeof(SteamRemoteSaveStore), "WriteFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, null, new Type[] { typeof(string), typeof(byte[]) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerSteamWrite", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                if (PatchOptionalExact(registry, adapterKey, "CloudSaveStore.WriteFile(string,byte[])", typeof(CloudSaveStore), "WriteFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, null, new Type[] { typeof(string), typeof(byte[]) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerCloudWriteBytes", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;
                if (PatchOptionalExact(registry, adapterKey, "CloudSaveStore.WriteFile(string,string)", typeof(CloudSaveStore), "WriteFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, null, new Type[] { typeof(string), typeof(string) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerCloudWriteString", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                // R03: Patch leaf GodotFileIo stages BEFORE callers to prevent JIT inlining, with StoreBufferToFile correctly bound as instance method
                if (PatchOptionalExact(registry, adapterKey, "GodotFileIo.FsyncFile(string)", typeof(GodotFileIo), "FsyncFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly, true, typeof(void), new Type[] { typeof(string) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalFsync", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;
                if (PatchOptionalExact(registry, adapterKey, "GodotFileIo.RenameFile(string,string)", typeof(GodotFileIo), "RenameFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), new Type[] { typeof(string), typeof(string) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalRename", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;
                if (PatchOptionalExact(registry, adapterKey, "GodotFileIo.StoreBufferToFile(string,byte[],string)", typeof(GodotFileIo), "StoreBufferToFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), new Type[] { typeof(string), typeof(byte[]), typeof(string) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalStoreBuffer", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;
                if (PatchOptionalExact(registry, adapterKey, "GodotFileIo.CopyBackup(string)", typeof(GodotFileIo), "CopyBackup", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), new Type[] { typeof(string) }, preAnySimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalBackup", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                MethodInfo preLocalLogical = typeof(VanillaTelemetryAdapter).GetMethod("BeforeLocalLogicalWrite", BindingFlags.NonPublic | BindingFlags.Static);
                if (PatchOptionalExact(registry, adapterKey, "GodotFileIo.WriteFile(string,byte[])", typeof(GodotFileIo), "WriteFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), new Type[] { typeof(string), typeof(byte[]) }, preLocalLogical, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalLogicalWriteBytes", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;
                if (PatchOptionalExact(registry, adapterKey, "GodotFileIo.WriteFile(string,string)", typeof(GodotFileIo), "WriteFile", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), new Type[] { typeof(string), typeof(string) }, preLocalLogical, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalLogicalWriteString", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                // R02: CRITICAL — patch ResourceLoader.LoadThreadedGet & AssetLoadingSession.AddToCache BEFORE FinalizeLoading
                // so Harmony/JIT never inlines the 67B AddToCache inside FinalizeLoading's wrapper/trampoline!
                bool getPatched = PatchOptionalExact(registry, adapterKey, "ResourceLoader.LoadThreadedGet(string)[FinObs]", typeof(ResourceLoader), "LoadThreadedGet", BindingFlags.Public | BindingFlags.Static, true, typeof(Resource), new Type[] { typeof(string) }, typeof(VanillaTelemetryAdapter).GetMethod("BeforeLoadThreadedGetObs", BindingFlags.NonPublic | BindingFlags.Static), null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLoadThreadedGetObs", BindingFlags.NonPublic | BindingFlags.Static), applied);
                _finObsHasGetProbe = getPatched;
                if (getPatched) installed++; else degraded = true;

                if (PatchOptionalExact(registry, adapterKey, "AssetLoadingSession.AddToCache(Resource,string)[ReadOnly]", typeof(AssetLoadingSession), "AddToCache", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), new Type[] { typeof(Resource), typeof(string) }, typeof(VanillaTelemetryAdapter).GetMethod("BeforeAddToCacheObs", BindingFlags.NonPublic | BindingFlags.Static), null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerAddToCacheObs", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;
                if (PatchOptionalExact(registry, adapterKey, "AssetLoadingSession.FinalizeLoading()[ReadOnly]", typeof(AssetLoadingSession), "FinalizeLoading", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), Type.EmptyTypes, typeof(VanillaTelemetryAdapter).GetMethod("BeforeFinalizeObs", BindingFlags.NonPublic | BindingFlags.Static), null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerFinalizeObs", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                MethodInfo prePreload = typeof(VanillaTelemetryAdapter).GetMethod("BeforePreload", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finPreload = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerPreload", BindingFlags.NonPublic | BindingFlags.Static);
                if (PatchOptionalExact(registry, adapterKey, "PreloadManager.LoadAssets(IEnumerable<string>,string)", typeof(PreloadManager), "LoadAssets", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly, true, null, new Type[] { typeof(IEnumerable<string>), typeof(string) }, prePreload, null, finPreload, applied)) installed++; else degraded = true;

                if (PatchOptionalExact(registry, adapterKey, "AssetCache.LoadAsset(string)", typeof(AssetCache), "LoadAsset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, null, new Type[] { typeof(string) }, preSimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerAssetLoad", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                if (PatchOptionalExact(registry, adapterKey, "AssetCache.UnloadMissedCacheAssets()", typeof(AssetCache), "UnloadMissedCacheAssets", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, null, Type.EmptyTypes, preSimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerUnload", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                if (PatchOptionalExact(registry, adapterKey, "Texture2D.GetImage()", typeof(Texture2D), "GetImage", BindingFlags.Public | BindingFlags.Instance, false, typeof(Image), Type.EmptyTypes, preSimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerGpuImg", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                if (PatchOptionalExact(registry, adapterKey, "Shader.set_Code(string)", typeof(Shader), "set_Code", BindingFlags.Public | BindingFlags.Instance, false, typeof(void), new Type[] { typeof(string) }, preSimple, null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerShSetCode", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                MethodInfo preRes = typeof(VanillaTelemetryAdapter).GetMethod("BeforeResLoad", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finRes = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerResLoad", BindingFlags.NonPublic | BindingFlags.Static);
                if (PatchOptionalExact(registry, adapterKey, "ResourceLoader.Load(string,string,CacheMode)", typeof(ResourceLoader), "Load", BindingFlags.Public | BindingFlags.Static, true, typeof(Resource), new Type[] { typeof(string), typeof(string), typeof(ResourceLoader.CacheMode) }, preRes, null, finRes, applied)) installed++; else degraded = true;

                MethodInfo finReplay = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerReplay", BindingFlags.NonPublic | BindingFlags.Static);
                string[] replayNames = new string[] { "RecordInitialState", "RecordGameAction", "RecordActionResume", "RecordPlayerChoice", "RecordChecksum", "WriteReplay" };
                int[] replayArgCounts = new int[] { 1, 1, 1, 3, 3, 2 };
                for (int i = 0; i < replayNames.Length; i++) {
                    string replayDesc = "CombatReplayWriter." + replayNames[i] + "(argc=" + replayArgCounts[i] + ")";
                    try {
                        MethodInfo rm = FindUniqueInstanceMethodByArgCount(typeof(CombatReplayWriter), replayNames[i], replayArgCounts[i]);
                        if (registry.TryPatch(adapterKey, replayDesc, rm, preSimple, null, finReplay, applied)) {
                            installed++;
                        } else {
                            degraded = true;
                        }
                    } catch (Exception exReplay) {
                        registry.Record(adapterKey, replayDesc, HookInstallStatus.Unsupported, "Lookup error: " + exReplay.GetType().Name + ": " + exReplay.Message);
                        degraded = true;
                    }
                }

                if (PatchOptionalExact(registry, adapterKey, "NCombatRoom._Ready()", typeof(NCombatRoom), "_Ready", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, false, typeof(void), Type.EmptyTypes, typeof(VanillaTelemetryAdapter).GetMethod("BeforeCombatSetup", BindingFlags.NonPublic | BindingFlags.Static), null, typeof(VanillaTelemetryAdapter).GetMethod("FinalizerCombatSetup", BindingFlags.NonPublic | BindingFlags.Static), applied)) installed++; else degraded = true;

                if (installed == 0) return AdapterInstallResult.Failed;
                return degraded ? AdapterInstallResult.Degraded : AdapterInstallResult.Completed;
            });
        }

        public static void TryInstallCombatSolverTelemetry(Assembly csAsm, PatchRegistry registry) {
            if (!CompatConfig.EnableCombatSolverTelemetry || csAsm == null || registry == null) return;
            if (registry.CheckRestartRequiredForModReload("CombatSolver", csAsm)) {
                try { GD.PushWarning("[Sts2PerfCompatFix] CombatSolver reloaded in-process; Batch A requires game restart."); } catch {}
                return;
            }

            string adapterKey = PatchRegistry.BuildModuleKey("CombatSolver.Telemetry", csAsm);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                Type gcPolicyType = csAsm.GetType("CombatSolver.SearchGcPolicy", false);
                if (gcPolicyType == null) {
                    registry.Record(adapterKey, "CombatSolver.SearchGcPolicy", HookInstallStatus.Unsupported, "Type missing");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo pre = typeof(VanillaTelemetryAdapter).GetMethod("BeforeAnyThreadSimple", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo fin = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerSolverGc", BindingFlags.NonPublic | BindingFlags.Static);
                string[] targets = new string[] { "CollectGeneration2", "CollectGeneration2Portable", "CollectGeneration2ForManualMemoryRelease" };
                int hooked = 0;
                for (int i = 0; i < targets.Length; i++) {
                    MethodInfo m = gcPolicyType.GetMethod(targets[i], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    if (registry.TryPatch(adapterKey, "SearchGcPolicy." + targets[i], m, pre, null, fin, applied)) {
                        hooked++;
                    }
                }
                if (hooked == 0) return AdapterInstallResult.Failed;
                return hooked == targets.Length ? AdapterInstallResult.Completed : AdapterInstallResult.Degraded;
            });

            if (ok) {
                registry.MarkModAssemblyBound("CombatSolver", csAsm);
                GD.Print("[Sts2PerfCompatFix] Installed CombatSolver SearchGcPolicy read-only telemetry (status=" + registry.GetAdapterState(adapterKey) + ").");
            }
        }

        private static bool PatchOptionalExact(
            PatchRegistry registry,
            string adapterKey,
            string targetDesc,
            Type declaringType,
            string methodName,
            BindingFlags flags,
            bool expectedIsStatic,
            Type expectedReturnType,
            Type[] expectedParamTypes,
            MethodInfo prefix,
            MethodInfo postfix,
            MethodInfo finalizer,
            List<AppliedHarmonyPatch> applied
        ) {
            try {
                string lookupErr;
                MethodInfo m = MethodLookup.ResolveNonGenericMethodExact(
                    declaringType,
                    methodName,
                    flags,
                    expectedIsStatic,
                    expectedReturnType,
                    expectedParamTypes,
                    out lookupErr
                );
                if (m == null) {
                    registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, lookupErr ?? "Method not found");
                    return false;
                }
                return registry.TryPatchExact(adapterKey, targetDesc, m, expectedIsStatic, expectedReturnType, expectedParamTypes, prefix, postfix, finalizer, applied);
            } catch (Exception ex) {
                registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, "Lookup error: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }

        private static int PatchExpectedTaskOverloads(PatchRegistry registry, string adapterKey, Type t, string methodName, bool isStatic, int expectedCount, MethodInfo pre, MethodInfo post, MethodInfo fin, List<AppliedHarmonyPatch> applied) {
            MethodInfo[] methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            List<MethodInfo> list = new List<MethodInfo>();
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (!m.IsAbstract && !m.IsGenericMethodDefinition && m.Name == methodName && m.IsStatic == isStatic && m.ReturnType == typeof(Task)) {
                    list.Add(m);
                }
            }
            // Patch inner overloads (larger arity, e.g. SaveRun(SerializableRun,bool)) before outer wrappers (SaveRun(AbstractRoom))
            list.Sort(delegate(MethodInfo a, MethodInfo b) {
                return b.GetParameters().Length.CompareTo(a.GetParameters().Length);
            });
            int matched = list.Count;
            int patched = 0;
            for (int i = 0; i < list.Count; i++) {
                MethodInfo m = list[i];
                if (registry.TryPatch(adapterKey, t.Name + "." + methodName + "(argc=" + m.GetParameters().Length + ")", m, pre, post, fin, applied)) {
                    patched++;
                }
            }
            if (matched != expectedCount) {
                registry.Record(adapterKey, t.Name + "." + methodName, HookInstallStatus.Unsupported, "Expected " + expectedCount + " overloads, found " + matched);
            }
            return patched;
        }

        private static MethodInfo FindUniqueInstanceMethodByArgCount(Type t, string name, int argc) {
            MethodInfo[] methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            MethodInfo found = null;
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (!m.IsAbstract && !m.IsGenericMethodDefinition && m.Name == name && m.GetParameters().Length == argc) {
                    if (found != null) return null; // Ambiguous
                    found = m;
                }
            }
            return found;
        }

        private static void AfterNGameReady() {
            if (_onAttachMonitor != null) _onAttachMonitor();
        }

        private static void BeforeSimple(out CallScope __state) {
            __state = DepthTracker.EnterSimpleMainThread(Diagnostics.MainThreadId);
        }

        private static void BeforeAnyThreadSimple(out CallScope __state) {
            __state = DepthTracker.EnterSimpleAnyThread();
        }

        private static void BeforeCardUi(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref Diagnostics.DepthCardUi, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerCardUi(ref CallScope __state, Exception __exception) {
            long dt, unused;
            if (__state.Entered) {
                SpirePokerAdapter.MarkCardTopologyDirty();
            }
            if (DepthTracker.ExitInFinalizer(ref __state, ref Diagnostics.DepthCardUi, false, out dt, out unused)) {
                Diagnostics.AccCardUiTicks += dt;
                Diagnostics.AccCardUiCount++;
            }
            return __exception;
        }

        private static void AfterCardExitTree() {
            SpirePokerAdapter.MarkCardTopologyDirty();
        }

        private static void BeforeAllocSimple(out AllocCallScope __state) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                __state = new AllocCallScope {
                    Entered = true,
                    StartTicks = Stopwatch.GetTimestamp(),
                    StartAllocBytes = GC.GetAllocatedBytesForCurrentThread()
                };
            } else {
                __state = default(AllocCallScope);
            }
        }

        private static Exception FinalizerToSave(ref AllocCallScope __state, Exception __exception) {
            if (!__state.Entered) return __exception;
            __state.Entered = false;
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && __state.StartTicks > 0L) {
                long now = Stopwatch.GetTimestamp();
                long dt = now >= __state.StartTicks ? (now - __state.StartTicks) : 0L;
                long nowAlloc = GC.GetAllocatedBytesForCurrentThread();
                long dAlloc = nowAlloc >= __state.StartAllocBytes ? (nowAlloc - __state.StartAllocBytes) : 0L;
                Diagnostics.SaveStats.RecordToSave(dt, dAlloc);
            }
            return __exception;
        }

        private static Exception FinalizerSaveProgress(ref AllocCallScope __state, Exception __exception) {
            if (!__state.Entered) return __exception;
            __state.Entered = false;
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && __state.StartTicks > 0L) {
                long now = Stopwatch.GetTimestamp();
                long dt = now >= __state.StartTicks ? (now - __state.StartTicks) : 0L;
                long nowAlloc = GC.GetAllocatedBytesForCurrentThread();
                long dAlloc = nowAlloc >= __state.StartAllocBytes ? (nowAlloc - __state.StartAllocBytes) : 0L;
                Diagnostics.AccSaveProgTicks += dt;
                Diagnostics.SaveStats.RecordProgSave(dt, dAlloc);
            }
            return __exception;
        }

        private static void BeforeSaveRun(out AllocCallScope __state) {
            CallScope depth = DepthTracker.EnterMainThread(ref Diagnostics.DepthSaveRun, Diagnostics.MainThreadId, false);
            if (depth.Entered) {
                __state = new AllocCallScope {
                    Entered = true,
                    IsTopLevel = depth.IsTopLevel,
                    TaskHandled = false,
                    StartTicks = depth.StartTicks,
                    StartAllocBytes = depth.IsTopLevel ? GC.GetAllocatedBytesForCurrentThread() : 0L,
                    DepthScope = depth
                };
            } else {
                __state = default(AllocCallScope);
            }
        }

        private static void AfterSaveRun(ref AllocCallScope __state, Task __result) {
            if (!__state.Entered || !__state.IsTopLevel || __state.StartTicks <= 0L || __state.TaskHandled || __result == null) {
                return;
            }
            __state.TaskHandled = true;
            long startTicks = __state.StartTicks;
            Diagnostics.SaveStats.RecordRunSaveTaskStarted();
            if (__result.IsCompleted) {
                RecordCompletedSaveTask(startTicks, __result);
                return;
            }
            __result.ContinueWith(
                delegate(Task t) {
                    RecordCompletedSaveTask(startTicks, t);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }

        private static void RecordCompletedSaveTask(long startTicks, Task t) {
            if (startTicks <= 0L || t == null) return;
            long now = Stopwatch.GetTimestamp();
            long wallTicks = now >= startTicks ? (now - startTicks) : 0L;
            if (t.IsCanceled) {
                Diagnostics.SaveStats.RecordRunSaveTaskCanceled(wallTicks);
            } else if (t.IsFaulted) {
                Diagnostics.SaveStats.RecordRunSaveTaskFaulted(wallTicks);
            } else {
                Diagnostics.SaveStats.RecordRunSaveTaskCompletedOk(wallTicks);
            }
        }

        private static Exception FinalizerSaveRun(ref AllocCallScope __state, Exception __exception) {
            if (!__state.Entered) return __exception;
            __state.Entered = false;
            long dt, unused;
            if (DepthTracker.ExitInFinalizer(ref __state.DepthScope, ref Diagnostics.DepthSaveRun, false, out dt, out unused)) {
                long nowAlloc = GC.GetAllocatedBytesForCurrentThread();
                long dAlloc = nowAlloc >= __state.StartAllocBytes ? (nowAlloc - __state.StartAllocBytes) : 0L;
                Diagnostics.AccSaveRunSyncTicks += dt;
                Diagnostics.SaveStats.RecordRunSaveSyncPrologue(dt, dAlloc);
                if (__exception != null && !__state.TaskHandled) {
                    __state.TaskHandled = true;
                    Diagnostics.SaveStats.RecordRunSaveTaskSyncFaulted(dt);
                }
            }
            return __exception;
        }

        private static Exception FinalizerCloudWriteString(ref CallScope __state, string __1, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                long bytes = __1 != null ? (long)Encoding.UTF8.GetByteCount(__1) : 0L;
                Diagnostics.SaveStats.RecordCloudWrite(dt, bytes);
            }
            return __exception;
        }

        private static Exception FinalizerCloudWriteBytes(ref CallScope __state, byte[] __1, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                long bytes = __1 != null ? (long)__1.Length : 0L;
                Diagnostics.SaveStats.RecordCloudWrite(dt, bytes);
            }
            return __exception;
        }

        private static Exception FinalizerSteamWrite(ref CallScope __state, byte[] __1, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                long bytes = __1 != null ? (long)__1.Length : 0L;
                Diagnostics.SaveStats.RecordSteamWrite(dt, bytes);
                if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                    Diagnostics.AccSteamIoTicks += dt;
                }
            }
            return __exception;
        }

        private static void BeforeLocalLogicalWrite(out LocalWriteScope __state) {
            bool isTop = _tlLocalLogicalDepth == 0;
            _tlLocalLogicalDepth++;
            __state = new LocalWriteScope {
                Entered = true,
                IsTopLevel = isTop,
                IsMainThread = Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId,
                StartTicks = isTop ? Stopwatch.GetTimestamp() : 0L
            };
        }

        private static Exception FinalizerLocalLogicalWriteString(ref LocalWriteScope __state, string __1, Exception __exception) {
            if (!__state.Entered) return __exception;
            __state.Entered = false;
            if (_tlLocalLogicalDepth > 0) _tlLocalLogicalDepth--;
            if (__state.IsTopLevel && __state.StartTicks > 0L) {
                long now = Stopwatch.GetTimestamp();
                long dt = now >= __state.StartTicks ? (now - __state.StartTicks) : 0L;
                long bytes = __1 != null ? (long)Encoding.UTF8.GetByteCount(__1) : 0L;
                Diagnostics.SaveStats.RecordLocalLogicalWrite(dt, bytes, __state.IsMainThread);
            }
            return __exception;
        }

        private static Exception FinalizerLocalLogicalWriteBytes(ref LocalWriteScope __state, byte[] __1, Exception __exception) {
            if (!__state.Entered) return __exception;
            __state.Entered = false;
            if (_tlLocalLogicalDepth > 0) _tlLocalLogicalDepth--;
            if (__state.IsTopLevel && __state.StartTicks > 0L) {
                long now = Stopwatch.GetTimestamp();
                long dt = now >= __state.StartTicks ? (now - __state.StartTicks) : 0L;
                long bytes = __1 != null ? (long)__1.Length : 0L;
                Diagnostics.SaveStats.RecordLocalLogicalWrite(dt, bytes, __state.IsMainThread);
            }
            return __exception;
        }

        private static Exception FinalizerLocalStoreBuffer(ref CallScope __state, byte[] __1, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                long bytes = __1 != null ? (long)__1.Length : 0L;
                Diagnostics.SaveStats.RecordLocalStoreBuffer(dt, bytes);
            }
            return __exception;
        }

        private static Exception FinalizerLocalBackup(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.SaveStats.RecordLocalBackup(dt);
            }
            return __exception;
        }

        private static Exception FinalizerLocalFsync(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.SaveStats.RecordLocalFsync(dt);
            }
            return __exception;
        }

        private static Exception FinalizerLocalRename(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.SaveStats.RecordLocalRename(dt);
            }
            return __exception;
        }

        private static void BeforeFinalizeObs(out FinalizeObsScope __state) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && !_inFinalizeObs) {
                _inFinalizeObs = true;
                _finObsGetTicks = 0L;
                _finObsAddTicks = 0L;
                _finObsItems = 0;
                _finObsLastItemGetTicks = 0L;
                _finObsLastItemHasGet = false;
                __state = new FinalizeObsScope {
                    Active = true,
                    StartTicks = Stopwatch.GetTimestamp()
                };
            } else {
                __state = default(FinalizeObsScope);
            }
        }

        private static Exception FinalizerFinalizeObs(ref FinalizeObsScope __state, Exception __exception) {
            if (!__state.Active) return __exception;
            __state.Active = false;
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                if (_finObsLastItemHasGet) {
                    Diagnostics.RecordFinalizeItem(_finObsLastItemGetTicks, true, 0L, false);
                    _finObsLastItemGetTicks = 0L;
                    _finObsLastItemHasGet = false;
                }
                long now = Stopwatch.GetTimestamp();
                long totalTicks = now >= __state.StartTicks ? (now - __state.StartTicks) : 0L;
                long getTicks = _finObsGetTicks;
                long addTicks = _finObsAddTicks;
                int items = _finObsItems;
                bool hasGetProbe = _finObsHasGetProbe;
                _inFinalizeObs = false;
                _finObsGetTicks = 0L;
                _finObsAddTicks = 0L;
                _finObsItems = 0;
                Diagnostics.RecordFinalizeCall(items, totalTicks, getTicks, hasGetProbe, addTicks, __exception != null);
                Diagnostics.AccFinalizeTicks += totalTicks;
                Diagnostics.AccFinalizeCount += items;
            }
            return __exception;
        }

        private static void BeforeLoadThreadedGetObs(out CallScope __state) {
            if (_inFinalizeObs && Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                __state = DepthTracker.EnterSimpleMainThread(Diagnostics.MainThreadId);
            } else {
                __state = default(CallScope);
            }
        }

        private static Exception FinalizerLoadThreadedGetObs(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt) && _inFinalizeObs) {
                _finObsGetTicks += dt;
                _finObsLastItemGetTicks = dt;
                _finObsLastItemHasGet = true;
            }
            return __exception;
        }

        private static void BeforeAddToCacheObs(out AddToCacheObsScope __state) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                __state = new AddToCacheObsScope {
                    Entered = true,
                    InsideFinalize = _inFinalizeObs,
                    StartTicks = Stopwatch.GetTimestamp()
                };
            } else {
                __state = default(AddToCacheObsScope);
            }
        }

        private static Exception FinalizerAddToCacheObs(ref AddToCacheObsScope __state, string __1, Exception __exception) {
            if (!__state.Entered) return __exception;
            __state.Entered = false;
            if (Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) {
                return __exception;
            }
            long now = Stopwatch.GetTimestamp();
            long dt = now >= __state.StartTicks ? (now - __state.StartTicks) : 0L;

            if (__state.InsideFinalize && _inFinalizeObs) {
                _finObsAddTicks += dt;
                _finObsItems++;
                long getDt = _finObsLastItemHasGet ? _finObsLastItemGetTicks : 0L;
                bool hasGet = _finObsLastItemHasGet;
                _finObsLastItemGetTicks = 0L;
                _finObsLastItemHasGet = false;
                Diagnostics.RecordFinalizeItem(getDt, hasGet, dt, true);
                if (((hasGet ? getDt : 0L) + dt) * Diagnostics.TicksToMs >= 3.0 && !string.IsNullOrEmpty(__1)) {
                    Diagnostics.LastSlowFinalize = __1;
                }
            } else {
                Diagnostics.FinalizeStats.RecordOtherSessionAddSample(dt);
            }
            return __exception;
        }

        private static void BeforePreload(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref Diagnostics.DepthPreload, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerPreload(ref CallScope __state, Exception __exception) {
            long dt, unused;
            if (DepthTracker.ExitInFinalizer(ref __state, ref Diagnostics.DepthPreload, false, out dt, out unused)) {
                Diagnostics.AccPreloadSyncTicks += dt;
            }
            return __exception;
        }

        private static Exception FinalizerAssetLoad(ref CallScope __state, string __0, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.AccAssetLoadTicks += dt;
                Diagnostics.AccAssetLoadCount++;
                if (dt * Diagnostics.TicksToMs >= 3.0 && !string.IsNullOrEmpty(__0)) {
                    Diagnostics.LastSlowAsset = __0;
                }
            }
            return __exception;
        }

        private static Exception FinalizerUnload(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.AccUnloadTicks += dt;
            }
            return __exception;
        }

        private static Exception FinalizerGpuImg(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.AccGpuImgTicks += dt;
                Diagnostics.AccGpuImgCount++;
            }
            return __exception;
        }

        private static Exception FinalizerShSetCode(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.AccShSetCodeTicks += dt;
                Diagnostics.AccShSetCodeCount++;
            }
            return __exception;
        }

        private struct ResLoadObsScope {
            public CallScope Depth;
            public bool PreCallCached;
        }

        private static void BeforeResLoad(out ResLoadObsScope __state, string __0) {
            CallScope depth = DepthTracker.EnterMainThread(ref Diagnostics.DepthResLoad, Diagnostics.MainThreadId, false);
            bool preCached = false;
            if (depth.IsTopLevel && (CompatConfig.EnableCombatPerfTelemetry || SharedVisualPreloadManager.IsActive) && !string.IsNullOrEmpty(__0)) {
                try { preCached = ResourceLoader.HasCached(__0); } catch {}
            }
            __state = new ResLoadObsScope { Depth = depth, PreCallCached = preCached };
        }

        private static Exception FinalizerResLoad(ref ResLoadObsScope __state, string __0, ResourceLoader.CacheMode __2, Resource __result, Exception __exception) {
            bool wasEntered = __state.Depth.Entered;
            long dt, unused;
            bool isTop = DepthTracker.ExitInFinalizer(ref __state.Depth, ref Diagnostics.DepthResLoad, false, out dt, out unused);
            if (wasEntered && Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                Diagnostics.AccResLoadCount++;
            }
            if (isTop) {
                Diagnostics.AccResLoadTicks += dt;
                if (dt * Diagnostics.TicksToMs >= 3.0 && !string.IsNullOrEmpty(__0)) {
                    Diagnostics.LastSlowRes = __0;
                }
                bool loadSucceeded = false;
                if (__exception == null && __result != null) {
                    try { loadSucceeded = GodotObject.IsInstanceValid(__result); } catch {}
                }
                bool validReuseCacheMode = __2 == ResourceLoader.CacheMode.Reuse;
                if (SharedVisualPreloadManager.IsActive && !string.IsNullOrEmpty(__0)) {
                    SharedVisualPreloadManager.RecordConsume(__0, __state.PreCallCached, loadSucceeded, validReuseCacheMode);
                }
                if (CompatConfig.EnableCombatPerfTelemetry && !string.IsNullOrEmpty(__0)) {
                    bool held = SharedVisualPreloadManager.IsRetainedForCurrentGeneration(__0);
                    CombatPerfTelemetry.RecordRawResLoad(__0, dt, __state.PreCallCached, held, loadSucceeded, validReuseCacheMode);
                }
            }
            return __exception;
        }

        private static Exception FinalizerReplay(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.AccReplayTicks += dt;
            }
            return __exception;
        }

        private static void BeforeCombatSetup(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref Diagnostics.DepthCombatSetup, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerCombatSetup(ref CallScope __state, Exception __exception) {
            long dt, unused;
            if (DepthTracker.ExitInFinalizer(ref __state, ref Diagnostics.DepthCombatSetup, false, out dt, out unused)) {
                Diagnostics.AccCombatSetupTicks += dt;
            }
            return __exception;
        }

        private static Exception FinalizerSolverGc(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, false, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.RecordSolverGcEvent(dt, Thread.CurrentThread.ManagedThreadId);
            }
            return __exception;
        }
    }
}
