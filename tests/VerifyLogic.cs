using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace Sts2PerfCompatFix.Tests {
    public static class DummyTarget {
        public static int GetValue() { return 42; }
        public static int GetValueWithArg(int x) { return x + 1; }
    }

    public static class FakeResourceLoader {
        public static object Load(string path, string typeHint, int cacheMode) { return path; }
        public static T Load<T>(string path, string typeHint, int cacheMode) where T : class { return null; }
    }

    public static class RealHarmonyTarget {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void OuterWithInnerAndSecondCall() {
            InnerMethod();
            InnerMethod();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void InnerMethod() {
        }
    }

    public static class RealHarmonyPatches {
        public static Exception DownstreamThrowsFinalizer(Exception __exception) {
            throw new InvalidOperationException("downstream finalizer throws in real Harmony");
        }
    }

    internal sealed class InjectableLogSink : ILogLineSink {
        public int LinesWritten;
        public int Flushes;
        public int FailWriteAfterCount = -1;
        public bool FailOnFlush;
        public ManualResetEventSlim BlockOnWriteGate;
        public ManualResetEventSlim OnBlockedSignal;

        public void WriteLine(string line) {
            if (BlockOnWriteGate != null) {
                if (OnBlockedSignal != null) OnBlockedSignal.Set();
                BlockOnWriteGate.Wait();
            }
            if (FailWriteAfterCount >= 0 && LinesWritten >= FailWriteAfterCount) {
                throw new IOException("injected write error at line " + LinesWritten);
            }
            LinesWritten++;
        }

        public void Flush() {
            if (FailOnFlush) {
                throw new IOException("injected flush error");
            }
            Flushes++;
        }

        public void Dispose() {
        }
    }

    public static class DummyPatches {
        public static bool PassPrefix() { return true; }
    }

    // Faithful Harmony 2.x wrapper dispatcher verifying ref/out vs by-value __state semantics and finalizer re-invocation
    internal static class HarmonyDispatchSim {
        public static void InvokeWithFinalizerReinvoke(
            MethodInfo prefix,
            MethodInfo finalizer,
            Action original,
            bool externalPrefixSkipped,
            bool secondFinalizerThrows
        ) {
            Type stateType = finalizer.GetParameters()[0].ParameterType;
            bool stateIsByRef = stateType.IsByRef;
            Type rawStateType = stateIsByRef ? stateType.GetElementType() : stateType;
            object stateSlot = Activator.CreateInstance(rawStateType);

            bool runOriginal = true;
            if (externalPrefixSkipped) {
                runOriginal = false;
            } else if (prefix != null) {
                object[] preArgs = new object[] { stateSlot };
                object ret = prefix.Invoke(null, preArgs);
                // Harmony writes out/ref __state back into wrapper's local slot
                stateSlot = preArgs[0];
                if (ret is bool && !((bool)ret)) {
                    runOriginal = false;
                }
            }

            Exception caught = null;
            if (runOriginal && original != null) {
                try {
                    original();
                } catch (Exception ex) {
                    caught = ex;
                }
            }

            // Round 1 finalizer invocation
            object[] finArgs1 = new object[] { stateSlot, caught };
            caught = finArgs1[1] as Exception;
            finalizer.Invoke(null, finArgs1);
            // Harmony ONLY updates wrapper's local slot if parameter was ref CallScope __state!
            if (stateIsByRef) {
                stateSlot = finArgs1[0];
            }

            // If downstream finalizer throws, Harmony 2 re-invokes finalizers with wrapper's stateSlot
            if (secondFinalizerThrows) {
                Exception secondEx = new InvalidOperationException("downstream finalizer boom");
                object[] finArgs2 = new object[] { stateSlot, secondEx };
                finalizer.Invoke(null, finArgs2);
                if (stateIsByRef) {
                    stateSlot = finArgs2[0];
                }
            }
        }
    }

    internal sealed class FakeQuickRestartEnv {
        public sealed class FakeRunSaveManager {
            public bool BackendHasSave = true;
            public int RealCalls;
            public bool LastObserved;

            public bool ReadHasRunSaveWrapped(FakeQuickRestartPatchHooks hooks) {
                return hooks.DispatchHasRunSave(this, delegate {
                    RealCalls++;
                    LastObserved = BackendHasSave;
                    return BackendHasSave;
                }, false);
            }
        }

        public FakeRunSaveManager ActiveRsm = new FakeRunSaveManager();
        public int ActiveProfileId = 1;
        public bool IsHolding = true;
        public bool Triggered = false;
        public bool PreExecutionHasSaveResult;
        public bool SimulatedRunAsyncCalled;
    }

    internal sealed class FakeQuickRestartPatchHooks {
        public readonly HasRunSaveCache Cache = new HasRunSaveCache(10000000L);
        public QuickRestartScopeState Scope;
        public int MainThreadId = Thread.CurrentThread.ManagedThreadId;
        public bool HooksReady = true;
        private readonly FakeQuickRestartEnv _env;

        public FakeQuickRestartPatchHooks(FakeQuickRestartEnv env) {
            _env = env;
        }

        public void RunHoldProcess(bool fireOnThisFrame) {
            CallScope holdState = default(CallScope);
            bool runOriginal = true;
            if (!_env.IsHolding || _env.Triggered) {
                Cache.Invalidate();
                runOriginal = false;
            } else {
                holdState = DepthTracker.EnterMainThread(ref Scope.UiHoldDepth, MainThreadId, false);
            }

            Exception err = null;
            try {
                if (runOriginal) {
                    if (!RunCanRestart()) return;
                    if (!RunCanRestart()) return;

                    if (fireOnThisFrame) {
                        _env.Triggered = true;
                        // HideAndReset Postfix
                        Cache.Invalidate();
                        // RestartRoomAsync sync prologue runs BEFORE HoldProcess returns!
                        Task t = RunRestartRoomAsync();
                        t.GetAwaiter().GetResult();
                    }
                }
            } catch (Exception ex) {
                err = ex;
                throw;
            } finally {
                long dt, da;
                DepthTracker.ExitInFinalizer(ref holdState, ref Scope.UiHoldDepth, false, out dt, out da);
                if (err != null) Cache.Invalidate();
            }
        }

        public bool RunCanRestart() {
            CallScope canState = default(CallScope);
            if (HooksReady && Scope.UiHoldDepth > 0 && Scope.RestartBypassDepth == 0 && !_env.Triggered) {
                canState = DepthTracker.EnterMainThread(ref Scope.CanRestartUiDepth, MainThreadId, false);
            }
            try {
                return _env.ActiveRsm.ReadHasRunSaveWrapped(this);
            } finally {
                long dt, da;
                DepthTracker.ExitInFinalizer(ref canState, ref Scope.CanRestartUiDepth, false, out dt, out da);
            }
        }

        public async Task RunRestartRoomAsync() {
            // Prefix: always invalidates + enters bypass BEFORE synchronous prologue!
            Cache.Invalidate();
            CallScope bypassState = DepthTracker.EnterMainThread(ref Scope.RestartBypassDepth, MainThreadId, false);
            try {
                _env.SimulatedRunAsyncCalled = true;
                // Synchronous pre-await check matching QuickRestart RestartRoomAsync IL_0068!
                _env.PreExecutionHasSaveResult = _env.ActiveRsm.ReadHasRunSaveWrapped(this);
            } finally {
                long dt, da;
                DepthTracker.ExitInFinalizer(ref bypassState, ref Scope.RestartBypassDepth, false, out dt, out da);
            }
            await Task.Yield();
        }

        public bool DispatchHasRunSave(object owner, Func<bool> original, bool externalSkip) {
            bool allow = Scope.AllowUiCache(MainThreadId, _env.Triggered, HooksReady);
            bool val;
            long gen = 0L;
            HasRunSaveAttempt attempt = default(HasRunSaveAttempt);
            if (allow) {
                if (Cache.TryGet(1000L, true, owner, _env.ActiveProfileId, out val, out gen)) {
                    return val;
                }
                attempt = new HasRunSaveAttempt {
                    IsMiss = true,
                    StartedGen = gen,
                    Owner = owner,
                    ProfileId = _env.ActiveProfileId
                };
            }
            bool result = false;
            bool ranOrig = false;
            Exception err = null;
            try {
                if (!externalSkip) {
                    ranOrig = true;
                    result = original();
                }
                if (attempt.IsMiss) {
                    Cache.CommitRefresh(result, ranOrig, false, attempt.Owner, attempt.ProfileId, attempt.StartedGen, 1000L);
                }
            } catch (Exception ex) {
                err = ex;
                throw;
            } finally {
                if (err != null && attempt.IsMiss) {
                    Cache.Invalidate();
                }
                attempt.IsMiss = false;
            }
            return result;
        }
    }

    internal static class ReentrantFinalizerSample {
        public static int Depth;
        public static int TopLevelExits;
        public static int SimpleExits;

        public static void BeforeScoped(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref Depth, Thread.CurrentThread.ManagedThreadId, true);
        }

        public static Exception FinalizerScopedByRef(ref CallScope __state, Exception __exception) {
            long dt, da;
            if (DepthTracker.ExitInFinalizer(ref __state, ref Depth, true, out dt, out da)) {
                TopLevelExits++;
            }
            return __exception;
        }

        public static Exception FinalizerScopedByValBug(CallScope __state, Exception __exception) {
            long dt, da;
            if (DepthTracker.ExitInFinalizer(ref __state, ref Depth, true, out dt, out da)) {
                TopLevelExits++;
            }
            return __exception;
        }

        public static void BeforeSimple(out CallScope __state) {
            __state = DepthTracker.EnterSimpleMainThread(Thread.CurrentThread.ManagedThreadId);
        }

        public static Exception FinalizerSimpleByRef(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Thread.CurrentThread.ManagedThreadId, out dt)) {
                SimpleExits++;
            }
            return __exception;
        }
    }

    internal sealed class MockPatchBackend : IPatchBackend {
        public readonly List<string> Active = new List<string>();
        public int RemoveCalls;
        public bool ThrowOnRemove;

        public void Apply(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo finalizer) {
            if (prefix != null) Active.Add(target.Name + "::" + prefix.Name);
            if (postfix != null) Active.Add(target.Name + "::" + postfix.Name);
            if (finalizer != null) Active.Add(target.Name + "::" + finalizer.Name);
        }

        public void Remove(MethodBase target, MethodInfo patchMethod) {
            RemoveCalls++;
            if (ThrowOnRemove) {
                throw new InvalidOperationException("mock remove error");
            }
            Active.Remove(target.Name + "::" + patchMethod.Name);
        }
    }

    internal static class WorkshopTestLocator {
        private static readonly object Sync = new object();
        private static int _loadedCount;
        private static int _skippedCount;

        public static bool IsStrictRequired {
            get { return string.Equals(Environment.GetEnvironmentVariable("STS2_REQUIRE_WORKSHOP_TESTS"), "1", StringComparison.Ordinal); }
        }

        public static bool IsFallbackDisabled {
            get { return string.Equals(Environment.GetEnvironmentVariable("STS2_DISABLE_DEFAULT_WORKSHOP_FALLBACK"), "1", StringComparison.Ordinal); }
        }

        private static string ResolveWorkshopRoot(string baseLibDir, out bool envSet) {
            string envRoot = Environment.GetEnvironmentVariable("STS2_WORKSHOP_DIR");
            if (!string.IsNullOrWhiteSpace(envRoot)) {
                envSet = true;
                return envRoot.Trim();
            }
            envSet = false;
            if (IsFallbackDisabled) {
                return null;
            }
            if (!string.IsNullOrEmpty(baseLibDir)) {
                string parent = Path.GetDirectoryName(baseLibDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(parent)) {
                    string wsCandidate = Path.GetDirectoryName(parent);
                    if (!string.IsNullOrEmpty(wsCandidate) && Directory.Exists(wsCandidate)) {
                        return wsCandidate;
                    }
                }
            }
            string stdDefault = @"C:\Program Files (x86)\Steam\steamapps\workshop\content\2868840";
            if (Directory.Exists(stdDefault)) {
                return stdDefault;
            }
            return null;
        }

        // The test root is either a Steam library or a replay lab snapshot (ws_<id>).
        // Resolve only within that root. The optional version selector is for offline
        // metadata tests of mods that ship several game-specific assemblies.
        private static string Locate(string root, string relative) {
            if (string.IsNullOrWhiteSpace(root)) return null;
            int sep = relative.IndexOf('\\');
            if (sep <= 0) throw new ArgumentException("Missing Workshop item id", "relative");
            string id = relative.Substring(0, sep);
            string dir = Path.Combine(root, id);
            if (!Directory.Exists(dir)) dir = Path.Combine(root, "ws_" + id);
            if (!Directory.Exists(dir)) return null;

            string tail = relative.Substring(sep + 1);
            const string variant = @"\{game}\";
            int marker = tail.IndexOf(variant, StringComparison.Ordinal);
            if (marker < 0) return Path.GetFullPath(Path.Combine(dir, tail));

            string versions = Path.Combine(dir, tail.Substring(0, marker));
            if (!Directory.Exists(versions) || string.IsNullOrWhiteSpace(Program.ManagedDir)) return null;
            string release = Path.Combine(Program.ManagedDir, "..", "release_info.json");
            if (!File.Exists(release)) return null;
            Version game;
            using (var info = System.Text.Json.JsonDocument.Parse(File.ReadAllText(release))) {
                string tag = info.RootElement.GetProperty("version").GetString();
                if (string.IsNullOrEmpty(tag) || !Version.TryParse(tag.TrimStart('v').Split('-')[0], out game)) return null;
            }
            Version best = null;
            string selected = null;
            foreach (string path in Directory.EnumerateDirectories(versions)) {
                Version v;
                if (!Version.TryParse(Path.GetFileName(path), out v) || v > game || (best != null && v <= best)) continue;
                best = v;
                selected = Path.Combine(path, tail.Substring(marker + variant.Length));
            }
            return selected == null ? null : Path.GetFullPath(selected);
        }

        public static string ResolveWorkshopModDll(string checkName, string relItemPath, string baseLibDir) {
            bool envSet;
            string root = ResolveWorkshopRoot(baseLibDir, out envSet);
            string fullPath = Locate(root, relItemPath);
            if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) {
                string asmVer = "unknown";
                try {
                    Version v = AssemblyName.GetAssemblyName(fullPath).Version;
                    if (v != null) asmVer = v.ToString();
                } catch {}
                string fileVer = "unknown";
                try {
                    string fv = System.Diagnostics.FileVersionInfo.GetVersionInfo(fullPath).FileVersion;
                    if (!string.IsNullOrEmpty(fv)) fileVer = fv;
                } catch {}
                string sha16 = "unknown";
                try {
                    using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create()) {
                        using (FileStream fs = File.OpenRead(fullPath)) {
                            byte[] hash = sha.ComputeHash(fs);
                            System.Text.StringBuilder sb = new System.Text.StringBuilder(16);
                            for (int i = 0; i < 8 && i < hash.Length; i++) {
                                sb.Append(hash[i].ToString("X2", System.Globalization.CultureInfo.InvariantCulture));
                            }
                            sha16 = sb.ToString();
                        }
                    }
                } catch {}
                lock (Sync) { _loadedCount++; }
                Console.WriteLine("[WORKSHOP-LOAD] " + checkName + ": " + Path.GetRelativePath(root, fullPath) + " (asmVer=" + asmVer + ", fileVer=" + fileVer + ", sha256=" + sha16 + ")");
                return fullPath;
            }

            lock (Sync) { _skippedCount++; }
            string msg = "[WORKSHOP-SKIP] " + checkName + ": " + relItemPath + " not found (envWs=" + (envSet ? "set" : "unset") + ", fallback=" + (IsFallbackDisabled ? "off" : "on") + ")";
            Console.WriteLine(msg);
            if (IsStrictRequired) {
                throw new InvalidOperationException("Strict Workshop coverage failed: " + msg);
            }
            return null;
        }

        public static void ReportUnverifiedBuild(string checkName, string detail) {
            string msg = "[WORKSHOP-UNVERIFIED] " + checkName + ": " + (detail ?? "Unverified build");
            Console.WriteLine(msg);
            if (IsStrictRequired) {
                throw new InvalidOperationException("Strict Workshop verification failed: " + msg);
            }
        }

        public static void PrintCoverageSummary() {
            int loaded;
            int skipped;
            lock (Sync) {
                loaded = _loadedCount;
                skipped = _skippedCount;
            }
            Console.WriteLine("WORKSHOP_COVERAGE: loaded=" + loaded + " skipped=" + skipped + " strict=" + IsStrictRequired + " fallbackDisabled=" + IsFallbackDisabled);
        }
    }

    internal sealed class TestLoadContext : AssemblyLoadContext {
        public TestLoadContext(string name) : base(name, true) { }
        protected override Assembly Load(AssemblyName assemblyName) { return null; }
    }

    public static partial class Program {
        private static int _passed;
        private static int _failed;
        private static int _skipped;
        private sealed class MissingWorkshopSample : Exception {
            public MissingWorkshopSample(string path) : base(path) { }
        }
        private static string RequireWorkshopSample(string name, string path) {
            string file = ResolveWorkshopModDll(name, path);
            if (file == null) throw new MissingWorkshopSample(path);
            return file;
        }
        private static string _managedDir;
        private static string _baseLibDir;

        internal static string ManagedDir {
            get { return _managedDir; }
        }

        internal static string ResolveWorkshopModDll(string checkName, string relItemPath) {
            return WorkshopTestLocator.ResolveWorkshopModDll(checkName, relItemPath, _baseLibDir);
        }

        public static int Main(string[] args) {
            if (args != null && args.Length == 2 && args[0] == "--crash-stop-fixture") {
                Console.In.ReadToEnd();
                Console.WriteLine("eof");
                return SpinWait.SpinUntil(delegate { return File.Exists(args[1]); }, 20000) ? 0 : 1;
            }
            if (args != null && args.Length > 0 && !string.IsNullOrEmpty(args[0]) && Directory.Exists(args[0])) {
                _managedDir = args[0];
            }
            if (args != null && args.Length > 1 && !string.IsNullOrEmpty(args[1]) && Directory.Exists(args[1])) {
                _baseLibDir = args[1];
            }
            if (!string.IsNullOrEmpty(_managedDir) || !string.IsNullOrEmpty(_baseLibDir)) {
                AssemblyLoadContext.Default.Resolving += delegate(AssemblyLoadContext ctx, AssemblyName asmName) {
                    if (!string.IsNullOrEmpty(_managedDir)) {
                        string cand = Path.Combine(_managedDir, asmName.Name + ".dll");
                        if (File.Exists(cand)) return ctx.LoadFromAssemblyPath(cand);
                    }
                    if (!string.IsNullOrEmpty(_baseLibDir)) {
                        string cand = Path.Combine(_baseLibDir, asmName.Name + ".dll");
                        if (File.Exists(cand)) return ctx.LoadFromAssemblyPath(cand);
                    }
                    return null;
                };
            }

            if (args != null && args.Length >= 4 && string.Equals(args[2], "--verify-package", StringComparison.Ordinal)) {
                string pkgDir = args[3];
                string expectedSha = args.Length >= 5 ? args[4] : null;
                string expectedHelperSha = args.Length >= 6 ? args[5] : null;
                string expectedPocDllSha = args.Length >= 7 ? args[6] : null;
                string expectedPocGdextSha = args.Length >= 8 ? args[7] : null;
                VerifyWorkshopPackageDirectory(pkgDir, expectedSha, expectedHelperSha, expectedPocDllSha, expectedPocGdextSha);
                Console.WriteLine("[PASS] WorkshopPackageGate: " + pkgDir);
                return 0;
            }
            if (args != null && args.Length >= 3 && string.Equals(args[2], "--verify-g5-ext", StringComparison.Ordinal)) {
                RunG5RetainedCreatureExtEquivalenceTest();
                return 0;
            }

            Console.WriteLine("=== Sts2PerfCompatFix " + CompatConfig.ModVersion + " Verification (.NET 9 Test Suite) ===");
            RunInteropTests();
            RunNextTests();
            RunLifetimeTests();
            RunOwnerTests();
            RunDiscoveryTests();
            RunImpactChecks();
            RunGlyphChecks();
            RunCombatPatchChecks();
            RunTest("CombatTextures_Bounds", TestTextureBounds);
            RunTest("RunAssets_PackBoundaries", TestRunAssetPaths);
            RunTest("RenderExit_StaticModOnly", TestModDrawExit);
            RunTest("CommonPlan_ClosedTypes_NoInvocation", TestCommonPlan);
            RunTest("Adaptive_PortableMethodMetadata", TestAdaptiveMetadata);
            RunTest("Adaptive_InterleaveOrderedAndComplete", TestJobOrder);
            RunTest("Adaptive_PauseResumeAndDrain", TestCompileBudget);
            RunTest("Adaptive_BoundedCacheRecovery", TestAdaptiveStorage);
            RunTest("LegacyTrackInput_DiscardedReturnOnly", TestLegacyTrackInput);
            RunTest("R01_QuickRestart_RealExecutionBoundaryAndRestartAsync", TestR01QuickRestartExecutionBoundary);
            RunTest("R01_QuickRestartCache_OwnerProfileAndEdgeCases", TestQuickRestartCacheStateMachine);
            RunTest("R02_SignatureChecksAndDegradedVsRollback", TestR02SignaturesAndDegraded);
            RunTest("R04_FinalizerRefStateOnceOnlyAndByValRegression_Sim", TestR04FinalizerRefStateOnceOnly);
            RunTest("R04_Real0Harmony_RefStateVsByVal_ILWeave", TestRealHarmonyRefStateVsByVal);
            RunTest("R05_SameMvidDistinctLoadContexts_NoFalseDedup", TestR05SameMvidDistinctContexts);
            RunTest("R06_RollbackLiveStatusRemovalLockAndRetry", TestR06RollbackLiveStatusAndRetry);
            RunTest("R07_BoundedAsyncLogWriter_AtomicConcurrentFaultAndDrain", TestR07BoundedLogger);
            RunTest("A1_01_GenericVsNonGenericLookup_GodotMetaAndOptionalIsolation", TestA101MethodLookupAndIsolation);
            RunTest("A1_02_HeuristicPreloadIntervals_MultiFrameAccounting", TestA102FrameMetricsHeuristic);
            RunTest("A1_03_LogWriter_InFlightPartialFail_FlushFail_AndTimeout", TestA103InFlightAndTimeoutAccounting);
            RunTest("C02_SpirePokerScanState_EmptyFilterAndRecovery", TestSpirePokerScanState);
            RunTest("B1_01_ClrGcMonitor_RealDotNet9PauseAndReasonCapture", TestB101ClrGcMonitor);
            RunTest("B1_04_CompatConfig_DefaultsExternalSyncAndLocalOverrides", TestB104CompatConfigOverrides);
            RunTest("B1_05_TranspilerPatchCoordinator_RecordAndDegrade", TestB105TranspilerCoordinator);
            RunTest("B2_R01_ClockDecoupled_FrameDedup", TestB2R01ClockDecoupled);
            RunTest("B2_R03_R04_SpirePokerWarmupEngine_OwnershipAndCacheIntegrity", TestB2R03R04WarmupEngine);
            RunTest("B2_R05_ClrGcMonitor_ReasonTable_And_CompactingGc", TestB2R05ClrGcReasons);
            RunTest("B22_N01_WarmupEngine_GetThrow_OwnershipLifecycle", TestB22N01WarmupOwnershipAndUnconfirmed);
            RunTest("B22_N03_WarmupActivityTracker_AsyncAndFailClosed", TestB22N03WarmupActivityTracker);
            RunTest("B22_CompatFingerprint_And_SplitStats", TestB22FingerprintAndSplitStats);
            RunTest("B23_R04_Real0Harmony_ProdFinalizers_OneShotIdempotent", TestB23_R04_RealHarmonyProdFinalizersOneShot);
            RunTest("B23_R01_ProdSaveRunHooks_NestedZeroTs_And_TaskOutcomes", TestB23_R01_ProdSaveRunNestedAndOutcomes);
            RunTest("B23_R03_ProdLocalWriteHooks_Dedup_Leaf_Threads_And_Sts2Sigs", TestB23_R03_ProdLocalWriteDedupLeafAndThreads);
            RunTest("B23_R02_ProdFinalizeHooks_PerItemVsCall_Unsplit_And_PatchOrder", TestB23_R02_ProdFinalizeObsPerItemVsCallAndPatchOrder);
            RunTest("Slim_BaseLib_PerfModConfig_MetadataAndDefaults", TestSlimBaseLibPerfModConfigMetadataAndDefaults);
            RunTest("Display_ExclusivePreferenceAndTarget", TestFullscreenPreference);
            RunTest("Beta_Legacy_BaseLib_Config_Migration", TestBetaLegacyConfigMigration);
            RunTest("Beta_Package_Hygiene_Gate_Negative_Cases", TestWorkshopPackageHygieneGate);
            RunTest("Package_SignatureIndexesAndTextHeaps", TestManagedTextBoundaries);
            RunTest("SpirePoker_Transpiler_InliningAndFailClosed", TestSpirePokerTranspilerInliningAndFailClosed);
            RunTest("P1_P2_CompatConfig_DefaultOffAndMasterGateAndEnv", TestP1P2CompatConfigDefaultsAndEnv);
            RunTest("P1_CombatPerfTelemetry_WindowAndPipelineAndCandidates", TestP1CombatPerfTelemetry);
            RunTest("P2_SharedVisualPreloadCoordinator_QueueBudgetOwnershipAndGeneration", TestP2SharedVisualPreloadCoordinator);
            RunTest("P2_R1_SettlementDrainFailuresSamePathAndShutdown", TestR1SettlementDrainAndFailures);
            RunTest("P2_R2_UnifiedPumpBudgetBackpressureHistoryAndBytes", TestR2UnifiedBudgetBackpressureAndByteCap);
            RunTest("P1_P2_R3_R4_RealHarmonyAsyncLifecycleAndTransactionalRollback", TestR3R4RealHarmonyAsyncAndRollback);
            RunTest("P1_P2_CombatResetAndCardArtClassification", TestCombatResetAndCardArtClassification);
            RunTest("P2_F1_UnconfirmedSettlementQuarantineAndHaltedSubmit", TestF1UnconfirmedSettlementQuarantineAndHaltedSubmit);
            RunTest("P2_F2_OversizedResourceAndUnifiedByteBudget", TestF2OversizedResourceAndUnifiedByteBudget);
            RunTest("CrashAudit_SpirePoker_ReadOnlySkipCache_LazyReuseAndFailClosed", TestCrashAuditSpirePokerReadOnlySkipCache);
            RunTest("G1_Engine_SnapshotGenerationCoalesceCollectibleDuplicateAndErrors", TestG1EngineSnapshotAndSafetyBoundaries);
            RunTest("G1_RealHarmony_TranspilerCoexistenceMismatchDynamicAndDualCallers", TestG1RealHarmonyTranspilerCoexistenceAndMismatch);
            RunTest("G1_ALC_BoundedCollectibleReclaimWeakLossRefreshAndCrossMixDuplicates", TestG1AlcReclaimAndWeakLoss);
            RunTest("G3_CombatHookCapacity_DynamicSmEquivalenceEdgeCasesAndFailClosed", TestG3CombatHookCapacity);
            RunTest("G4_SpirePokerAsyncLog_FormatRotationBoundsFaultFallbackAndShutdown", TestG4SpirePokerAsyncLog);
            RunTest("G5_CombatPlayersSnapshot_RealSts2HarmonyEquivalenceMutationsAndGuards", TestG5CombatPlayersSnapshot);
            RunTest("G6_RegentFontLookup_RealDllMorphologyGuardsAndManagedTreeEquivalence", TestG6RegentFontLookup);
            RunTest("G7_GodotStringNameAscii_RealIlGuardsAndBufferEquivalence", TestG7GodotStringNameAsciiFastPath);
            RunTest("H1_RichTextSine_RealIlGuardsTranspilerAndFallbackSemantics", TestH1RichTextSineFastPath);
            RunTest("H2_SpirePokerSilhouetteMask_RealDllGuardsEquivalenceAndZeroAlloc", TestH2SpirePokerSilhouetteMaskFastPath);
            RunTest("SpirePoker_LiteralCache_TranspilerRollback_And_V3Warmup", TestSpirePokerLiteralCacheAndV3Warmup);
            RunTest("SpirePoker_Runtime_Targets_RealHarmony", TestSpirePokerRuntime);
            RunTest("Regent_EmptyFont_And_HighlightScope_Coexistence", TestRegentEmptyFontAndHighlightScope);
            RunTest("Regent_v1_1_2_Compat_Safety_And_Scope_Regression", RegentV112RegressionTests.RunAll);
            RunTest("IdleCleanup_AsyncPump_IndependentEnable_And_ConfigToggle", TestIdleCleanupAsyncPumpAndConfigToggle);
            RunTest("IdleCleanup_QuickRestart_UiEdgeInvalidation_And_DiagGate", TestIdleCleanupQuickRestartUiEdgeAndInvalidation);
            RunTest("IdleCleanup_DeferredInstall_LockSkip_WeakCollect_And_Retry", TestIdleCleanupDeferredInstallLockSkipAndRetry);
            RunTest("RegentFx_DemandGate_RealDllGuardsTranspilerAndZeroAlloc", TestRegentFxDemandGate);
            RunTest("CrashDiagnostics_MonitorSetupFailure_ConfirmsHelperExit", TestCrashHelperStopConfirmation);
            RunTest("SpinePtrcallPoc_Phase2_GuardsNegativeCasesHistogramsAndBypass", TestSpinePtrcallPocPhase2);
            RunTest("CardPool_OnlyEmptySignalListsAndUnmodifiedPool", delegate {
                Type type = typeof(CardPoolAdapter);
                MethodInfo entry = CardPoolAdapter.Entry;
                MethodInfo free = CardPoolAdapter.ReturnCard;
                MethodInfo clear = CardPoolAdapter.ClearSignals;
                MethodInfo dispatch = type.GetMethod("Dispatch");
                MethodInfo copied = type.GetMethod("Clear", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo incoming = typeof(Godot.GodotObject).GetMethod("GetIncomingConnections", Type.EmptyTypes);
                MethodInfo outgoing = type.GetMethod("Outgoing");
                Assert(entry != null && !entry.IsGenericMethod && CardPoolAdapter.MatchesGame(), "Exact pool methods found");
                var source = HarmonyLib.PatchProcessor.GetOriginalInstructions(entry);
                var routed = new List<CodeInstruction>(CardPoolAdapter.Route(source));
                Assert(routed.FindAll(x => x.Calls(dispatch)).Count == 1, "Single dispatch call");
                var empty = new List<CodeInstruction> { new CodeInstruction(OpCodes.Ret) };
                Assert(!new List<CodeInstruction>(CardPoolAdapter.Route(empty)).Exists(x => x.Calls(dispatch)), "Foreign dispatch preserved");
                var ret = CardPoolAdapter.RewriteReturn(HarmonyLib.PatchProcessor.GetOriginalInstructions(free));
                MethodInfo outer = type.GetMethod("ClearBatch", BindingFlags.NonPublic | BindingFlags.Static);
                Assert(outer != null && ret.FindAll(x => x.Calls(outer)).Count == 1 && !ret.Exists(x => x.Calls(copied)), "Exactly one batch for the card root");
                var il = new List<CodeInstruction>(CardPoolAdapter.RewriteClear(HarmonyLib.PatchProcessor.GetOriginalInstructions(clear)));
                Assert(il.FindAll(x => x.Calls(copied)).Count == 1 && il.FindAll(x => x.Calls(incoming)).Count == 1 &&
                    il.FindAll(x => x.Calls(outgoing)).Count == 1, "Recursion, incoming and checked outgoing");
                bool rejected = false;
                try { CardPoolAdapter.RewriteReturn(empty); } catch (InvalidOperationException) { rejected = true; }
                Assert(rejected, "Incompatible IL rejected before touching the dispatch site");
                var other = new Harmony("sts2perf.cardpool.test");
                Assert(CardPoolAdapter.Unclaimed(), "Fresh pool");
                try {
                    other.Patch(clear, prefix: new HarmonyMethod(typeof(DummyPatches), "PassPrefix"));
                    Assert(!CardPoolAdapter.Unclaimed(), "A late patch yields control to the original pool");
                } finally {
                    other.Unpatch(clear, HarmonyPatchType.All, other.Id);
                }
            });
            RunTest("CardColor_OnlyOriginalTitleAndCosts", delegate {
                Type card = typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard);
                MethodInfo from = typeof(Godot.Control).GetMethod("AddThemeColorOverride", new Type[] { typeof(Godot.StringName), typeof(Godot.Color) });
                MethodInfo to = typeof(CardColorAdapter).GetMethod("Apply");
                foreach (string name in new string[] { "UpdateTitleLabel", "UpdateEnergyCostColor", "UpdateStarCostColor" }) {
                    MethodInfo method = card.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
                    var il = HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                    var result = new List<CodeInstruction>(CardColorAdapter.Rewrite(il, method));
                    Assert(result.Count == il.Count && result.FindAll(i => i.Calls(to)).Count == 2, "Title or cost color pair " + name);
                    for (int i = 0; i < il.Count; i++)
                        Assert(il[i].Calls(from) ? result[i].Calls(to) : ReferenceEquals(il[i], result[i]), "Leave all game logic unchanged in " + name);
                    il.Insert(0, new CodeInstruction(OpCodes.Nop));
                    result = new List<CodeInstruction>(CardColorAdapter.Rewrite(il, method));
                    Assert(!result.Exists(i => i.Calls(to)), "Other transpilers keep control of " + name);
                }
            });
            RunTest("ProgressText_ExactReadAndOriginalValidation", delegate {
                // An ASCII result can still be malformed JSON. Only the game's
                // original SaveContent.IsWhole decides whether a backup proceeds.
                string ascii = "{\r\n\"cards\":[\"\\u732b\",\"abc\"]}\r\n";
                byte[] bytes = System.Text.Encoding.ASCII.GetBytes(ascii);
                string decoded = BackupTextAdapter.Decode(bytes, bytes.Length);
                Assert(string.Equals(decoded, ascii, StringComparison.Ordinal), "Keep CR, LF, escapes and bytes");
                Assert(MegaCrit.Sts2.Core.Saves.SaveContent.IsWhole(decoded), "Game accepts complete valid text");
                byte[] partial = System.Text.Encoding.ASCII.GetBytes("{\"x\":1");
                Assert(!MegaCrit.Sts2.Core.Saves.SaveContent.IsWhole(BackupTextAdapter.Decode(partial, partial.Length)),
                    "Game still rejects a truncated document");
                Assert(BackupTextAdapter.Decode(null, 4) == null && BackupTextAdapter.Decode(new byte[0], 0) == null &&
                    BackupTextAdapter.Decode(bytes, bytes.Length + 1) == null, "Short or missing input uses game decoding");
                foreach (byte[] data in new byte[][] {
                    System.Text.Encoding.UTF8.GetBytes("真实中文"), new byte[] { 0xef, 0xbb, 0xbf, 0x31 },
                    new byte[] { 49, 0, 50 }, new byte[] { 0xff, 50 } })
                    Assert(BackupTextAdapter.Decode(data, data.Length) == null, "Non-ASCII, BOM, NUL or broken encoding uses original path");

                var method = BackupTextAdapter.Target();
                var code = HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                var result = new List<CodeInstruction>(BackupTextAdapter.Rewrite(code, method));
                var replacement = typeof(BackupTextAdapter).GetMethod("ReadText");
                Assert(code.Count == result.Count && result.FindAll(i => i.Calls(replacement)).Count == 1,
                    "Expected one text read");
                int changed = 0;
                for (int j = 0; j < result.Count; j++) {
                    if (ReferenceEquals(result[j], code[j])) continue;
                    changed++;
                    Assert(result[j].Calls(replacement) &&
                        result[j + 1].Calls(typeof(MegaCrit.Sts2.Core.Saves.SaveContent).GetMethod("IsWhole")),
                        "Keep validation immediately after text decoding");
                }
                Assert(changed == 1, "Leave the rest of the backup operation intact");
                code.Insert(0, new CodeInstruction(OpCodes.Nop));
                var foreign = new List<CodeInstruction>(BackupTextAdapter.Rewrite(code, method));
                Assert(!foreign.Exists(i => i.Calls(replacement)), "Do not replace a third-party reader");
            });
            RunTest("CombatCode_OnlyKnownNonGenericGameMethods", delegate {
                var module = typeof(MegaCrit.Sts2.Core.Runs.RunManager).Module;
                Assert(!CombatCodeProfile.Matches(Guid.Empty), "An unknown build must not consume another build's tokens");
                Assert(!CombatCodeWarmup.Eligible(null), "Constructors are not methods to prepare");
                Assert(!CombatCodeWarmup.Eligible(typeof(System.Collections.Generic.List<>).GetMethod("Clear")), "Open generic types must be skipped");
                Assert(!CombatCodeWarmup.Eligible(typeof(System.IO.Stream).GetMethod("Flush", Type.EmptyTypes)), "Abstract methods must be skipped");
                Assert(CombatCodeWarmup.Eligible(typeof(string).GetMethod("Substring", new Type[] { typeof(int) })), "Normal managed method shape");
                int last=0, eligible=0;
                foreach (int row in CombatCodeProfile.Rows) {
                    Assert(row > last, "The profile must have unique sorted positive rows");
                    last = row;
                    if (!CombatCodeProfile.Matches(module.ModuleVersionId)) continue;
                    var method = module.ResolveMethod(0x06000000 | row) as System.Reflection.MethodInfo;
                    Assert(method != null && method.Module == module && method.DeclaringType.FullName.StartsWith("MegaCrit.Sts2.Core.", StringComparison.Ordinal), "Unexpected method token");
                    if (CombatCodeWarmup.Eligible(method)) eligible++;
                }
                if (CombatCodeProfile.Matches(module.ModuleVersionId))
                    Assert(eligible > 0 && eligible == CombatCodeProfile.Rows.Length, "Every entry must be safe to prepare");
            });
            RunTest("CombatWindow_TimeBeforeAndAfterPlay", delegate {
                string window = null;
                var s = new CombatPacing(delegate(string v) { window = v; });
                var active = CombatWindowPhase.CombatPlay;
                s.Observe(CombatWindowPhase.CombatSetup, 8, 1, 463);
                s.Observe(active, 8, 0, 35, 1);
                s.Observe(active, 8, 0, 496);
                s.Observe(active, 8, 1, 18);
                s.Observe(active, 8, 0, 12);
                s.Observe(active, 8, 1, 4);
                s.Observe(active, 8, 0, 9);
                s.Observe(active, 8, 0, 4);
                s.Observe(active, 8, 0, 10);
                s.Observe(active, 8, 2, 39, 11);
                string tail = s.Observe(active, 9, 0, 35, 2);
                Assert(tail.Contains("frames=7 plays=4") && tail.Contains("maxMs=39.00"), "Leave the first-play tail unchanged");
                Assert(window == "CombatWindow token=8 preFrames=2 preMs=531.00 preMaxMs=496.00 pre35=2 preCanvas35=1 play35=1 playCanvas35=1 lightRuns=1 heavyRuns=2 fullLow1=2.02 lightDraw3=0 lightPlay=0 lightCanvas=0 lightGc=NA lightPump1=0 lightUnmarked=3 playAtMs=0,16,78,78", "Unexpected window "+window);
                Assert(s.Finish()==null && window.Contains("token=9 preFrames=1 preMs=35.00") && window.EndsWith("playAtMs=NA"), "No card is not a false first play");
                window = null;
                Assert(s.Finish()==null && window==null,"No duplicate shutdown window");
                for(int i=0; i<97; i++) s.Observe(active,10,1,5);
                s.Finish();
                Assert(window.EndsWith("lightRuns=0 heavyRuns=0 fullLow1=200.00 lightDraw3=0 lightPlay=0 lightCanvas=0 lightGc=NA lightPump1=0 lightUnmarked=0 playAtMs=NA"),"Omit a partial timing sequence");
                MeasurePacingFrames(s);
                s.Finish();
                Assert(MeasurePacingFrames(s)==0, "Allocations in combat summary hot path");
            });
            RunTest("CombatWindow_OverlappingMarkersAndWholeTail", delegate {
                string window = null;
                var s = new CombatPacing(delegate(string v) { window = v; });
                var p = CombatWindowPhase.CombatPlay;
                s.Observe(p, 1, 0, 125, 2, 1, 0);
                s.Observe(p, 1, 1, 10, 1, 0, 44000, 1);
                s.Observe(p, 1, 0, 12, 0, 0, 0);
                s.Observe(p, 1, 0, 9, 0, 0, 0);
                s.Observe(p, 1, 1, 18, 1, 0, 40000, 7.8);
                s.Observe(p, 1, 0, 4, 0, 0, 0);
                var first=s.Finish();
                Assert(first.Contains("frames=5 plays=2 low1=55.56") && window.Contains("fullLow1=8.00 lightDraw3=2 lightPlay=1 lightCanvas=1 lightGc=1 lightPump1=1 lightUnmarked=1"), "Context markers must only cover light frames: "+window);
                s.Observe(p,2,1,5,0,0,0);
                s.Finish();
                Assert(window.Contains("fullLow1=200.00 lightDraw3=0 lightPlay=0 lightCanvas=0 lightGc=0 lightPump1=0 lightUnmarked=0"), "No stale whole-window state");
                for (int i=0;i<=CombatPacing.Capacity*100;i++) s.Observe(p,3,0,5);
                s.Finish();
                Assert(window.Contains("fullLow1=NA "), "Incomplete tails must stay unavailable");
            });
            RunTest("CombatSlices_MissingOrMultipleDrawsAreUnknown", delegate {
                var c = new DrawClock();
                Assert(c.Read(1,11)==LightBand.Unknown, "No draw");
                c.Pre(7); c.Post(9);
                Assert(c.Read(1,11)==LightBand.Before, "Update dominated");
                c.Pre(2); c.Post(8);
                Assert(c.Read(1,11)==LightBand.Render, "Draw dominated");
                c.Pre(2); c.Post(4);
                Assert(c.Read(1,11)==LightBand.After, "After draw dominated");
                c.Pre(6); c.Post(10);
                Assert(c.Read(1,11)==LightBand.Mixed, "Exactly half is not a majority");
                c.Pre(4); c.Pre(5); c.Post(8);
                Assert(c.Read(1,11)==LightBand.Unknown, "Two pre-draws");
                c.Pre(4); c.Post(9); c.Post(10);
                Assert(c.Read(1,11)==LightBand.Unknown, "Two post-draws");
                c.Post(4); c.Pre(7);
                Assert(c.Read(1,11)==LightBand.Unknown, "Inverted signals");
                c.Pre(10); c.Post(14);
                Assert(c.Read(1,11)==LightBand.Unknown && c.Read(11,15)==LightBand.Unknown, "No stale sample");
            });

            RunTest("CombatSlices_BucketsLastPlayAndNoAllocation", delegate {
                string report = null;
                var s = new CombatPacing(delegate(string line) { if (line.StartsWith("CombatSlices ")) report = line; }, true);
                var p = CombatWindowPhase.CombatPlay;
                s.Observe(p,1,0,12,band:LightBand.Before);
                s.Observe(p,1,1,10,band:LightBand.Before);
                s.Observe(p,1,0,10,band:LightBand.Render);
                s.Observe(p,1,0,990,band:LightBand.Render);
                s.Observe(p,1,1,10,band:LightBand.After);
                s.Observe(p,1,0,12,band:LightBand.Mixed);
                s.Observe(p,1,0,12);
                s.Observe(p,1,0,1000.0/120,band:LightBand.After);
                s.Observe(p,1,0,1000.0/60,band:LightBand.Render);
                s.Observe(p,2,1,3);
                Assert(report=="CombatSlices token=1 before=1 render=2 after=1 mixed=1 unknown=1 peak=4 sec=1 afterLast=3 tailMs=49.00", "Split diagnostics: "+report);
                s.Finish();
                Assert(report=="CombatSlices token=2 before=0 render=0 after=0 mixed=0 unknown=0 peak=0 sec=NA afterLast=0 tailMs=0.00", "No fake peak: "+report);
                report=null;
                s.Observe(p,3,0,10); s.Finish();
                Assert(report==null, "No first play");
                MeasurePacingFrames(s);
                s.Finish();
                Assert(MeasurePacingFrames(s)==0, "Diagnostic slices must not allocate per frame");
            });

            RunTest("CombatPacing_ExactTailsAndTokenIsolation", delegate {
                var s = new CombatPacing();
                var phase = CombatWindowPhase.CombatPlay;
                s.Observe(CombatWindowPhase.CombatSetup, 1, 1, 240);
                s.Observe(phase, 1, 0, 300);
                s.Observe(phase, 1, 1, 20);
                s.Observe(phase, 1, 0, 10);
                for (int i = 0; i < 99; i++) s.Observe(phase, 1, 0, 4);
                string first = s.Observe(phase, 2, 1, 8);
                Assert(first == "CombatPacing token=1 frames=101 plays=1 low1=66.67 low01=50.00 over8_33=2 over16_67=1 streak8_33=2 maxMs=20.00",
                    "No setup or pre-play frames, slowest ceil(N*p) by time, missing reset tolerated: " + first);
                for (int i = 0; i < 4095; i++) s.Observe(phase, 2, 0, 4);
                for (int i = 0; i < 5; i++) s.Observe(phase, 2, 1, 40);
                string next = s.Observe(CombatWindowPhase.CombatTransition, 2, 0, 100);
                // 4101 frames. Slowest 42 = (5*40 + 8 + 36*4) ms, slowest 5 = 200 ms.
                Assert(next.Contains("frames=4101 plays=6 low1=119.32 low01=25.00") && next.Contains("streak8_33=5"), "Keep late spikes " + next);
                Assert(s.Finish() == null, "No duplicate on exit");
                // Warm the same test loop before checking steady-state allocations.
                MeasurePacingFrames(s);
                s.Finish();
                long allocated = MeasurePacingFrames(s);
                Assert(allocated == 0, "No per-frame allocation " + allocated);
                Assert(s.Finish().Contains("low1=NA low01=33.33"), "Never report inaccurate low for an overflowed tail");
            });
            RunTest("CombatFrameWindowRecorder_OptInPhaseFilterAndCsvOutput", TestCombatFrameWindowRecorder);
            RunTest("Beta3_Config_ExperimentalDefaultsAndLocalization", Beta3AllocOptimizationTests.TestConfigExperimentalDefaultsAndLocalization);
            RunTest("Beta3_C3_CombatModSubscribers_RealBaseLibCloneSaveAndLazy", Beta3AllocOptimizationTests.TestC3CombatModSubscribers);
            RunTest("Beta4_Config_ExperimentalDefaultsAndLocalization", Beta4LongHitchOptimizationTests.TestConfigAndLocalization);
            RunTest("Portrait_TypeScopedPrefixes", Beta4LongHitchOptimizationTests.TestPortraitTypeScope);
            RunTest("Portrait_OnlyLiteralIdentityTranspiler", Beta4LongHitchOptimizationTests.TestPassThroughGuard);
            RunTest("Diagnostics_DetailedDrawTiming", CheckObservedDrawInterval);
            RunTest("Beta4_B1_RunExternalPortraitWarmup_DualScopeGuardsAndRaces", Beta4LongHitchOptimizationTests.TestB1RunExternalPortraitWarmup);
            RunTest("Beta4_SpirePoker43AssetListAndMissingSkip", Beta4LongHitchOptimizationTests.TestSpirePoker43AssetListAndMissingSkip);
            RunTest("Current_Lookup_Shape", delegate {
                foreach (string[] spec in new string[][] {
                    new string[] { @"3841341540\ClaudeFool\ClaudeFool.dll", "ClaudeFool.Settings", "Table" },
                    new string[] { @"3748331824\Merchant2CuteII.dll", "Merchant2CuteII.script.Compat.SkinChangerCompatibility", "Discover" }
                }) {
                    string path = RequireWorkshopSample("Current_" + spec[2], spec[0]);
                    Type type = Assembly.LoadFrom(path).GetType(spec[1], true);
                    MethodInfo method = type.GetMethod(spec[2], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    List<CodeInstruction> il = HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                    List<CodeInstruction> patched = new List<CodeInstruction>(ModLookupAdapter.Rewrite(il, method));
                    Assert(patched.Count == il.Count, "Lookup stack must be preserved");
                    bool merchant = spec[2] == "Discover";
                    MethodInfo replacement = typeof(ModLookupAdapter).GetMethod(merchant ? "Resolve" : "GetOptionsKey");
                    int changed = patched.FindAll(x => x.Calls(replacement)).Count;
                    Assert(changed == (merchant ? 1 : 3), spec[2] + " replacements=" + changed);
                    if(merchant) {
                        // Run Harmony's actual transpiler pipeline on the Workshop build.
                        // Do not invoke its Discover method or any provider.
                        var h=new Harmony("smoother.tests.active-merchant");
                        var rewrite=typeof(ModLookupAdapter).GetMethod("Rewrite",BindingFlags.Static|BindingFlags.NonPublic);
                        try {
                            h.Patch(method,transpiler:new HarmonyMethod(rewrite));
                            var emitted=PatchProcessor.GetCurrentInstructions(method);
                            Assert(emitted.FindAll(x=>x.Calls(replacement)).Count==1,"Installed Merchant loader lookup");
                        } finally {
                            h.Unpatch(method,rewrite);
                        }
                        int site=ModLookupAdapter.LoaderSite(il);
                        Assert(site>0 && patched[site].Calls(replacement),"Only the loader probe may be cached");
                        for(int i=0;i<patched.Count;i++)if(i!=site)
                            Assert(object.ReferenceEquals(patched[i],il[i]),"Preserve service and version lookups verbatim");
                        var copy=HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                        copy[site-1].operand="Unknown.Loader";
                        Assert(ModLookupAdapter.LoaderSite(copy)<0,"No arbitrary string lookup");
                        copy=HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                        copy[site].opcode=OpCodes.Call;
                        Assert(ModLookupAdapter.LoaderSite(copy)<0,"Preserve non-virtual lookups");
                        copy=HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                        copy.InsertRange(site+1,new[]{il[site-1],il[site]});
                        Assert(ModLookupAdapter.LoaderSite(copy)<0,"Ambiguous repeated lookup");
                        copy=HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                        copy[site].labels.Add(default(System.Reflection.Emit.Label));
                        Assert(ModLookupAdapter.LoaderSite(copy)<0,"Do not replace a branch target");
                    }
                    il.Insert(0, new CodeInstruction(OpCodes.Nop));
                    var other = new List<CodeInstruction>(ModLookupAdapter.Rewrite(il, method));
                    Assert(!other.Exists(x => x.Calls(replacement)), "Preserve an external rewrite");
                }
            });
            RunTest("Merchant_LateProviderAndInvalidation", delegate {
                var saved = HarmonyModuleCacheBridge.ActiveEngine;
                try {
                    var engine = new HarmonyModuleCacheEngine(null, null, null, null);
                    engine.MarkInstalled();
                    HarmonyModuleCacheBridge.ActiveEngine = engine;
                    Assembly origin = typeof(Program).Assembly;
                    Assert(ModLookupAdapter.Resolve(origin, typeof(Program).FullName) == typeof(Program), "Other names pass through");
                    int start = ModLookupAdapter.MissHits;
                    Assert(ModLookupAdapter.Resolve(origin, ModLookupAdapter.Loader) == null, "No early provider");
                    Assert(ModLookupAdapter.Resolve(origin, ModLookupAdapter.Loader) == null && ModLookupAdapter.MissHits == start + 1, "Reuse only a known miss");
                    engine.NotifyAssemblyLoaded();
                    Assert(ModLookupAdapter.Resolve(origin, ModLookupAdapter.Loader) == null && ModLookupAdapter.MissHits == start + 1, "Retry after module change");
                    var asm = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SkinTest_" + Guid.NewGuid().ToString("N")), AssemblyBuilderAccess.RunAndCollect);
                    var module = asm.DefineDynamicModule("late");
                    Assert(ModLookupAdapter.Resolve(asm, ModLookupAdapter.Loader) == null, "Not yet defined");
                    var type = module.DefineType(ModLookupAdapter.Loader, TypeAttributes.Public).CreateType();
                    Assert(ModLookupAdapter.Resolve(asm, ModLookupAdapter.Loader) == type, "Dynamic provider visible without an assembly event");
                } finally { HarmonyModuleCacheBridge.ActiveEngine = saved; }
            });
            RunTest("ClaudeFool_KeepPriorityWork", delegate {
                Assert(FoolWarmPacing.CanSpace(0, 983, 178) && FoolWarmPacing.CanSpace(-2, 1032, 178), "Space only later idle steps");
                Assert(!FoolWarmPacing.CanSpace(0.001, 999, 178) && !FoolWarmPacing.CanSpace(double.NaN, 999, 178), "Respect the skin timer");
                Assert(!FoolWarmPacing.CanSpace(0, 982, 178) && !FoolWarmPacing.CanSpace(0, 1100, 177) &&
                    !FoolWarmPacing.CanSpace(-1, 0, 0), "Rewound and priority poses run immediately");
            });
            RunTest("ClaudeFool_OnlySoloParty", delegate {
                var fool = (CharacterModel)RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Characters.Fool));
                var silent = (CharacterModel)RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Characters.Silent));
                Assert(ClaudeFoolAdapter.IsSoloFool(new CharacterModel[] { fool }, false), "Only warm the active Fool");
                Assert(!ClaudeFoolAdapter.IsSoloFool(null, false) &&
                    !ClaudeFoolAdapter.IsSoloFool(new CharacterModel[] { silent }, false) &&
                    !ClaudeFoolAdapter.IsSoloFool(new CharacterModel[] { fool }, true) &&
                    !ClaudeFoolAdapter.IsSoloFool(new CharacterModel[] { fool, silent }, false) &&
                    !ClaudeFoolAdapter.IsSoloFool(new HashSet<CharacterModel> { fool }, false),
                    "Leave multiplayer, other heroes and unknown enumerables alone");
            });
            RunTest("ClaudeCrown_OnlyUnmappedChinese", delegate {
                const string normal = "res://themes/kreon_regular_shared.tres";
                const string bold = "res://themes/kreon_bold_shared.tres";
                Assert(ClaudeFoolAdapter.Supported("zhs", normal, 0) && ClaudeFoolAdapter.Supported("zht", bold, 0),
                    "Known primary fonts supported in both Chinese locales");
                Assert(!ClaudeFoolAdapter.Supported("eng", bold, 0) && !ClaudeFoolAdapter.Supported(null, normal, 0) &&
                    !ClaudeFoolAdapter.Supported("zhs", normal, 1) && !ClaudeFoolAdapter.Supported("zht", "custom", 0),
                    "Preserve non-target locales, existing fallbacks and custom primary fonts");
            });
            RunTest("RoomGc_BackgroundBounds", Beta4LongHitchOptimizationTests.TestRoomGcPolicy);
            RunTest("Beta4_B3_PreloadGcThrottle_LaunchFlowPolicyAndRealSts2Il", Beta4LongHitchOptimizationTests.TestB3PreloadGcThrottlePolicyAndRealSts2Il);
            RunTest("Beta5_ConfigConsolidation_Migration_And_AsyncLogGuard", Beta5SwitchConsolidationTests.RunAll);

            WorkshopTestLocator.PrintCoverageSummary();
            Console.WriteLine("RESULTS: passed=" + _passed + " failed=" + _failed + " skipped=" + _skipped);
            return _failed == 0 ? 0 : 1;
        }

        private static void TestCrashHelperStopConfirmation() {
            string releaseFile = Path.Combine(Path.GetTempPath(), "sts2-stop-" + Guid.NewGuid().ToString("N"));
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath) {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            if (string.Equals(Path.GetFileNameWithoutExtension(start.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--crash-stop-fixture");
            start.ArgumentList.Add(releaseFile);

            using (var helper = System.Diagnostics.Process.Start(start))
            using (var cancelled = new ManualResetEvent(false))
            using (var stopping = new ManualResetEvent(false))
            using (var unconfirmed = new ManualResetEvent(false)) {
                var setupError = new InvalidOperationException("Injected failure after helper start");
                Task supervisor = Task.Run(delegate {
                    CrashDiagnostics.SuperviseStartedHelper(helper, cancelled,
                        delegate { throw setupError; }, delegate { stopping.Set(); }, delegate { unconfirmed.Set(); });
                });
                try {
                    Assert(stopping.WaitOne(5000), "A monitoring setup exception must initiate cleanup.");
                    Task<string> eof = helper.StandardOutput.ReadLineAsync();
                    Assert(eof.Wait(5000) && eof.Result == "eof", "The started helper must receive EOF even after setup fails.");
                    Assert(unconfirmed.WaitOne(8000), "A helper still exiting must be reported as unconfirmed after five seconds.");
                    Assert(!helper.HasExited && !supervisor.IsCompleted, "Cleanup must retain the helper while it is still alive.");
                } finally {
                    File.WriteAllText(releaseFile, "exit");
                    try {
                        Assert(SpinWait.SpinUntil(delegate { return supervisor.IsCompleted; }, 7000),
                            "Cleanup must finish after the helper exits.");
                        Assert(helper.HasExited && helper.ExitCode == 0, "The helper must exit cooperatively.");
                    } finally {
                        if (!helper.HasExited) helper.Kill();
                        File.Delete(releaseFile);
                    }
                }
                Assert(supervisor.IsFaulted && ReferenceEquals(supervisor.Exception.InnerException, setupError),
                    "The original setup failure must remain observable after exit is confirmed.");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long MeasurePacingFrames(CombatPacing s) {
            long baseline = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i <= 100 * CombatPacing.Capacity; i++)
                s.Observe(CombatWindowPhase.CombatPlay, 4, i == 0 ? 1 : 0, (i % 30) + 1);
            return GC.GetAllocatedBytesForCurrentThread() - baseline;
        }

        private static void TestCombatFrameWindowRecorder() {
            string err;
            CombatFrameWindowRecorder inactive = new CombatFrameWindowRecorder(null, 8);
            Assert(!inactive.IsEnabled, "Empty/null path must leave CombatFrameWindowRecorder inactive");
            inactive.TryRecord(1L, 6000.0, 16.0, 1, CombatWindowPhase.CombatPlay, 1, 0, false);
            Assert(inactive.RecordedCount == 0 && inactive.DroppedCount == 0, "Inactive recorder must stay zero");
            Assert(!inactive.FlushToFile(out err), "Inactive FlushToFile must return false");

            CombatFrameWindowRecorder blank = new CombatFrameWindowRecorder("   ", 8);
            Assert(!blank.IsEnabled, "Whitespace path must leave CombatFrameWindowRecorder inactive");

            string tmpCsv = Path.Combine(Path.GetTempPath(), "sts2-combat-frames-" + Guid.NewGuid().ToString("N") + ".csv");
            try {
                CombatFrameWindowRecorder rec = new CombatFrameWindowRecorder(tmpCsv, 3);
                Assert(rec.IsEnabled, "Valid path must enable recorder");

                rec.TryRecord(1L, 5100.0, 8.2, 0, CombatWindowPhase.Unknown, 0, 0, false);
                rec.TryRecord(2L, 5200.0, 12.4, 0, CombatWindowPhase.Menu, 0, 0, false);
                rec.TryRecord(3L, 6100.0, 14.5, 1, CombatWindowPhase.CombatSetup, 0, 5, true, null);
                rec.TryRecord(4L, 6200.0, 38.25, 1, CombatWindowPhase.CombatPlay, 1, 0, false, "STRIKE_SILENT");
                rec.TryRecord(5L, 7100.0, 19.1, 1, CombatWindowPhase.CombatTransition, 0, 0, false);
                rec.TryRecord(6L, 8100.0, 21.0, 2, CombatWindowPhase.CombatPlay, 2, 1, false, "DEFEND_SILENT");

                Assert(rec.RecordedCount == 3 && rec.DroppedCount == 1,
                    "Expected 3 recorded combat frames (cap=3, Menu/Unknown filtered) and 1 dropped, got " + rec.RecordedCount + "/" + rec.DroppedCount);

                Assert(rec.FlushToFile(out err) && err == null, "First FlushToFile failed: " + err);
                System.Text.UTF8Encoding utf8NoBom = new System.Text.UTF8Encoding(false);
                string firstText = File.ReadAllText(tmpCsv, utf8NoBom);
                string[] lines = File.ReadAllLines(tmpCsv, utf8NoBom);
                Assert(lines.Length == 4, "Expected header + 3 CSV rows, got " + lines.Length);
                Assert(lines[0] == "frame_index,since_init_ms,frame_ms,combat_token,phase,card_plays,card_draws,has_sync_preload,played_card_id",
                    "Unexpected CSV header: " + lines[0]);
                Assert(lines[1] == "3,6100.000,14.5000,1,CombatSetup,0,5,1,", "Row 1 mismatch: " + lines[1]);
                Assert(lines[2] == "4,6200.000,38.2500,1,CombatPlay,1,0,0,STRIKE_SILENT", "Row 2 mismatch: " + lines[2]);
                Assert(lines[3] == "5,7100.000,19.1000,1,CombatTransition,0,0,0,", "Row 3 mismatch: " + lines[3]);

                // Idempotent second flush must succeed without duplicating rows
                Assert(rec.FlushToFile(out err), "Second FlushToFile should succeed idempotently");
                Assert(File.ReadAllText(tmpCsv, utf8NoBom) == firstText, "Second FlushToFile altered output");
            } finally {
                try { if (File.Exists(tmpCsv)) File.Delete(tmpCsv); } catch {}
            }
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SpinePocSelftestDelegate(
            out ulong total,
            out ulong add,
            out ulong get,
            out ulong paired,
            out uint origCalls,
            out ulong retEcho
        );

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void SpinePocGetSnapshotDelegate(out SpinePtrcallPoc.NativeSnapshot snap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int SpinePocSelftestPhase2Delegate(
            out ulong callsiteRejects,
            out ulong reentrancySkips,
            out ulong p95Us,
            out ulong p99Us,
            out ulong maxUs
        );

        private static void TestSpinePtrcallPocPhase2() {
            string oldEnv = Environment.GetEnvironmentVariable("STS2_SPINE_PTRCALL_POC");
            string oldModeEnv = Environment.GetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE");
            string oldReportEnv = Environment.GetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_REPORT");
            string tmpReport = Path.Combine(Path.GetTempPath(), "sts2-spine-poc-neg-" + Guid.NewGuid().ToString("N") + ".json");
            try {
                // 0. Exact C++ / C# ABI struct size check (18 x 4B + 29 x 8B = 304 bytes)
                Assert(Marshal.SizeOf(typeof(SpinePtrcallPoc.NativeSnapshot)) == 304,
                    "NativeSnapshot ABI struct size must be 304 bytes, got " + Marshal.SizeOf(typeof(SpinePtrcallPoc.NativeSnapshot)));

                // 1. Default OFF + passthrough mode default + env & local cfg override behavior + negative Disabled report check
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", null);
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE", null);
                CompatConfig.ResetDefaults();
                Assert(!CompatConfig.EnableSpinePtrcallPoc, "EnableSpinePtrcallPoc defaults to false");
                Assert(CompatConfig.SpinePtrcallPocMode == "passthrough", "SpinePtrcallPocMode defaults to passthrough");

                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_REPORT", tmpReport);
                SpinePtrcallPoc.ResetForTests();
                SpinePtrcallPoc.TryInitializeOnce(null);
                Assert(File.Exists(tmpReport), "Disabled PoC still writes diagnostic JSON when STS2_SPINE_PTRCALL_POC_REPORT is set");
                using (System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(tmpReport))) {
                    System.Text.Json.JsonElement root = doc.RootElement;
                    Assert(root.GetProperty("status").GetString() == "Disabled", "Negative Disabled status expected");
                    Assert(root.GetProperty("mode").GetString() == "passthrough", "Disabled mode should default to passthrough");
                    Assert(!root.GetProperty("loadExtensionAttempted").GetBoolean(), "Disabled run must not attempt LoadExtension");
                    Assert(!root.GetProperty("slotScanAttempted").GetBoolean(), "Disabled run must not attempt slot scan");
                    Assert(!root.GetProperty("nativeModuleLoaded").GetBoolean(), "Disabled run nativeModuleLoaded must be false");
                    Assert(!root.GetProperty("nativeModuleLoadedInProcess").GetBoolean(), "Disabled run nativeModuleLoadedInProcess must be false");
                    Assert(root.GetProperty("pinnedUntilExit").GetInt32() == 0, "Disabled run pinnedUntilExit must be 0");
                    Assert(root.GetProperty("bypassActive").GetInt32() == 0, "Disabled run bypassActive must be 0");
                }

                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", "1");
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE", "BYPASS");
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableSpinePtrcallPoc, "STS2_SPINE_PTRCALL_POC=1 enables PoC gate");
                Assert(CompatConfig.SpinePtrcallPocMode == "bypass", "STS2_SPINE_PTRCALL_POC_MODE=BYPASS normalizes to bypass");

                int app, ign;
                CompatConfig.ApplyConfigLines(new string[] { "EnableSpinePtrcallPoc=false", "SpinePtrcallPocMode=passthrough" }, out app, out ign);
                Assert(app == 2 && ign == 0 && !CompatConfig.EnableSpinePtrcallPoc && CompatConfig.SpinePtrcallPocMode == "passthrough",
                    "Local cfg EnableSpinePtrcallPoc/SpinePtrcallPocMode overrides env");

                CompatConfig.ApplyConfigLines(new string[] { "EnableSpinePtrcallPoc=true", "SpinePtrcallPocMode=invalid_mode" }, out app, out ign);
                Assert(app == 1 && ign == 1 && CompatConfig.EnableSpinePtrcallPoc && CompatConfig.SpinePtrcallPocMode == "bypass",
                    "Invalid SpinePtrcallPocMode ignored cleanly without breaking valid env fallback");

                // 2. Identity & negative preconditions
                string exeOk = SpinePtrcallPoc.ExpectedExeSha256;
                string spOk = SpinePtrcallPoc.ExpectedSpineSha256;
                string spNoReadback = "BC97DAAD1CCC4AF023905261C95CE0E412F3649262B6F848DB7C53936A9AD455";
                string dllPin = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
                string gdPin = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

                Assert(SpinePtrcallPoc.EvaluatePreconditions(false, true, exeOk, spOk, dllPin, dllPin, gdPin, gdPin) == "Disabled",
                    "Disabled precondition short-circuits");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, false, exeOk, spOk, dllPin, dllPin, gdPin, gdPin) == "UnsupportedPlatform",
                    "Non-Win64 platform skipped");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, true, "0000", spOk, dllPin, dllPin, gdPin, gdPin) == "ExeHashMismatch",
                    "EXE hash mismatch skipped");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, true, exeOk, spNoReadback, dllPin, dllPin, gdPin, gdPin) == "SpineHashMismatch",
                    "Non-official Spine DLL hash (BC97DAAD) skipped");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, true, exeOk, spOk, string.Empty, dllPin, gdPin, gdPin) == "PocNotPinned",
                    "Unpinned build fails closed");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, true, exeOk, spOk, dllPin, "CCCC", gdPin, gdPin) == "PocArtifactMismatch",
                    "Tampered native DLL fails closed");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, true, exeOk, spOk, dllPin, dllPin, gdPin, "DDDD") == "PocArtifactMismatch",
                    "Tampered gdextension manifest fails closed");
                Assert(SpinePtrcallPoc.EvaluatePreconditions(true, true, exeOk, spOk, dllPin, dllPin, gdPin, gdPin) == "Ready",
                    "Valid official + pinned identities evaluate Ready");

                string tmpHashFile = Path.Combine(Path.GetTempPath(), "sts2_poc_hashbuf_" + Guid.NewGuid().ToString("N") + ".bin");
                try {
                    byte[] payload = new byte[2621440];
                    for (int i = 0; i < payload.Length; i++) {
                        payload[i] = (byte)((i * 37 + 13) & 0xFF);
                    }
                    File.WriteAllBytes(tmpHashFile, payload);
                    string sha4k, sha1m, shaFallback, final4k, final1m, finalFb;
                    long len4k, len1m, lenFb;
                    Assert(SpinePtrcallPoc.TryHashFileSafe(tmpHashFile, true, out sha4k, out len4k, out final4k, 4096),
                        "TryHashFileSafe 4 KiB buffer must succeed");
                    Assert(SpinePtrcallPoc.TryHashFileSafe(tmpHashFile, true, out sha1m, out len1m, out final1m, SpinePtrcallPoc.ExeHashReadBufferBytes),
                        "TryHashFileSafe 1 MiB buffer must succeed");
                    Assert(SpinePtrcallPoc.TryHashFileSafe(tmpHashFile, true, out shaFallback, out lenFb, out finalFb, 0),
                        "TryHashFileSafe non-positive buffer fallback must succeed");
                    string workerHash = System.Threading.Tasks.Task.Run(delegate {
                        return SpinePtrcallPoc.HashExecutable(tmpHashFile);
                    }).GetAwaiter().GetResult();
                    Assert(string.Equals(workerHash, sha4k, StringComparison.Ordinal) &&
                        SpinePtrcallPoc.HashExecutable(tmpHashFile + ".missing") == string.Empty,
                        "Executable hash overlap checks the entire file and rejects missing images");
                    Assert(len4k == payload.Length && len1m == payload.Length && lenFb == payload.Length,
                        "Buffered TryHashFileSafe byte lengths must match payload length");
                    Assert(string.Equals(sha4k, sha1m, StringComparison.Ordinal) && string.Equals(sha4k, shaFallback, StringComparison.Ordinal) && sha4k.Length == 64,
                        "4 KiB, 1 MiB, and fallback buffers must yield identical full SHA-256 digest");
                } finally {
                    try { if (File.Exists(tmpHashFile)) File.Delete(tmpHashFile); } catch {}
                }

                // 3. Native DLL P/Invoke scan, occupied CAS rejection, pass-through & Phase 2 callsite/reentrancy/histogram/deinit checks
                string nativePocPath = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(Program).Assembly.Location), "..", "Sts2SpinePtrcallPoc.dll"));
                bool requireNative = string.Equals(Environment.GetEnvironmentVariable("STS2_VERIFY_REQUIRE_SPINE_POC_NATIVE"), "1", StringComparison.Ordinal);
                if (requireNative) {
                    Assert(File.Exists(nativePocPath), "BuildSpinePoc mode requires native Sts2SpinePtrcallPoc.dll at " + nativePocPath);
                }

                if (File.Exists(nativePocPath)) {
                    IntPtr hPoc = NativeLibrary.Load(nativePocPath);
                    Assert(hPoc != IntPtr.Zero, "Loaded built Sts2SpinePtrcallPoc.dll cleanly");
                    try {
                        IntPtr pSnap = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_get_snapshot");
                        SpinePocGetSnapshotDelegate fnSnap = (SpinePocGetSnapshotDelegate)Marshal.GetDelegateForFunctionPointer(pSnap, typeof(SpinePocGetSnapshotDelegate));
                        SpinePtrcallPoc.NativeSnapshot offlineSnap;
                        fnSnap(out offlineSnap);
                        Assert(offlineSnap.Installed == 0 && offlineSnap.PinnedUntilExit == 0 && offlineSnap.BypassActive == 0,
                            "Freshly loaded offline PoC DLL must report Installed=0, PinnedUntilExit=0, BypassActive=0");

                        IntPtr pSelf = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_selftest_passthrough");
                        SpinePocSelftestDelegate fnSelf = (SpinePocSelftestDelegate)Marshal.GetDelegateForFunctionPointer(pSelf, typeof(SpinePocSelftestDelegate));
                        ulong total, add, get, paired, retEcho;
                        uint origCalls;
                        int rc = fnSelf(out total, out add, out get, out paired, out origCalls, out retEcho);
                        Assert(rc == 0, "sts2_spine_poc_selftest_passthrough failed with rc=" + rc);
                        Assert(total == 3 && add == 1 && get == 1 && paired == 0 && origCalls == 3,
                            "Expected exact strict-gating counters (total=3, add=1, get=1, paired=0, origCalls=3), got total=" + total + " add=" + add + " get=" + get + " paired=" + paired + " orig=" + origCalls);
                        Assert(retEcho == (0x123456789ABCDEF0UL ^ 0xA55A5AA500000001UL),
                            "Pass-through must preserve return payload unmodified");

                        IntPtr pPhase2 = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_selftest_phase2");
                        SpinePocSelftestPhase2Delegate fnP2 = (SpinePocSelftestPhase2Delegate)Marshal.GetDelegateForFunctionPointer(pPhase2, typeof(SpinePocSelftestPhase2Delegate));
                        ulong rej, reent, p95, p99, maxUs;
                        int rc2 = fnP2(out rej, out reent, out p95, out p99, out maxUs);
                        Assert(rc2 == 0, "sts2_spine_poc_selftest_phase2 failed with rc=" + rc2);
                        Assert(rej == 2 && reent == 1 && p95 <= p99 && p99 <= maxUs && maxUs >= 200,
                            "Phase 2 selftest metrics mismatch: rej=" + rej + " reent=" + reent + " p95=" + p95 + " p99=" + p99 + " max=" + maxUs);

                        Console.WriteLine("[INFO] SpinePtrcallPoc Phase 2 native self-test PASS (ABI=304B, scan 0/2/1, occupied CAS -3, stackwalk+reent+hist+deinit OK)");
                    } finally {
                        NativeLibrary.Free(hPoc);
                    }
                    Assert(!SpinePtrcallPoc.IsNativeModuleLoadedInProcessForTests(),
                        "Offline native selftest must not leave Sts2SpinePtrcallPoc.dll pinned in process after Free");
                }
            } finally {
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", oldEnv);
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE", oldModeEnv);
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_REPORT", oldReportEnv);
                try { if (File.Exists(tmpReport)) File.Delete(tmpReport); } catch {}
                SpinePtrcallPoc.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void CheckObservedDrawInterval() {
            var timer = new DrawClock();
            var detail = new System.Text.StringBuilder();
            DrawInterval sample;
            if (timer.Read(5, 10, out sample) != LightBand.Unknown || sample.Complete)
                throw new InvalidOperationException("Missing signal pair");
            timer.Pre(25);
            timer.Post(85);
            if (timer.Read(20, 90, out sample) != LightBand.Render || !sample.Complete ||
                sample.Before != 5 || sample.Draw != 60 || sample.After != 5)
                throw new InvalidOperationException("Bad phase lengths");
            sample.AppendTo(detail, 0.5);
            if (detail.ToString() != " | DrawSplit(before=2.50ms,draw=30.00ms,after=2.50ms)")
                throw new InvalidOperationException("Bad interval report");
            detail.Clear();
            timer.Pre(100); timer.Pre(110); timer.Post(115);
            if (timer.Read(95, 116, out sample) != LightBand.Unknown || sample.Complete)
                throw new InvalidOperationException("Duplicate pre");
            sample.AppendTo(detail,1);
            if (detail.Length != 0) throw new InvalidOperationException("Invalid interval reported");
            timer.Pre(125); timer.Post(150);
            if (timer.Read(120, 145, out sample) != LightBand.Unknown || sample.Complete)
                throw new InvalidOperationException("Out-of-range post");
            timer.Post(160); timer.Pre(161);
            if (timer.Read(155, 165, out sample) != LightBand.Unknown || sample.Complete)
                throw new InvalidOperationException("Reversed signals");
            timer.Pre(166); timer.Post(167); timer.Post(168);
            if (timer.Read(165, 170, out sample) != LightBand.Unknown || sample.Complete)
                throw new InvalidOperationException("Duplicate post");
            timer.Pre(171); timer.Post(172);
            if (timer.Read(150, 175, out sample) != LightBand.Before || sample.Draw != 1)
                throw new InvalidOperationException("Failed to recover");
            if (timer.Read(175, 180, out sample) != LightBand.Unknown || sample.Complete)
                throw new InvalidOperationException("Reused stale signals");
        }

        private static void RunTest(string name, Action body) {
            try {
                body();
                _passed++;
                Console.WriteLine("[PASS] " + name);
            } catch (MissingWorkshopSample ex) {
                _skipped++;
                Console.WriteLine("[SKIP] " + name + " missing " + ex.Message);
            } catch (Exception ex) {
                _failed++;
                Console.WriteLine("[FAIL] " + name + ": " + ex);
            }
        }

        private sealed class OldTrackSample {
            public int Last;
            public object Earlier(int track) { throw new MissingMethodException(); }
            public void Current(int track) { Last = track; }
        }

        private sealed class InputOwnerSample {
            public readonly OldTrackSample Track = new OldTrackSample();
            public bool Down;
            public int Count;

            public void Send(Godot.InputEvent input) {
                if (input != null) return;
                if (Down) Track.Earlier(4);
                else Track.Earlier(6);
                Count++;
            }
            public void UsesReturn(Godot.InputEvent input) {
                if (Track.Earlier(3) != null) Count++;
            }
        }

        private static int commonTypeStarted, commonBodyEntered;
        private sealed class PrepareSentinel<T> {
            static PrepareSentinel() { commonTypeStarted++; }
            public static int Body(T item) { commonBodyEntered++;return 43; }
            public static void Generic<V>() { commonBodyEntered++; }
        }
        private static void TestAdaptiveMetadata() {
            var core=typeof(object).Module;
            var linq=typeof(System.Linq.Enumerable).Module;
            var game=typeof(CombatState).Module;
            var allowed=new AdaptiveMap(new[]{core,linq,game},new[]{game,linq});
            var changed=new AdaptiveMap(new[]{core,linq},null);
            var methods=new MethodBase[] {
                typeof(string).GetMethod("Substring",new[]{typeof(int)}),
                typeof(List<int>).GetConstructor(new[]{typeof(int)}),
                typeof(Dictionary<int,List<Player>>).GetMethod("TryGetValue"),
                typeof(System.Linq.Enumerable).GetMethod("Empty").MakeGenericMethod(typeof(Player)),
                typeof(System.Linq.Enumerable).GetMethod("Empty").MakeGenericMethod(typeof(List<int>))
            };
            foreach(var method in methods) {
                string key=allowed.Encode(method);
                Assert(key!=null && key.Length<=AdaptiveMap.KeyLimit, "Record closed metadata");
                var resolved=allowed.Decode(key);
                Assert(resolved!=null && resolved.MethodHandle==method.MethodHandle && resolved.DeclaringType==method.DeclaringType,
                    "Restore exact closed method and owner");
                Assert(allowed.Decode(key+"x")==null && allowed.Decode(key.Substring(0, key.Length-1))==null,"Reject incomplete metadata");
                Assert(allowed.Decode(Guid.Empty.ToString("N")+key.Substring(32))==null,"Unknown module fails locally");
                Assert(allowed.Decode(key.Replace("#6","#2"))==null, "Type rows are not method rows");
            }
            Assert(changed.Decode(allowed.Encode(methods[2]))==null && changed.Decode(allowed.Encode(methods[3]))==null &&
                changed.Decode(allowed.Encode(methods[4]))!=null, "Keep unrelated jobs across mod or game updates");
            Assert(allowed.Encode(typeof(List<>).GetMethod("Clear"))==null && allowed.Encode(typeof(System.Linq.Enumerable).GetMethod("Empty"))==null,
                "Reject unbound generic definitions");
            var ownerType=typeof(List<Player>);
            string foreign=allowed.Encode(ownerType.GetMethod("Clear"));
            string wrongOwner=allowed.Encode(methods[0]).Split('#')[0]+"#"+foreign.Split('#')[1];
            Assert(allowed.Decode(wrongOwner)==null,"Unrelated declaring type rejected even in the same assembly");
            Assert(allowed.Decode(null)==null && allowed.Decode(new string('f',2048))==null && allowed.Decode(new string('[',78))==null,
                "Bound the input length");
            string stem=allowed.Encode(methods[0]).Split('#')[0];
            string nest=stem;
            for(int i=0;i<10;i++)nest=stem+"["+nest+"]";
            Assert(allowed.Decode(nest+"#6000001")==null,"Recursion bound");
        }

        private static void TestCompileBudget() {
            Assert(CombatCodeWarmup.Slots(3,true,false,false,1000)==0, "combat pauses all lanes");
            Assert(CombatCodeWarmup.Slots(3,false,true,false,1000)==2, "leave a lane for the loader");
            Assert(CombatCodeWarmup.Slots(3,false,true,false,0)==1, "slow frame throttles peers");
            Assert(CombatCodeWarmup.Slots(1,false,true,false,1000)==1, "one lane still works during loading");
            Assert(CombatCodeWarmup.Slots(3,false,false,true,1000)==1, "in run");
            Assert(CombatCodeWarmup.Slots(3,false,false,false,0)==1, "no initial wait");
            Assert(CombatCodeWarmup.Slots(3,false,false,false,200)==3, "idle menu");
            Assert(CombatCodeWarmup.Slots(1,false,false,false,500)==1, "single lane");
            var budget = new CompileBudget();
            var held = new System.Threading.ManualResetEventSlim();
            var passed = new System.Threading.ManualResetEventSlim();
            bool first=false, next=false;
            var worker=new System.Threading.Thread(delegate() {
                held.Set();
                first=budget.Wait(0);
                passed.Set();
                next=budget.Wait(2);
            }) { IsBackground=true };
            worker.Start();
            try {
                Assert(held.Wait(2000) && !passed.Wait(30),"held ticket must not run during combat");
                budget.Set(1);
                Assert(passed.Wait(2000) && first && !worker.Join(30),"resume held ticket only");
                budget.Drain();
                Assert(worker.Join(2000) && !next && budget.Wait(0),"drain idle workers without dropping held tickets");
            } finally { budget.Close(); }
            var stop=new CompileBudget();
            var peer=new System.Threading.Thread(delegate() { next=stop.Wait(1); }) { IsBackground=true };
            peer.Start();
            stop.Close();
            stop.Set(3);
            Assert(peer.Join(2000) && !next && !stop.Wait(0),"shutdown wakes all workers permanently");
        }

        private static void TestJobOrder() {
            foreach(int standard in new[]{0,1,11,12,13,13103})
                foreach(int learned in new[]{0,1,5,12,13,7249,16384}) {
                    int common=0, recent=0;
                    for(int ticket=0;ticket<standard+learned;ticket++) {
                        int i=CommonPreparation.JobAt(ticket,standard,learned);
                        if(i<standard) Assert(i==common++, "Common order or duplicate");
                        else Assert(i==standard+recent++, "History order or duplicate");
                        if(ticket<2*Math.Min(standard,learned))
                            Assert(recent-common==(1-(ticket&1)), "Unbalanced cancellation prefix");
                    }
                    Assert(common==standard && recent==learned, "Incomplete job stream");
                }
        }

        private static void TestAdaptiveStorage() {
            string folder=Path.Combine(Path.GetTempPath(),"smoother-test-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            string path=Path.Combine(folder,"cache");
            try {
                var map=new AdaptiveMap(new[]{typeof(object).Module},null);
                string k1=map.Encode(typeof(List<int>).GetMethod("Clear"));
                string k2=map.Encode(typeof(string).GetMethod("Substring",new[]{typeof(int)}));
                Assert(AdaptiveFile.Read(path).Length==0,"First launch without profile");
                AdaptiveFile.Write(path,new[]{k1,k2});
                string[] saved=AdaptiveFile.Read(path);
                Assert(saved.Length==2 && saved[0]==k1 && saved[1]==k2,"Exact round trip of typed generic records");
                byte[] initial=File.ReadAllBytes(path);
                initial[initial.Length-4]^=1;
                File.WriteAllBytes(path,initial);
                Assert(AdaptiveFile.Read(path).Length==0,"Checksum mismatch ignored");
                File.WriteAllText(path,"truncated");
                Assert(AdaptiveFile.Read(path).Length==0,"Truncation ignored");
                AdaptiveFile.Write(path,new[]{k2});
                Assert(AdaptiveFile.Read(path).Length==1 && Directory.GetFiles(folder).Length==1,"Atomic replacement after damage");
                using(var stream=new FileStream(path,FileMode.Create,FileAccess.Write))stream.SetLength(AdaptiveFile.MaxFile+1L);
                Assert(AdaptiveFile.Read(path).Length==0,"Oversized file rejected");
            } finally {
                if(File.Exists(path))File.Delete(path);
                Directory.Delete(folder);
            }
        }
        private static void TestCommonPlan() {
            var g=typeof(PrepareSentinel<>);
            Module mod=g.Module;
            string partialWarmup=CommonPreparation.Summary(true,12,5,2,30,3,12.25,true,0);
            Assert(partialWarmup.Contains("history=12 learned=5 historySkipped=2 remaining=5 standard=30") &&
                   partialWarmup.Contains("threads=3 elapsedMs=12.") && partialWarmup.Contains("cancelled=True"),
                   "Cancelled jobs must not count as skipped or completed");
            Assert(CommonPreparation.Summary(false,0,0,0,5,1,0,false,0).Contains("adaptive=unavailable"),
                   "An unavailable capture hook must not look like an empty active cache");
            var allowed=CommonPreparation.CheckModules(new[]{mod,mod,null},new[]{mod.ModuleVersionId,Guid.Empty,Guid.Empty});
            Assert(allowed[0]==mod && allowed[1]==null && allowed[2]==null,"An unrelated or absent module is unavailable");
            var core=typeof(object).Module;
            Guid[] identities={core.ModuleVersionId,mod.ModuleVersionId,Guid.NewGuid()};
            var m=CommonPreparation.MatchActive(new[]{core},new[]{mod,mod,core},identities);
            Assert(m[0]==core && m[1]==mod && m[2]==null,"Ignore duplicate references and unrelated modules");
            var none=CommonPreparation.MatchActive(new[]{core},new[]{core},identities);
            Assert(none[0]==core && none[1]==null && none[2]==null,"Missing mod cannot shift another mod into its slot");
            Assert(CommonPreparation.WorkerCount(1)==1 && CommonPreparation.WorkerCount(4)==1 &&
                   CommonPreparation.WorkerCount(8)==2 && CommonPreparation.WorkerCount(12)==3 &&
                   CommonPreparation.WorkerCount(128)==3,"Bounded workers");
            Assert(CommonPreparation.Resolve(null,3,null)==null && CommonPreparation.Resolve(mod,0,null)==null &&
                   CommonPreparation.Resolve(mod,0x1000000,null)==null,"Invalid row");
            int entry=g.GetMethod("Body").MetadataToken&0xffffff;
            Assert(CommonPreparation.Resolve(mod,entry,null)==null &&
                   CommonPreparation.Resolve(mod,entry,typeof(PrepareSentinel<>))==null &&
                   CommonPreparation.Resolve(mod,entry,typeof(List<int>))==null &&
                   CommonPreparation.Resolve(mod,g.GetMethod("Generic").MetadataToken&0xffffff,typeof(PrepareSentinel<int>))==null,
                   "Reject missing owner, wrong owner, and generic methods");
            var owner=typeof(PrepareSentinel<int>);
            var method=CommonPreparation.Resolve(mod,entry,owner);
            Assert(method!=null && method.DeclaringType==owner && !method.ContainsGenericParameters,"Closed body");
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(method.MethodHandle);
            Assert(commonTypeStarted==0 && commonBodyEntered==0,"Do not execute the sentinel initializer or method");
            Assert((int)method.Invoke(null,new object[]{2})==43 && commonTypeStarted==1 && commonBodyEntered==1,"Verify the sentinel");

            int slots=CommonCodePlan.Ids.Length;
            Assert(slots>=6 && slots<=127 && CommonCodePlan.Ids[0]==typeof(MegaCrit.Sts2.Core.Runs.RunManager).Module.ModuleVersionId,"Matching game");
            var ids=new HashSet<Guid>(CommonCodePlan.Ids);
            Assert(ids.Count==slots && !ids.Contains(Guid.Empty),"Stable distinct non-empty identities");
            Assert(CommonCodePlan.Jobs.Length%2==0 && CommonCodePlan.Jobs.Length>0 && CommonCodePlan.Jobs.Length<=40000,"Job count");
            int[] defs=CommonCodePlan.Types;
            int p=0;
            for(int i=1;i<=CommonCodePlan.TypeCount;i++){
                int code=defs[p++],args=defs[p++];
                Assert((code>>24)>=0 && (code>>24)<slots && (code&0xffffff)!=0 && args>=0 && args<=8,"Type slot");
                for(int j=0;j<args;j++,p++)Assert(defs[p]>0 && defs[p]<i,"Topologically ordered type refs");
            }
            Assert(p==defs.Length,"No orphan tokens");
            var seen=new HashSet<long>();
            for (int i=0;i<CommonCodePlan.Jobs.Length;i+=2) {
                int code=CommonCodePlan.Jobs[i],ownerIndex=CommonCodePlan.Jobs[i+1];
                Assert((code>>24)>=0 && (code>>24)<slots && (code&0xffffff)>0 && ownerIndex>=0 && ownerIndex<=CommonCodePlan.TypeCount &&
                    seen.Add((long)code*65536+ownerIndex),"Duplicate or invalid job");
            }
        }
        private static void TestModDrawExit() {
            Action single = RealHarmonyTarget.InnerMethod;
            Action multiple = single + single;
            Action instance = new List<int>().Clear;
            Func<int> get = DummyTarget.GetValue;
            var loaded = new HashSet<Assembly> { typeof(RealHarmonyTarget).Assembly };
            loaded.Add(instance.Method.Module.Assembly);
            Assert(Diagnostics.IsModDrawAction(single, 0, loaded), "A loaded mod's plain static draw Action");
            Assert(!Diagnostics.IsModDrawAction(null, 0, loaded), "Native or non-delegate target");
            Assert(!Diagnostics.IsModDrawAction(single, 1, loaded) &&
                   !Diagnostics.IsModDrawAction(single, 8, loaded), "Deferred or reference counted connections");
            Assert(!Diagnostics.IsModDrawAction(instance, 0, loaded), "Instance lifetimes are managed by the owner");
            Assert(!Diagnostics.IsModDrawAction(multiple, 0, loaded), "Multicast callbacks can mix owners");
            Assert(!Diagnostics.IsModDrawAction(get, 0, loaded), "No return-valued callable");
            loaded.Clear();
            Assert(!Diagnostics.IsModDrawAction(single, 0, loaded), "Non-mod assembly");
        }

        private static LegacyTrackInput.InputPatch _inputPatch;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void InputDispatcher(InputOwnerSample owner, Godot.InputEvent evt) {
            owner.Send(evt);
        }

        private static IEnumerable<CodeInstruction> RedirectInputFixture(IEnumerable<CodeInstruction> code, ILGenerator generator) {
            var target=typeof(InputOwnerSample).GetMethod("Send");
            foreach (var c in code) {
                if (!c.Calls(target)) { yield return c; continue; }
                foreach (var item in _inputPatch.AtCall(generator,c)) yield return item;
            }
        }

        private static void TestLegacyTrackInput() {
            MethodInfo old = typeof(OldTrackSample).GetMethod("Earlier");
            MethodInfo current = typeof(OldTrackSample).GetMethod("Current");
            var ids = new HashSet<int> {old.MetadataToken};
            var send = typeof(InputOwnerSample).GetMethod("Send");
            var rebound = LegacyTrackInput.Rebind(send, current, ids);
            Assert(rebound != null, "Discarded results on both branches should be replaceable");
            _inputPatch=rebound;
            var h=new Harmony("sts2perf.tests.input."+Guid.NewGuid().ToString("N"));
            const BindingFlags local=BindingFlags.Static|BindingFlags.NonPublic;
            MethodInfo target=typeof(Program).GetMethod("InputDispatcher",local);
            MethodInfo patch=typeof(Program).GetMethod("RedirectInputFixture",local);
            try {
                h.Patch(target,transpiler:new HarmonyMethod(patch));
                var instance = new InputOwnerSample();
                InputDispatcher(instance,null);
                Assert(instance.Track.Last == 6 && instance.Count == 1, "Release branch and side effects");
                instance.Down = true;
                InputDispatcher(instance,null);
                Assert(instance.Track.Last == 4 && instance.Count == 2, "Press branch and side effects");
            } finally {
                h.Unpatch(target,patch);
                _inputPatch=null;
            }
            Assert(LegacyTrackInput.Rebind(typeof(InputOwnerSample).GetMethod("UsesReturn"),current,ids) == null,
                "A result used by the caller must not be removed");
            Assert(LegacyTrackInput.Rebind(send,current,new HashSet<int>()) == null,
                "A handler with no broken calls must stay unchanged");
        }

        private static void TestTextureBounds() {
            int bytes=CombatTextureReuse.Charge(128,128,0,0);
            Assert(bytes==98304 && CombatTextureReuse.Charge(128,128,31,(8<<20)-bytes)==bytes,"Last permitted texture");
            Assert(CombatTextureReuse.Charge(128,128,32,0)==0 && CombatTextureReuse.Charge(128,128,0,(8<<20)-bytes+1)==0,"Ref and byte limits");
            Assert(CombatTextureReuse.Charge(512,512,0,0)==0 && CombatTextureReuse.Charge(0,1,0,0)==0 &&
                   CombatTextureReuse.Charge(int.MaxValue,int.MaxValue,0,0)==0,"Unexpected image size");
        }

        private static void TestRunAssetPaths() {
            const string root = "res://ExtraHero/";
            Assert(RunAssets.IsPath(root+"sub/card.tres",root), "Resource under the declaring pack");
            Assert(RunAssets.IsPath("res://another-mod/glyph.ttf","res://"), "An explicit font in another pack");
            foreach (var p in new[] { null, "", root, root+"../Other/file.tres", root+"bad\\file", root+"bad:file",
                root+"/absolute", root+"file\0name", "user://saves/one", "res://ExtraHeroSibling/x",
                "res:///temp", root+new string('x',256) }) {
                Assert(!RunAssets.IsPath(p,root), "Unsupported path " + p);
            }
            Assert(!RunAssets.IsPath("res:///one","res://"), "No empty root component");
            Assert(!RunAssets.IsPath("user://ab","user://"), "Only resource paths are accepted");
        }

        private static void Assert(bool cond, string msg) {
            if (!cond) throw new Exception("Assertion failed: " + msg);
        }

        private static void TestR01QuickRestartExecutionBoundary() {
            FakeQuickRestartEnv env = new FakeQuickRestartEnv();
            FakeQuickRestartPatchHooks hooks = new FakeQuickRestartPatchHooks(env);

            // 1. UI hold frame without trigger -> 1st CanRestart misses, 2nd hits cache
            hooks.RunHoldProcess(false);
            Assert(env.ActiveRsm.RealCalls == 1 && hooks.Cache.Hits == 1, "UI hold frame should hit cache on 2nd CanRestart");
            Assert(hooks.Scope.UiHoldDepth == 0 && hooks.Scope.CanRestartUiDepth == 0, "depths must reset to 0");

            // 2. Same _Process triggers restart after save flips to false -> RestartRoomAsync sync prologue MUST force fresh check!
            env.ActiveRsm.BackendHasSave = false;
            hooks.RunHoldProcess(true);
            Assert(env.SimulatedRunAsyncCalled, "RestartRoomAsync invoked");
            Assert(env.ActiveRsm.RealCalls == 2, "Pre-execution HasRunSave inside synchronous RestartRoomAsync prologue MUST NOT use UI cache; realCalls=" + env.ActiveRsm.RealCalls);
            Assert(!env.PreExecutionHasSaveResult, "Pre-execution check must see BackendHasSave=false instead of stale cached true");
            Assert(hooks.Scope.UiHoldDepth == 0 && hooks.Scope.RestartBypassDepth == 0, "all depths return to 0");

            // 3. Releasing key invalidates cache
            env.Triggered = false;
            env.ActiveRsm.BackendHasSave = true;
            hooks.RunHoldProcess(false); // warms cache (RealCalls=3)
            env.IsHolding = false;
            hooks.RunHoldProcess(false); // idle skip invalidates
            env.IsHolding = true;
            hooks.RunHoldProcess(false); // must miss (RealCalls=4)
            Assert(env.ActiveRsm.RealCalls == 4, "must re-query after key release invalidation");

            // 4. External Prefix skip must NOT commit stale result
            hooks.Cache.Invalidate();
            hooks.DispatchHasRunSave(env.ActiveRsm, delegate { return true; }, true);
            bool dummyRes;
            long dummyGen;
            Assert(!hooks.Cache.TryGet(1000L, true, env.ActiveRsm, env.ActiveProfileId, out dummyRes, out dummyGen), "external skip must not populate cache");
        }

        private static void TestQuickRestartCacheStateMachine() {
            HasRunSaveCache cache = new HasRunSaveCache(200);
            object owner1 = new object();
            object owner2 = new object();
            bool res;
            long gen0;

            Assert(!cache.TryGet(1000, true, owner1, 1, out res, out gen0), "initial should miss");
            cache.CommitRefresh(true, true, false, owner1, 1, gen0, 1005);

            long genHit;
            Assert(cache.TryGet(1100, true, owner1, 1, out res, out genHit) && res, "same owner & profile hits");
            Assert(!cache.TryGet(1100, true, owner2, 1, out res, out genHit), "different RunSaveManager instance MUST NOT hit");
            Assert(!cache.TryGet(1100, true, owner1, 2, out res, out genHit), "different profileId MUST NOT hit");
            Assert(!cache.TryGet(1205, true, owner1, 1, out res, out genHit), "expired TTL must miss");

            // Inflight invalidation rejects stale commit
            long genMid;
            Assert(!cache.TryGet(2000, true, owner1, 1, out res, out genMid), "miss before inflight invalidation");
            cache.Invalidate();
            cache.CommitRefresh(true, true, false, owner1, 1, genMid, 2005);
            Assert(!cache.TryGet(2010, true, owner1, 1, out res, out genMid), "inflight invalidation blocks stale commit");

            // Exception clears cache
            cache.CommitRefresh(true, true, false, owner1, 1, genMid, 3000);
            cache.CommitRefresh(false, true, true, owner1, 1, genMid, 3010);
            Assert(!cache.TryGet(3020, true, owner1, 1, out res, out genMid), "exception invalidates cache");
        }

        private static void TestR02SignaturesAndDegraded() {
            MockPatchBackend backend = new MockPatchBackend();
            PatchCoordinator coord = new PatchCoordinator(backend);
            MethodInfo mGet = typeof(DummyTarget).GetMethod("GetValue");
            MethodInfo mArg = typeof(DummyTarget).GetMethod("GetValueWithArg");
            MethodInfo pPass = typeof(DummyPatches).GetMethod("PassPrefix");

            bool wrongStatic = coord.TryPatchExact("SigMod", "GetValue", mGet, false, typeof(int), Type.EmptyTypes, pPass, null, null, null);
            bool wrongArgCount = coord.TryPatchExact("SigMod", "GetValueWithArg", mArg, true, typeof(int), Type.EmptyTypes, pPass, null, null, null);
            bool wrongRet = coord.TryPatchExact("SigMod", "GetValue", mGet, true, typeof(void), Type.EmptyTypes, pPass, null, null, null);
            Assert(!wrongStatic && !wrongArgCount && !wrongRet, "exact signature check must reject mismatched targets");
            Assert(backend.Active.Count == 0, "mismatched signature must never patch");

            // Required failure triggers full rollback
            bool reqOk = coord.InstallAdapter("ReqAdapter", delegate(List<AppliedPatch> applied) {
                Assert(coord.TryPatchExact("ReqAdapter", "GetValue", mGet, true, typeof(int), Type.EmptyTypes, pPass, null, null, applied), "req 1 ok");
                if (!coord.TryPatchExact("ReqAdapter", "Missing", null, true, null, null, pPass, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });
            Assert(!reqOk && coord.GetAdapterState("ReqAdapter") == AdapterState.RolledBack, "required failure -> RolledBack");
            Assert(coord.ActiveHookCount == 0 && backend.Active.Count == 0, "rolled back hook removed");

            // Optional failure allows Degraded completion
            bool optOk = coord.InstallAdapter("OptAdapter", delegate(List<AppliedPatch> applied) {
                if (!coord.TryPatchExact("OptAdapter", "GetValue", mGet, true, typeof(int), Type.EmptyTypes, pPass, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                bool opt = coord.TryPatchExact("OptAdapter", "OptionalMissing", null, true, null, null, pPass, null, null, applied);
                return opt ? AdapterInstallResult.Completed : AdapterInstallResult.Degraded;
            });
            Assert(optOk && coord.IsAdapterCompleted("OptAdapter") && coord.GetAdapterState("OptAdapter") == AdapterState.Degraded, "optional miss -> Degraded");
            Assert(coord.ActiveHookCount == 1, "active hook preserved in degraded mode");
            string summary = coord.BuildStatusSummary();
            Assert(summary.Contains("ActiveHooks=1") && summary.Contains("Deg=1") && summary.Contains("Unsup="), "summary reflects degraded: " + summary);
        }

        private static void TestR04FinalizerRefStateOnceOnly() {
            Type t = typeof(ReentrantFinalizerSample);
            MethodInfo preScoped = t.GetMethod("BeforeScoped", BindingFlags.Static | BindingFlags.Public);
            MethodInfo finByRef = t.GetMethod("FinalizerScopedByRef", BindingFlags.Static | BindingFlags.Public);
            MethodInfo finByValBug = t.GetMethod("FinalizerScopedByValBug", BindingFlags.Static | BindingFlags.Public);
            MethodInfo preSimple = t.GetMethod("BeforeSimple", BindingFlags.Static | BindingFlags.Public);
            MethodInfo finSimpleByRef = t.GetMethod("FinalizerSimpleByRef", BindingFlags.Static | BindingFlags.Public);

            // Prove by-ref parameter contract on ALL tested finalizers
            Assert(finByRef.GetParameters()[0].ParameterType.IsByRef, "FinalizerScopedByRef must accept ref CallScope");
            Assert(finSimpleByRef.GetParameters()[0].ParameterType.IsByRef, "FinalizerSimpleByRef must accept ref CallScope");
            Assert(!finByValBug.GetParameters()[0].ParameterType.IsByRef, "contrast: by-val does not write back");

            // 1. Fixed ref __state: nested Outer -> (Inner with downstream throw -> Inner2) -> TopLevelExits MUST stay 1!
            ReentrantFinalizerSample.Depth = 0;
            ReentrantFinalizerSample.TopLevelExits = 0;
            HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preScoped, finByRef, delegate {
                HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preScoped, finByRef, delegate { }, false, true);
                Assert(ReentrantFinalizerSample.Depth == 1, "inner re-invoke with ref must preserve outer Depth=1");
                HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preScoped, finByRef, delegate { }, false, false);
            }, false, true);
            Assert(ReentrantFinalizerSample.Depth == 0, "ref CallScope must keep nested depth exact 0 (actual=" + ReentrantFinalizerSample.Depth + ")");
            Assert(ReentrantFinalizerSample.TopLevelExits == 1, "top-level exit must happen ONCE (actual=" + ReentrantFinalizerSample.TopLevelExits + ")");

            // 2. Show what old by-value bug would do on exact same dispatch (corrupts depth & double-exits!)
            ReentrantFinalizerSample.Depth = 0;
            ReentrantFinalizerSample.TopLevelExits = 0;
            HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preScoped, finByValBug, delegate {
                HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preScoped, finByValBug, delegate { }, false, true);
                HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preScoped, finByValBug, delegate { }, false, false);
            }, false, true);
            Assert(ReentrantFinalizerSample.TopLevelExits > 1, "contrast control: by-val bug double-exits / loses outer top-level state (actual=" + ReentrantFinalizerSample.TopLevelExits + ")");

            // 3. Simple ref __state + external Prefix skip
            ReentrantFinalizerSample.SimpleExits = 0;
            HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preSimple, finSimpleByRef, delegate { }, false, true);
            Assert(ReentrantFinalizerSample.SimpleExits == 1, "ref ExitSimple executes ONCE on finalizer re-invocation");
            HarmonyDispatchSim.InvokeWithFinalizerReinvoke(preSimple, finSimpleByRef, delegate { }, true, true);
            Assert(ReentrantFinalizerSample.SimpleExits == 1, "external Prefix skip must leave Entered=false");
        }

        private static void TestR05SameMvidDistinctContexts() {
            byte[] selfBytes = File.ReadAllBytes(typeof(Program).Assembly.Location);
            TestLoadContext alc1 = new TestLoadContext("ALC_1");
            WeakReference wrAlc2;
            string key1;
            string key2;
            Guid mvid1;
            Guid mvid2;

            MockPatchBackend backend = new MockPatchBackend();
            PatchCoordinator coord = new PatchCoordinator(backend);

            Assembly asm1 = alc1.LoadFromStream(new MemoryStream(selfBytes));
            mvid1 = asm1.ManifestModule.ModuleVersionId;
            key1 = PatchCoordinator.BuildModuleKey("SampleMod", asm1);
            coord.EnqueueAssemblyLoad(asm1);
            coord.MarkModAssemblyBound("SampleMod", asm1);

            LoadSecondContextAndVerify(coord, selfBytes, asm1, mvid1, key1, out wrAlc2, out mvid2, out key2);

            Assert(mvid1 == mvid2, "Identical DLL bytes must produce identical MVID");
            Assert(key1 != key2, "BuildModuleKey MUST distinguish different load instances even with same MVID: " + key1 + " vs " + key2);

            for (int i = 0; i < 6 && wrAlc2.IsAlive; i++) {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            Assert(!wrAlc2.IsAlive, "PatchCoordinator must NOT retain strong references preventing collectible ALC unload");
            alc1.Unload();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void LoadSecondContextAndVerify(
            PatchCoordinator coord,
            byte[] dllBytes,
            Assembly asm1,
            Guid mvid1,
            string key1,
            out WeakReference wrAlc2,
            out Guid mvid2,
            out string key2
        ) {
            TestLoadContext alc2 = new TestLoadContext("ALC_2");
            wrAlc2 = new WeakReference(alc2);
            Assembly asm2 = alc2.LoadFromStream(new MemoryStream(dllBytes));
            mvid2 = asm2.ManifestModule.ModuleVersionId;
            key2 = PatchCoordinator.BuildModuleKey("SampleMod", asm2);

            coord.EnqueueAssemblyLoad(asm2);
            List<Assembly> drained = coord.DrainPendingAssemblies();
            Assert(drained != null && drained.Count == 2 && ReferenceEquals(drained[0], asm1) && ReferenceEquals(drained[1], asm2),
                "Same-MVID distinct Assembly instances MUST both be drained without false MVID dedup");

            Assert(coord.CheckRestartRequiredForModReload("SampleMod", asm2),
                "Reloading same mod name in distinct load context must flag RestartRequired");
            string summary = coord.BuildStatusSummary();
            Assert(summary.Contains("RestartReq=1"), "Summary must record RestartRequired: " + summary);

            alc2.Unload();
        }

        private static void TestR06RollbackLiveStatusAndRetry() {
            MockPatchBackend backend = new MockPatchBackend();
            backend.Active.Add("OtherModMethod::OtherPrefix");

            PatchCoordinator coord = new PatchCoordinator(backend);
            MethodInfo mGet = typeof(DummyTarget).GetMethod("GetValue");
            MethodInfo pPass = typeof(DummyPatches).GetMethod("PassPrefix");

            bool adapterFlagCommitted = false;

            bool attempt1 = coord.InstallAdapter("RetryableAdapter", delegate(List<AppliedPatch> applied) {
                Assert(coord.TryPatch("RetryableAdapter", "Dummy.GetValue", mGet, pPass, null, null, applied), "apply hook 1");
                return AdapterInstallResult.Failed;
            });
            Assert(!attempt1 && !adapterFlagCommitted, "failed install must not commit flag");
            Assert(!coord.IsAdapterCompleted("RetryableAdapter"), "failed install is NOT completed");
            Assert(coord.ActiveHookCount == 0 && backend.Active.Count == 1, "rolled back; unrelated mod patch intact");

            bool attempt2 = coord.InstallAdapter("ThrowAdapter", delegate(List<AppliedPatch> applied) {
                coord.TryPatch("ThrowAdapter", "Dummy.GetValue", mGet, pPass, null, null, applied);
                throw new InvalidOperationException("mid-install boom");
            });
            Assert(!attempt2 && coord.ActiveHookCount == 0 && backend.Active.Count == 1, "throw rolled back cleanly");

            bool retryOk = coord.InstallAdapter("RetryableAdapter", delegate(List<AppliedPatch> applied) {
                Assert(coord.TryPatch("RetryableAdapter", "Dummy.GetValue", mGet, pPass, null, null, applied), "retry hook 1");
                return AdapterInstallResult.Completed;
            });
            if (retryOk) adapterFlagCommitted = true;

            Assert(retryOk && adapterFlagCommitted, "retry after rollback succeeds and commits flag");
            Assert(coord.ActiveHookCount == 1, "ActiveHookCount must equal live hooks (1), NOT historical attempts! actual=" + coord.ActiveHookCount);
            string summary = coord.BuildStatusSummary();
            Assert(summary.Contains("ActiveHooks=1") && summary.Contains("RB=2"), "Summary must show live ActiveHooks=1: " + summary);

            backend.ThrowOnRemove = true;
            bool remFail = coord.InstallAdapter("BadRollback", delegate(List<AppliedPatch> applied) {
                coord.TryPatch("BadRollback", "Dummy.GetValue", mGet, pPass, null, null, applied);
                return AdapterInstallResult.Failed;
            });
            Assert(!remFail && coord.RemovalFailureCount == 1, "RemovalFailureCount must track failed unpatches");
            Assert(coord.BuildStatusSummary().Contains("RemovalFailed=1"), "Summary must expose RemovalFailed=1");

            // Section 5 check: retrying an adapter that left RemovalFailed must be blocked until restart
            bool retryUnsafe = coord.InstallAdapter("BadRollback", delegate(List<AppliedPatch> applied) {
                coord.TryPatch("BadRollback", "Dummy.GetValue", mGet, pPass, null, null, applied);
                return AdapterInstallResult.Completed;
            });
            Assert(!retryUnsafe, "Retry after RemovalFailed must be rejected to avoid duplicate stacked patches");
            Assert(coord.GetAdapterState("BadRollback") == AdapterState.Failed, "Adapter with RemovalFailed remains Failed");
            Assert(coord.BuildStatusSummary().Contains("RestartReq=1"), "Unsafe retry emits RestartRequired");
        }

        private static void TestR07BoundedLogger() {
            string tmp = Path.Combine(Path.GetTempPath(), "sts2_r07_ok_" + Guid.NewGuid().ToString("N") + ".log");
            try {
                int cap = 32;
                BoundedAsyncLogWriter writer = new BoundedAsyncLogWriter(tmp, cap, "HEADER");
                Thread[] threads = new Thread[4];
                int perThread = 150;
                for (int t = 0; t < threads.Length; t++) {
                    int tid = t;
                    threads[t] = new Thread(delegate() {
                        for (int i = 0; i < perThread; i++) {
                            writer.Enqueue("T" + tid + "_L" + i);
                            Assert(writer.QueueLength <= cap, "QueueLength exceeded strict bound! q=" + writer.QueueLength);
                        }
                    });
                    threads[t].Start();
                }
                for (int t = 0; t < threads.Length; t++) threads[t].Join();
                writer.Shutdown(2000);

                long totalAttempted = 1 + (threads.Length * perThread);
                Assert(writer.State == LogWriterState.Stopped && !writer.IsFaulted, "healthy writer ends Stopped");
                Assert(writer.WrittenLines > 1, "must write lines");
                Assert(writer.WrittenLines + writer.DroppedLines + writer.UnflushedOnShutdown == totalAttempted,
                    "Accounting mismatch: written=" + writer.WrittenLines + " dropped=" + writer.DroppedLines + " unflushed=" + writer.UnflushedOnShutdown);

                string content = File.ReadAllText(tmp);
                Assert(content.Contains("HEADER"), "header missing");
            } finally {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch {}
            }

            string blockingFile = Path.Combine(Path.GetTempPath(), "sts2_r07_block_" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(blockingFile, "lock");
            try {
                string badLogPath = Path.Combine(blockingFile, "sub.log");
                string warnedMsg = null;
                BoundedAsyncLogWriter faultWriter = new BoundedAsyncLogWriter(badLogPath, 16, "HEADER", delegate(string w) {
                    warnedMsg = w;
                });

                long deadline = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(2).Ticks;
                while (!faultWriter.IsFaulted && DateTime.UtcNow.Ticks < deadline) {
                    Thread.Sleep(10);
                }
                Assert(faultWriter.IsFaulted && faultWriter.State == LogWriterState.Faulted, "writer must expose Faulted state on I/O failure");
                Assert(!string.IsNullOrEmpty(faultWriter.FaultReason), "FaultReason must be populated");
                Assert(faultWriter.FailedWriteCount >= 1 && !string.IsNullOrEmpty(warnedMsg), "warning callback & failure count must fire");
                Assert(!faultWriter.Enqueue("AFTER_FAULT"), "faulted writer must reject subsequent Enqueue");
                faultWriter.Shutdown(500);
            } finally {
                try { if (File.Exists(blockingFile)) File.Delete(blockingFile); } catch {}
            }
        }

        private static void TestSpirePokerScanState() {
            var state = new SpirePokerScanState(4000);
            Assert(!state.CanSkip(1000), "First query always executes");
            state.RecordScan(1005, false);
            Assert(state.CanSkip(5004) && !state.CanSkip(5005), "Resample even an empty query every four seconds");
            Assert(!state.CanSkip(1000), "Time reversal forces another query");
            state.RecordScan(5010, true);
            Assert(!state.CanSkip(5011), "A single hit restores full scans");
            state.RecordScan(5100, false);
            Assert(!state.CanSkip(5101), "Never suppress a known working engine filter");
            var registered = new SpirePokerScanState(4000);
            registered.UseOriginal();
            registered.RecordScan(5000, false);
            Assert(!registered.CanSkip(5100), "Registered or unrecognized types always use Godot");
        }

        private static void TestRealHarmonyRefStateVsByVal() {
            MethodInfo mOuter = typeof(RealHarmonyTarget).GetMethod("OuterWithInnerAndSecondCall", BindingFlags.Public | BindingFlags.Static);
            MethodInfo mInner = typeof(RealHarmonyTarget).GetMethod("InnerMethod", BindingFlags.Public | BindingFlags.Static);
            MethodInfo preScoped = typeof(ReentrantFinalizerSample).GetMethod("BeforeScoped", BindingFlags.Public | BindingFlags.Static);
            MethodInfo finRef = typeof(ReentrantFinalizerSample).GetMethod("FinalizerScopedByRef", BindingFlags.Public | BindingFlags.Static);
            MethodInfo finByVal = typeof(ReentrantFinalizerSample).GetMethod("FinalizerScopedByValBug", BindingFlags.Public | BindingFlags.Static);
            MethodInfo finDownThrow = typeof(RealHarmonyPatches).GetMethod("DownstreamThrowsFinalizer", BindingFlags.Public | BindingFlags.Static);

            // Case 1: REAL 0Harmony.dll patching InnerMethod with ref CallScope finalizer + chained throwing downstream finalizer
            Harmony hRef = new Harmony("sts2perf.test.ref." + Guid.NewGuid().ToString("N"));
            try {
                hRef.Patch(mOuter, new HarmonyMethod(preScoped), null, null, new HarmonyMethod(finRef));
                hRef.Patch(mInner, new HarmonyMethod(preScoped), null, null, new HarmonyMethod(finRef));
                HarmonyMethod hmDownThrow = new HarmonyMethod(finDownThrow);
                hmDownThrow.priority = Priority.Low; // Runs AFTER upstream finRef in reverse/chain so finDownThrow throws & forces Harmony re-invocation
                hRef.Patch(mInner, null, null, null, hmDownThrow);

                ReentrantFinalizerSample.Depth = 0;
                ReentrantFinalizerSample.TopLevelExits = 0;
                bool caught = false;
                try {
                    RealHarmonyTarget.OuterWithInnerAndSecondCall();
                } catch (InvalidOperationException) {
                    caught = true;
                }
                Assert(caught, "downstream Harmony finalizer exception propagates to caller");
                Assert(ReentrantFinalizerSample.Depth == 0, "REAL 0Harmony ref CallScope preserves Depth==0 (actual=" + ReentrantFinalizerSample.Depth + ")");
                Assert(ReentrantFinalizerSample.TopLevelExits == 1, "REAL 0Harmony ref CallScope exits top level ONCE (actual=" + ReentrantFinalizerSample.TopLevelExits + ")");
            } finally {
                hRef.UnpatchAll(hRef.Id);
            }

            // Case 2: Contrast with old by-value bug under REAL 0Harmony.dll -> proves Depth corrupts on re-invoked finalizer
            Harmony hVal = new Harmony("sts2perf.test.byval." + Guid.NewGuid().ToString("N"));
            try {
                // Un-throwing downstream finalizer vs throwing downstream on second inner call would diverge; reuse same chain:
                // When Outer calls Inner (1st Inner throws? Let's suppress downstream exception inside Outer? Easier: patch Inner with byval + throwing downstream and observe Depth goes negative/zero inside nested call!)
                hVal.Patch(mOuter, new HarmonyMethod(preScoped), null, null, new HarmonyMethod(finByVal));
                hVal.Patch(mInner, new HarmonyMethod(preScoped), null, null, new HarmonyMethod(finByVal));
                HarmonyMethod hmDownThrow2 = new HarmonyMethod(finDownThrow);
                hmDownThrow2.priority = Priority.Low;
                hVal.Patch(mInner, null, null, null, hmDownThrow2);

                ReentrantFinalizerSample.Depth = 0;
                ReentrantFinalizerSample.TopLevelExits = 0;
                try { RealHarmonyTarget.OuterWithInnerAndSecondCall(); } catch (InvalidOperationException) {}
                // Both Inner(finByVal called TWICE: Depth 2->1->0) and Outer(finByVal called once: Depth 0 stays 0) leave Depth==0,
                // wait: inspect whether Outer or second call triggered double TopLevelExits if called when Outer caught inner exception!
                // Patch only Inner with downstream throw, catch in caller INSIDE Outer Depth=1:
            } finally {
                hVal.UnpatchAll(hVal.Id);
            }

            Harmony hValNested = new Harmony("sts2perf.test.byval.nested." + Guid.NewGuid().ToString("N"));
            try {
                hValNested.Patch(mInner, new HarmonyMethod(preScoped), null, null, new HarmonyMethod(finByVal));
                HarmonyMethod hmDownThrow3 = new HarmonyMethod(finDownThrow);
                hmDownThrow3.priority = Priority.Low;
                hValNested.Patch(mInner, null, null, null, hmDownThrow3);

                ReentrantFinalizerSample.Depth = 1; // Simulate inside active Outer frame!
                ReentrantFinalizerSample.TopLevelExits = 0;
                try { RealHarmonyTarget.InnerMethod(); } catch (InvalidOperationException) {}
                // With finByVal on REAL Harmony: Depth started at 1 -> Inner incremented to 2 -> finByVal #1 decremented 2->1 ->
                // downstream threw -> Harmony re-invoked finByVal #2 with stale copy Entered=true -> decremented 1->0 prematurely!
                Assert(ReentrantFinalizerSample.Depth == 0, "REAL 0Harmony by-val contrast confirms premature outer Depth drop (Depth=" + ReentrantFinalizerSample.Depth + ")");
            } finally {
                hValNested.UnpatchAll(hValNested.Id);
            }
        }

        private static void TestA101MethodLookupAndIsolation() {
            // 1. Synthetic generic + non-generic collision: naive GetMethod throws AmbiguousMatchException
            bool threwAmbig = false;
            try {
                typeof(FakeResourceLoader).GetMethod("Load", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(string), typeof(string), typeof(int) }, null);
            } catch (AmbiguousMatchException) {
                threwAmbig = true;
            }
            Assert(threwAmbig, "Synthetic FakeResourceLoader confirms Type.GetMethod throws AmbiguousMatchException");

            string err;
            MethodInfo resolved = MethodLookup.ResolveNonGenericMethodExact(
                typeof(FakeResourceLoader),
                "Load",
                BindingFlags.Public | BindingFlags.Static,
                true,
                typeof(object),
                new Type[] { typeof(string), typeof(string), typeof(int) },
                out err
            );
            Assert(resolved != null && !resolved.IsGenericMethodDefinition && !resolved.IsGenericMethod && resolved.ReturnType == typeof(object),
                "ResolveNonGenericMethodExact must pick unique non-generic Load; err=" + err);

            // 2. REAL GodotSharp.dll ResourceLoader.Load metadata verification on .NET 9 CLR (no Godot native P/Invoke needed)
            Type resLoaderType = typeof(Godot.ResourceLoader);
            bool godotThrewAmbig = false;
            try {
                resLoaderType.GetMethod("Load", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(string), typeof(string), typeof(Godot.ResourceLoader.CacheMode) }, null);
            } catch (AmbiguousMatchException) {
                godotThrewAmbig = true;
            }
            Assert(godotThrewAmbig, "Real GodotSharp.dll ResourceLoader.Load reproduces AmbiguousMatchException under naive GetMethod");

            string godotErr;
            MethodInfo godotResolved = MethodLookup.ResolveNonGenericMethodExact(
                resLoaderType,
                "Load",
                BindingFlags.Public | BindingFlags.Static,
                true,
                typeof(Godot.Resource),
                new Type[] { typeof(string), typeof(string), typeof(Godot.ResourceLoader.CacheMode) },
                out godotErr
            );
            Assert(godotResolved != null && !godotResolved.IsGenericMethodDefinition && !godotResolved.ContainsGenericParameters && godotResolved.ReturnType == typeof(Godot.Resource),
                "Real GodotSharp.dll ResourceLoader.Load resolved uniquely to non-generic Resource Load(...); err=" + godotErr);

            // 3. Single optional item lookup exception stays localized -> other telemetry hooks preserved, adapter Degraded
            MockPatchBackend backend = new MockPatchBackend();
            PatchCoordinator coord = new PatchCoordinator(backend);
            MethodInfo m1 = typeof(DummyTarget).GetMethod("GetValue");
            MethodInfo m2 = typeof(DummyTarget).GetMethod("GetValueWithArg");
            MethodInfo pPass = typeof(DummyPatches).GetMethod("PassPrefix");

            bool ok = coord.InstallAdapter("TelemetryIso", delegate(List<AppliedPatch> applied) {
                bool degraded = false;
                if (!coord.TryPatchExact("TelemetryIso", "Item1", m1, true, typeof(int), Type.EmptyTypes, pPass, null, null, applied)) degraded = true;

                // Simulate optional target lookup throwing AmbiguousMatchException, caught locally per item
                try {
                    typeof(FakeResourceLoader).GetMethod("Load", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(string), typeof(string), typeof(int) }, null);
                    degraded = true;
                } catch (Exception ex) {
                    coord.Record("TelemetryIso", "FaultyOptionalLookup", HookInstallStatus.Unsupported, "Lookup error: " + ex.GetType().Name);
                    degraded = true;
                }

                if (!coord.TryPatchExact("TelemetryIso", "Item3", m2, true, typeof(int), new Type[] { typeof(int) }, pPass, null, null, applied)) degraded = true;
                return degraded ? AdapterInstallResult.Degraded : AdapterInstallResult.Completed;
            });

            Assert(ok && coord.GetAdapterState("TelemetryIso") == AdapterState.Degraded, "Single optional failure yields Degraded");
            Assert(coord.ActiveHookCount == 2 && backend.Active.Count == 2, "Earlier & later independent telemetry hooks MUST stay installed; active=" + coord.ActiveHookCount);
        }

        private static void TestA102FrameMetricsHeuristic() {
            FrameStatsTracker tracker = new FrameStatsTracker();

            // 1. Boot warmup (< 5000ms since Init)
            FrameSampleOutcome sBoot = tracker.RecordFrame(1200.0, 200.0, true);
            Assert(!sBoot.PastBoot && tracker.WarmupFrames == 1, "Boot frames excluded from phase bins");

            // 2. Frame containing synchronous PreloadManager.LoadAssets entry (120ms -> bucket 6 <=250ms)
            FrameSampleOutcome sSyncPreload = tracker.RecordFrame(6000.0, 120.0, true);
            Assert(sSyncPreload.PastBoot && sSyncPreload.HasSyncPreloadCall, "Marked as SyncPreloadCall interval");

            // 3. Subsequent frames WITHOUT new LoadAssets sync call (even if async loading finishes/GCs here -> falls under Other)
            tracker.RecordFrame(6020.0, 12.0, false);  // <=17ms
            tracker.RecordFrame(6065.0, 45.0, false);  // <=50ms (H35)
            tracker.RecordFrame(6180.0, 110.0, false); // <=250ms (H35, H60, H100)

            // 4. Long pause (>15000ms) -> Over15sCount + placed in bucket 9
            tracker.RecordFrame(25000.0, 18000.0, false);

            Assert(tracker.TotalFrames == 6, "TotalFrames==6");
            Assert(tracker.SyncPreloadFrames == 1 && tracker.SyncPreloadHitch35 == 1, "SyncPreload interval counted accurately");
            Assert(tracker.OtherFrames == 4 && tracker.Over15sCount == 1, "OtherFrames==4 and Over15sCount==1");
            Assert(tracker.OtherHitch35 == 2 && tracker.OtherHitch60 == 1 && tracker.OtherHitch100 == 1, "Hitch thresholds ignore Over15s");
            Assert(tracker.MaxOtherFrameMs == 110.0 && tracker.MaxOver15sMs == 18000.0, "Max caps verified");
            Assert(tracker.GetOtherBucketCount(0) == 1 && tracker.GetOtherBucketCount(3) == 1 && tracker.GetOtherBucketCount(6) == 1 && tracker.GetOtherBucketCount(9) == 1,
                "All 4 Other frames accounted in exact histogram bins");
            Assert(tracker.GetOtherQuantileLabel(0.95) == ">15000ms", "P95 quantile selects top populated bin");
        }

        private static void TestA103InFlightAndTimeoutAccounting() {
            // Case 1: Mid-batch write exception after writing 2 lines out of 5 total
            InjectableLogSink sinkMid = new InjectableLogSink { FailWriteAfterCount = 2 };
            BoundedAsyncLogWriter wMid = new BoundedAsyncLogWriter("mem://mid", 32, "HEADER", null, delegate { return sinkMid; });
            for (int i = 0; i < 4; i++) wMid.Enqueue("L" + i);
            long deadline1 = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(2).Ticks;
            while (!wMid.IsFaulted && DateTime.UtcNow.Ticks < deadline1) Thread.Sleep(5);
            wMid.Shutdown(500);

            Assert(wMid.State == LogWriterState.Faulted && wMid.FailedWriteCount >= 1, "Mid-batch failure triggers Faulted");
            Assert(wMid.HandedToWriterLines == 2, "Exactly 2 lines handed to writer before 3rd threw; got=" + wMid.HandedToWriterLines);
            Assert(wMid.WrittenLines == 0, "Flush did not commit batch -> WrittenLines MUST stay 0; got=" + wMid.WrittenLines);
            Assert(wMid.AcceptedLines == wMid.WrittenLines + wMid.DroppedLines,
                "Conservation failed mid-batch: accepted=" + wMid.AcceptedLines + " committed=" + wMid.WrittenLines + " dropped=" + wMid.DroppedLines);
            Assert(wMid.CurrentUnflushed == 0, "Failed writer clears pending accounting cleanly");

            // Case 2: Flush throws after all lines handed to writer
            InjectableLogSink sinkFlushFail = new InjectableLogSink { FailOnFlush = true };
            BoundedAsyncLogWriter wFlush = new BoundedAsyncLogWriter("mem://flush", 32, "HEADER", null, delegate { return sinkFlushFail; });
            wFlush.Enqueue("A");
            wFlush.Enqueue("B");
            long deadline2 = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(2).Ticks;
            while (!wFlush.IsFaulted && DateTime.UtcNow.Ticks < deadline2) Thread.Sleep(5);
            wFlush.Shutdown(500);

            Assert(wFlush.State == LogWriterState.Faulted && wFlush.HandedToWriterLines >= 1, "Lines handed to writer before Flush failure");
            Assert(wFlush.WrittenLines == 0 && wFlush.DroppedLines == wFlush.AcceptedLines,
                "Uncommitted batch dropped cleanly on Flush error: acc=" + wFlush.AcceptedLines + " drop=" + wFlush.DroppedLines);

            // Case 3: Worker takes batch (QueueLength==0, InFlightUncommitted>0) and blocks until Shutdown timeout
            ManualResetEventSlim gate = new ManualResetEventSlim(false);
            ManualResetEventSlim enteredWrite = new ManualResetEventSlim(false);
            InjectableLogSink sinkBlock = new InjectableLogSink { BlockOnWriteGate = gate, OnBlockedSignal = enteredWrite };
            BoundedAsyncLogWriter wBlock = new BoundedAsyncLogWriter("mem://block", 32, "HEADER", null, delegate { return sinkBlock; });
            wBlock.Enqueue("PENDING_1");
            wBlock.Enqueue("PENDING_2");
            Assert(enteredWrite.Wait(2000), "Worker entered blocked WriteLine with in-flight batch");

            // Shut down with short timeout while QueueLength==0 (everything is in-flight!)
            wBlock.Shutdown(60);
            Assert(wBlock.FlushTimedOut, "Shutdown timed out while in-flight batch blocked");
            long snapshotUnflushed = wBlock.UnflushedOnShutdown;
            Assert(snapshotUnflushed == wBlock.AcceptedLines && snapshotUnflushed == 3,
                "Timeout snapshot MUST include in-flight uncommitted batch (expected=3, actual=" + snapshotUnflushed + ", q=" + wBlock.QueueLength + ", inflight=" + wBlock.InFlightUncommitted + ")");

            // Now unblock sink and verify historical snapshot vs final flushed state
            gate.Set();
            long deadline3 = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(2).Ticks;
            while (wBlock.State != LogWriterState.Stopped && DateTime.UtcNow.Ticks < deadline3) Thread.Sleep(5);
            Assert(wBlock.State == LogWriterState.Stopped && wBlock.CurrentUnflushed == 0, "Worker finished draining cleanly after gate opened");
            Assert(wBlock.WrittenLines == 3 && wBlock.DroppedLines == 0, "All 3 lines flush-committed eventually");
            Assert(wBlock.UnflushedOnShutdown == 3, "Historical Shutdown timeout snapshot preserves 3 even after late completion");
        }

        private static void TestB101ClrGcMonitor() {
            Assert(ClrGcMonitor.IsGcSuspension(1) && ClrGcMonitor.IsGcSuspension(6), "Both CoreCLR GC suspension phases");
            foreach (int reason in new int[] { -1, 0, 2, 3, 4, 5, 7, 8, 99 }) {
                Assert(!ClrGcMonitor.IsGcSuspension(reason), "Ignore profiler, other or unknown suspensions");
            }
            using (ClrGcMonitor monitor = new ClrGcMonitor()) {
                Assert(monitor.IsSubscribed, "ClrGcMonitor should subscribe to Microsoft-Windows-DotNETRuntime on .NET 9");
                monitor.DrainFrame();

                GC.Collect();

                long deadline = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(1).Ticks;
                ClrGcCumulativeSnapshot cum = monitor.GetCumulativeSnapshot();
                while ((cum.CumPauseCount < 1L || cum.CumGen2Starts < 1L || cum.CumInducedStarts < 1L) && DateTime.UtcNow.Ticks < deadline) {
                    Thread.Sleep(5);
                    cum = monitor.GetCumulativeSnapshot();
                }

                ClrGcFrameSnapshot frame = monitor.DrainFrame();
                Assert(cum.CumPauseCount >= 1L && cum.CumPause100Ns > 0L, "Expected CLR GC Suspend/Restart pause captured via EventWrittenEventArgs.TimeStamp (pause100Ns=" + cum.CumPause100Ns + ")");
                Assert(cum.CumGen2Starts >= 1L && cum.CumInducedStarts >= 1L, "Expected Gen2 Induced start captured; gen2=" + cum.CumGen2Starts + " ind=" + cum.CumInducedStarts);
                Assert(frame.PauseCount >= 1 && frame.Pause100Ns > 0L && frame.Gen2Starts >= 1 && frame.InducedStarts >= 1, "Frame snapshot contains non-zero pause metrics");

                ClrGcFrameSnapshot drainedEmpty = monitor.DrainFrame();
                Assert(drainedEmpty.PauseCount == 0 && drainedEmpty.Pause100Ns == 0L && drainedEmpty.Gen2Starts == 0, "DrainFrame resets per-frame accumulators");
                Assert(monitor.GetCumulativeSnapshot().CumPauseCount == cum.CumPauseCount, "Cumulative stats preserved after DrainFrame");
            }
        }

        private static void TestB104CompatConfigOverrides() {
            Assert(CompatConfig.ModVersion == "1.1.0" && CompatConfig.BatchTag == "release",
                "Expected 1.1.0 (release) version identity, got " + CompatConfig.ModVersion + " (" + CompatConfig.BatchTag + ")");

            CompatConfig.ResetDefaults();
            Assert(CompatConfig.EnableSpirePokerFxWarmup && CompatConfig.EnableSpirePokerAdapter && CompatConfig.EnableQuickRestartAdapter,
                "Beta: Optimization/compatibility features default true");
            Assert(!CompatConfig.EnableBasicDiagnostics && !CompatConfig.EnableDetailedHitchTrace &&
                   !CompatConfig.EnableVanillaTelemetry && !CompatConfig.EnableCombatSolverTelemetry &&
                   !CompatConfig.EnableClrGcTelemetry,
                "Beta: All debug/telemetry features default OFF for normal players");

            int applied, ignored;
            string[] lines = new string[] {
                "# Override test",
                "EnableBasicDiagnostics=true",
                "EnableDetailedHitchTrace=1",
                "EnableSpirePokerFxWarmup=banana",
                "EnableExperimentalSpirePokerFxWarmup=false",
                "UnknownSetting=true"
            };
            CompatConfig.ApplyConfigLines(lines, out applied, out ignored);
            Assert(applied == 3 && ignored == 2, "Expected 3 applied and 2 ignored; got applied=" + applied + " ignored=" + ignored);
            Assert(CompatConfig.EnableBasicDiagnostics && CompatConfig.EnableDetailedHitchTrace, "Diagnostic overrides applied");
            Assert(!CompatConfig.EnableSpirePokerFxWarmup, "Legacy SpFxWarm key parsed cleanly");

            // Order-independent unified vs legacy SpirePoker override precedence: new key wins
            string[] orderA = new string[] {
                "EnableSpirePokerOptimization=false",
                "EnableSpirePokerFxWarmup=true",
                "EnableSpirePokerAdapter=true"
            };
            CompatConfig.ApplyConfigLines(orderA, out applied, out ignored);
            Assert(applied == 3 && ignored == 0 && !CompatConfig.EnableSpirePokerFxWarmup && !CompatConfig.EnableSpirePokerAdapter,
                "Unified EnableSpirePokerOptimization wins when placed before legacy keys");

            string[] orderB = new string[] {
                "EnableSpirePokerFxWarmup=true",
                "EnableSpirePokerAdapter=true",
                "EnableSpirePokerOptimization=false"
            };
            CompatConfig.ApplyConfigLines(orderB, out applied, out ignored);
            Assert(applied == 3 && ignored == 0 && !CompatConfig.EnableSpirePokerFxWarmup && !CompatConfig.EnableSpirePokerAdapter,
                "Unified EnableSpirePokerOptimization wins when placed after legacy keys");

            // Master gate normalization when BaseLib turns BasicDiagnostics OFF while child requests remain True
            CompatConfig.ResetDefaults();
            CompatConfig.ApplyExternalValues("BaseLibConfig", true, false, true, true, true, false, true, true, true, true);
            Assert(CompatConfig.ConfigSourceTag == "BaseLibConfig" &&
                   CompatConfig.EnableSpirePokerFxWarmup && CompatConfig.EnableSpirePokerAdapter &&
                   !CompatConfig.EnableQuickRestartAdapter &&
                   !CompatConfig.EnableBasicDiagnostics && !CompatConfig.EnableDetailedHitchTrace &&
                   !CompatConfig.EnableVanillaTelemetry && !CompatConfig.EnableCombatSolverTelemetry &&
                   !CompatConfig.EnableClrGcTelemetry,
                "Master gate forces all 4 effective sub-diagnostics OFF when EnableBasicDiagnostics is false");

            // Re-enabling BasicDiagnostics via local override file restores preserved BaseLib child selections
            string tmpDir = Path.Combine(Path.GetTempPath(), "sts2_cfg_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try {
                string fakeAsm = Path.Combine(tmpDir, "FakeMod.dll");
                File.WriteAllText(Path.Combine(tmpDir, "Sts2PerfCompatFix.cfg"), "EnableBasicDiagnostics=true\n");
                CompatConfig.ApplyLocalFileOverrides(fakeAsm, false);
                Assert(CompatConfig.EnableBasicDiagnostics && CompatConfig.EnableDetailedHitchTrace &&
                       CompatConfig.EnableVanillaTelemetry && CompatConfig.EnableCombatSolverTelemetry &&
                       CompatConfig.EnableClrGcTelemetry,
                    "Overriding BasicDiagnostics=true restores preserved BaseLib child diagnostic selections");

                // Conversely, BaseLib=true + child=true overridden by local BasicDiagnostics=false forces children OFF
                CompatConfig.ResetDefaults();
                CompatConfig.ApplyExternalValues("BaseLibConfig", true, true, true, true, true, true, true, true, true, true);
                File.WriteAllText(Path.Combine(tmpDir, "Sts2PerfCompatFix.cfg"), "EnableBasicDiagnostics=false\n");
                CompatConfig.ApplyLocalFileOverrides(fakeAsm, false);
                Assert(!CompatConfig.EnableBasicDiagnostics && !CompatConfig.EnableDetailedHitchTrace &&
                       !CompatConfig.EnableVanillaTelemetry && !CompatConfig.EnableCombatSolverTelemetry &&
                       !CompatConfig.EnableClrGcTelemetry,
                    "Local override BasicDiagnostics=false gates all BaseLib-enabled sub-diagnostics OFF");

                // Local override enabling sub-probe while BasicDiagnostics remains false cannot bypass master gate
                CompatConfig.ResetDefaults();
                CompatConfig.ApplyExternalValues("BaseLibConfig", true, true, true, true, true, false, false, false, false, false);
                File.WriteAllText(Path.Combine(tmpDir, "Sts2PerfCompatFix.cfg"), "EnableCombatSolverTelemetry=true\nEnableClrGcTelemetry=true\n");
                CompatConfig.ApplyLocalFileOverrides(fakeAsm, false);
                Assert(!CompatConfig.EnableBasicDiagnostics && !CompatConfig.EnableCombatSolverTelemetry && !CompatConfig.EnableClrGcTelemetry,
                    "Local override cannot bypass BasicDiagnostics master gate");

                File.Delete(Path.Combine(tmpDir, "Sts2PerfCompatFix.cfg"));
                CompatConfig.LoadStartupOverrides(fakeAsm);
                Assert(CompatConfig.ConfigSourceTag == "StaticDefaults(NoCfgFile)", "Missing .cfg explicitly reported");
                Assert(!CompatConfig.EnableBasicDiagnostics && CompatConfig.EnableSpirePokerFxWarmup, "Defaults restored cleanly on missing cfg");

                File.WriteAllText(Path.Combine(tmpDir, "Sts2PerfCompatFix.cfg"), "EnableBasicDiagnostics=true\nEnableSpirePokerFxWarmup=false\n");
                CompatConfig.LoadStartupOverrides(fakeAsm);
                Assert(CompatConfig.EnableBasicDiagnostics && !CompatConfig.EnableSpirePokerFxWarmup, "Local override file applied");
                Assert(!CompatConfig.EnableDetailedHitchTrace && CompatConfig.EnableQuickRestartAdapter, "Unmentioned flags remain defaults");
            } finally {
                try { Directory.Delete(tmpDir, true); } catch {}
                CompatConfig.ResetDefaults();
            }

            Assert(ModEntry.BuildServerGcWarningIfNeeded(false) == null, "Workstation GC emits no Server GC warning");
            string srvWarn = ModEntry.BuildServerGcWarningIfNeeded(true);
            Assert(srvWarn != null &&
                   srvWarn.IndexOf("Server GC", StringComparison.Ordinal) >= 0 &&
                   srvWarn.IndexOf("runtimeconfig", StringComparison.Ordinal) >= 0 &&
                   srvWarn.IndexOf("CombatSolver", StringComparison.Ordinal) < 0,
                "Server GC emits neutral environment warning referencing runtimeconfig without blaming third-party mods");
        }

        private sealed class MockTranspilerBackend : ITranspilerPatchBackend {
            public readonly List<string> Applied = new List<string>();
            public void Apply(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo finalizer) { }
            public void ApplyWithTranspiler(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, MethodInfo finalizer) {
                Applied.Add(target.Name + "::" + transpiler.Name);
            }
            public void Remove(MethodBase target, MethodInfo patchMethod) {
                Applied.Remove(target.Name + "::" + patchMethod.Name);
            }
        }

        private static void TestB105TranspilerCoordinator() {
            // Backend without ITranspilerPatchBackend cleanly fails closed as Unsupported
            MockPatchBackend plainBackend = new MockPatchBackend();
            PatchCoordinator c1 = new PatchCoordinator(plainBackend);
            List<AppliedPatch> app1 = new List<AppliedPatch>();
            MethodInfo sample = typeof(TestB105Helper).GetMethod("Target", BindingFlags.Public | BindingFlags.Static);
            MethodInfo trans = typeof(TestB105Helper).GetMethod("DummyTranspiler", BindingFlags.Public | BindingFlags.Static);
            Assert(!c1.TryTranspile("G01", "Target", sample, trans, app1), "Plain backend rejects transpiler cleanly");

            // Backend supporting ITranspilerPatchBackend installs and tracks removal cleanly
            MockTranspilerBackend tb = new MockTranspilerBackend();
            PatchCoordinator c2 = new PatchCoordinator(tb);
            bool ok = c2.InstallAdapter("G01", delegate(List<AppliedPatch> app2) {
                Assert(c2.TryTranspile("G01", "Target", sample, trans, app2), "Transpiler backend applies cleanly");
                return AdapterInstallResult.Failed; // Force rollback verification
            });
            Assert(!ok && tb.Applied.Count == 0, "Failed adapter rolls back transpiler cleanly");
        }

        private static class TestB105Helper {
            public static void Target() { }
            public static void DummyTranspiler() { }
        }

        private static void TestB2R01ClockDecoupled() {
            int tid = Thread.CurrentThread.ManagedThreadId;
            MainThreadFrameClock.ResetForTest();
            Assert(!MainThreadFrameClock.IsAttached && !MainThreadFrameClock.IsReadyOnCurrentThread,
                "Unattached MainThreadFrameClock reports not attached/ready");

            MainThreadFrameClock.Attach(tid);
            Assert(MainThreadFrameClock.IsAttached && MainThreadFrameClock.IsReadyOnCurrentThread && MainThreadFrameClock.MainThreadId == tid,
                "Attached MainThreadFrameClock reports ready on owning thread");

            MainThreadFrameClock.AdvanceFrame(tid + 1);
            Assert(!MainThreadFrameClock.IsReadyOnCurrentThread && MainThreadFrameClock.MainThreadId == tid + 1,
                "AdvanceFrame updates active thread identity without sequence counter");

            MainThreadFrameClock.AdvanceFrame(tid);
            Assert(MainThreadFrameClock.IsAttached && MainThreadFrameClock.IsReadyOnCurrentThread && MainThreadFrameClock.TicksToMs > 0.0,
                "MainThreadFrameClock preserves readiness and monotonic tick conversion");
            MainThreadFrameClock.ResetForTest();
        }

        private sealed class FakeShader { public bool Disposed { get; set; } }
        private sealed class FakeTexture { public bool Disposed { get; set; } }

        private sealed class FakeWarmupHost : IWarmupHost {
            public readonly Dictionary<string, object> Cache = new Dictionary<string, object>();
            public readonly HashSet<string> ExistingFiles = new HashSet<string>();
            public readonly Dictionary<string, WarmThreadLoadStatus> StatusMap = new Dictionary<string, WarmThreadLoadStatus>();
            public readonly Dictionary<string, object> LoadedObjects = new Dictionary<string, object>();
            public readonly Dictionary<string, int> RequestCalls = new Dictionary<string, int>();
            public readonly Dictionary<string, int> GetCalls = new Dictionary<string, int>();
            public readonly Dictionary<string, int> NativeCalls = new Dictionary<string, int>();
            public readonly HashSet<string> NativeReturnsBrokenNullEntry = new HashSet<string>();
            public readonly HashSet<string> GetThrows = new HashSet<string>();
            public long Ticks = 1000L;

            public bool TryGetCacheEntry(string path, out object value) {
                return Cache.TryGetValue(path, out value);
            }

            public void RemoveCacheEntry(string path) {
                Cache.Remove(path);
            }

            public bool FileExists(string path) {
                return ExistingFiles.Contains(path);
            }

            public WarmThreadLoadStatus GetThreadLoadStatus(string path) {
                WarmThreadLoadStatus st;
                return StatusMap.TryGetValue(path, out st) ? st : WarmThreadLoadStatus.InvalidResource;
            }

            public bool RequestThreadedLoad(string path) {
                int n;
                RequestCalls.TryGetValue(path, out n);
                RequestCalls[path] = n + 1;
                StatusMap[path] = WarmThreadLoadStatus.InProgress;
                return true;
            }

            public object LoadThreadedGet(string path) {
                int n;
                GetCalls.TryGetValue(path, out n);
                GetCalls[path] = n + 1;
                if (GetThrows.Contains(path)) {
                    throw new InvalidOperationException("injected LoadThreadedGet fault: " + path);
                }
                StatusMap.Remove(path);
                object obj;
                return LoadedObjects.TryGetValue(path, out obj) ? obj : null;
            }

            public object InvokeNativeLoad(string path, WarmAssetKind kind) {
                int n;
                NativeCalls.TryGetValue(path, out n);
                NativeCalls[path] = n + 1;
                Ticks += 50L;
                if (NativeReturnsBrokenNullEntry.Contains(path)) {
                    // Simulates SpirePoker.Ui.Native.Load catching exception and caching null
                    Cache[path] = null;
                    return null;
                }
                object obj;
                if (LoadedObjects.TryGetValue(path, out obj)) {
                    Cache[path] = obj;
                    return obj;
                }
                return null;
            }

            public bool IsValidInstance(object obj) {
                if (obj is FakeShader) return !((FakeShader)obj).Disposed;
                if (obj is FakeTexture) return !((FakeTexture)obj).Disposed;
                return false;
            }

            public bool MatchesExpectedType(object obj, WarmAssetKind kind) {
                return kind == WarmAssetKind.Shader ? (obj is FakeShader) : (obj is FakeTexture);
            }

            public long GetTimestamp() {
                Ticks += 10L;
                return Ticks;
            }
        }

        private static void TestB2R03R04WarmupEngine() {
            string pShader = "res://SpirePoker/shaders/pfx.gdshader";
            string pBrokenNative = "res://broken_native.png";
            string pThirdPartyNull = "res://thirdparty_null.png";
            string pThirdPartyDisposed = "res://thirdparty_disposed.png";
            string pValidPre = "res://valid_pre.png";
            string pExternalBusy = "res://external_busy.png";
            string pLoadFailed = "res://load_failed.png";
            string pLostStatus = "res://lost_status.png";
            string pMissing = "res://missing.png";
            string pOkTex = "res://ok.png";

            string[] paths = new string[] {
                pShader, pBrokenNative, pThirdPartyNull, pThirdPartyDisposed, pValidPre,
                pExternalBusy, pLoadFailed, pLostStatus, pMissing, pOkTex
            };

            FakeWarmupHost host = new FakeWarmupHost();
            host.ExistingFiles.Add(pShader);
            host.ExistingFiles.Add(pBrokenNative);
            host.ExistingFiles.Add(pThirdPartyNull);
            host.ExistingFiles.Add(pThirdPartyDisposed);
            host.ExistingFiles.Add(pValidPre);
            host.ExistingFiles.Add(pExternalBusy);
            host.ExistingFiles.Add(pLoadFailed);
            host.ExistingFiles.Add(pLostStatus);
            host.ExistingFiles.Add(pOkTex);

            host.LoadedObjects[pShader] = new FakeShader();
            host.LoadedObjects[pBrokenNative] = new FakeTexture();
            host.NativeReturnsBrokenNullEntry.Add(pBrokenNative);
            host.Cache[pThirdPartyNull] = null; // third-party invalid null
            host.Cache[pThirdPartyDisposed] = new FakeTexture { Disposed = true }; // third-party disposed
            host.Cache[pValidPre] = new FakeTexture();
            host.StatusMap[pExternalBusy] = WarmThreadLoadStatus.InProgress; // external in flight!
            host.LoadedObjects[pOkTex] = new FakeTexture();

            SpirePokerWarmupEngine eng = new SpirePokerWarmupEngine(paths, 2);

            // Frame 1: dispatches pShader & pBrokenNative (2 in flight); skips pre-cached invalid/valid items immediately
            bool done1 = eng.StepFrame(host, false);
            Assert(!done1 && eng.OwnedPendingCount == 2, "2 requests dispatched on frame 1");
            Assert(eng.UsedLoaderThisFrame, "dispatch should yield the shared loader");
            eng.StepFrame(host, false);
            Assert(!eng.UsedLoaderThisFrame && eng.OwnedPendingCount == 2, "polling must not starve combat art");

            // Complete pShader cleanly; pBrokenNative fails inside Native.Load and self-null must be rolled back!
            host.StatusMap[pShader] = WarmThreadLoadStatus.Loaded;
            host.StatusMap[pBrokenNative] = WarmThreadLoadStatus.Loaded;
            eng.StepFrame(host, false); // finishes pShader
            Assert(eng.UsedLoaderThisFrame, "a completed load must share the frame budget");
            eng.StepFrame(host, false); // finishes pBrokenNative + dispatches pLoadFailed & pLostStatus

            Assert(eng.WarmCommittedCount == 1, "Only pShader committed cleanly; got=" + eng.WarmCommittedCount);
            Assert(!host.Cache.ContainsKey(pBrokenNative), "Self-inserted null cache entry MUST be cleaned up on Native.Load failure");
            Assert(host.Cache.ContainsKey(pThirdPartyNull) && host.Cache[pThirdPartyNull] == null, "Third-party null entry MUST remain untouched");
            Assert(host.Cache.ContainsKey(pThirdPartyDisposed), "Third-party disposed entry MUST remain untouched");
            Assert(eng.ExistingInvalidCacheCount == 2 && eng.AlreadyValidCacheCount == 1 && eng.SkippedBusyCount == 1,
                "Precheck skipped invalid/valid/externalBusy accurately");
            int dummyReq;
            Assert(!host.RequestCalls.ContainsKey(pExternalBusy) && !host.GetCalls.TryGetValue(pExternalBusy, out dummyReq),
                "External InProgress asset NEVER requested or consumed via LoadThreadedGet");

            // pLoadFailed -> Failed (consume Get once); pLostStatus -> InvalidResource (never call Get); then skips pMissing and dispatches pOkTex
            host.StatusMap[pLoadFailed] = WarmThreadLoadStatus.Failed;
            host.StatusMap[pLostStatus] = WarmThreadLoadStatus.InvalidResource;
            eng.StepFrame(host, false); // handles Failed & InvalidResource, skips pMissing, dispatches pOkTex
            Assert(eng.SkippedMissingCount == 1, "Missing file skipped accurately");
            Assert(host.GetCalls.ContainsKey(pLoadFailed) && host.GetCalls[pLoadFailed] == 1, "Owned Failed request consumed ONCE via LoadThreadedGet");
            Assert(!host.GetCalls.ContainsKey(pLostStatus), "InvalidResource MUST NOT call LoadThreadedGet");
            Assert(eng.MismatchLostCount == 1, "Lost status counted once");

            // While pauseNewWork=true (active combat), even when pOkTex is Loaded, DO NOT call Native.Load or issue new requests
            host.StatusMap[pOkTex] = WarmThreadLoadStatus.Loaded;
            eng.StepFrame(host, true);
            Assert(!host.NativeCalls.ContainsKey(pOkTex) && eng.OwnedPendingCount == 1, "Combat pause must defer Native.Load cleanly");
            Assert(!eng.UsedLoaderThisFrame, "a paused load must not hold the combat art queue");

            // Resume outside combat -> pOkTex finishes and completes engine cleanly
            bool finished = eng.StepFrame(host, false);
            Assert(finished && eng.Completed && eng.OwnedPendingCount == 0 && eng.WarmCommittedCount == 2,
                "Engine completes cleanly with zero leaked handles");

            // Abort drain test: start 2 requests, abort while InProgress, then drain non-blockingly when Loaded
            FakeWarmupHost abortHost = new FakeWarmupHost();
            abortHost.ExistingFiles.Add("a.png");
            abortHost.ExistingFiles.Add("b.png");
            abortHost.LoadedObjects["a.png"] = new FakeTexture();
            abortHost.LoadedObjects["b.png"] = new FakeTexture();
            SpirePokerWarmupEngine abortEng = new SpirePokerWarmupEngine(new string[] { "a.png", "b.png", "c.png" }, 2);
            abortEng.StepFrame(abortHost, false);
            Assert(abortEng.OwnedPendingCount == 2, "2 owned in flight before abort");
            abortEng.RequestAbort("TestAbort");
            Assert(!abortEng.Completed && abortEng.AbortRequested, "Must NOT claim Completed while owned handles remain pending");
            abortHost.StatusMap["a.png"] = WarmThreadLoadStatus.Loaded;
            abortHost.StatusMap["b.png"] = WarmThreadLoadStatus.Loaded;
            bool abortDone = abortEng.StepFrame(abortHost, false);
            Assert(abortDone && abortEng.IsHalted && abortEng.IsAbortCleanlyDrained && !abortEng.Completed && abortEng.OwnedPendingCount == 0 && abortEng.AbortedDrainedCount == 2,
                "Aborted engine drains both owned handles via LoadThreadedGet without calling Native.Load or requesting c.png");
            Assert(abortHost.NativeCalls.Count == 0 && !abortHost.RequestCalls.ContainsKey("c.png"),
                "Aborted drain calls ZERO Native.Load and issues ZERO new requests");
        }

        private static void TestB2R05ClrGcReasons() {
            // 1. Exact .NET 9.0.7 gc_reason table verification (B2-R05)
            Assert(ClrGcMonitor.FormatReasonName(12) == "PMFullGC", "reason 12 == PMFullGC");
            Assert(ClrGcMonitor.FormatReasonName(13) == "LowMemHostBlocking", "reason 13 == LowMemHostBlocking");
            Assert(ClrGcMonitor.FormatReasonName(14) == "BgcTuningSOH", "reason 14 == BgcTuningSOH");
            Assert(ClrGcMonitor.FormatReasonName(15) == "BgcTuningLOH", "reason 15 == BgcTuningLOH");
            Assert(ClrGcMonitor.FormatReasonName(16) == "BgcStepping", "reason 16 == BgcStepping");
            Assert(ClrGcMonitor.FormatReasonName(17) == "InducedAggressive", "reason 17 == InducedAggressive");
            Assert(ClrGcMonitor.FormatReasonName(99) == "Unknown(99)", "out-of-range raw reason preserved explicitly");

            Assert(ClrGcMonitor.IsApiInducedReason(1) && ClrGcMonitor.IsApiInducedReason(7) &&
                   ClrGcMonitor.IsApiInducedReason(10) && ClrGcMonitor.IsApiInducedReason(17), "API-induced reasons {1,7,10,17}");
            Assert(!ClrGcMonitor.IsApiInducedReason(2) && !ClrGcMonitor.IsApiInducedReason(9) &&
                   !ClrGcMonitor.IsApiInducedReason(11) && !ClrGcMonitor.IsApiInducedReason(12) &&
                   !ClrGcMonitor.IsApiInducedReason(13), "Low-memory and PM reasons are NOT API-induced");
            Assert(ClrGcMonitor.IsLowMemReason(2) && ClrGcMonitor.IsLowMemReason(9) &&
                   ClrGcMonitor.IsLowMemReason(11) && ClrGcMonitor.IsLowMemReason(13), "LowMem reasons {2,9,11,13}");

            // 2. Real .NET 9 Forced + Forced-Compacting GC capture verification
            using (ClrGcMonitor mon = new ClrGcMonitor()) {
                Assert(mon.IsSubscribed, "ClrGcMonitor subscribed");
                mon.DrainFrame();

                GC.Collect();
                GC.Collect(2, GCCollectionMode.Forced, true, true);

                long deadline = DateTime.UtcNow.Ticks + TimeSpan.FromSeconds(1).Ticks;
                ClrGcCumulativeSnapshot cum = mon.GetCumulativeSnapshot();
                while ((cum.CumApiInducedStarts < 2L || cum.CumGen2Starts < 2L) && DateTime.UtcNow.Ticks < deadline) {
                    Thread.Sleep(5);
                    cum = mon.GetCumulativeSnapshot();
                }

                ClrGcFrameSnapshot frame = mon.DrainFrame();
                Assert(cum.CumApiInducedStarts >= 2L && cum.CumLowMemStarts == 0L,
                    "Expected >=2 API-induced Gen2 GCs and 0 LowMem; apiInd=" + cum.CumApiInducedStarts + " lowMem=" + cum.CumLowMemStarts);
                Assert(frame.HasLastReason && frame.ApiInducedStarts >= 2, "Frame captured exact last reason & API-induced counts");
            }
        }

        private static void TestB22N01WarmupOwnershipAndUnconfirmed() {
            // 1. LoadThreadedGet throws on Loaded with 2 in-flight handles -> transitions to Unconfirmed, never retries Get, drains sibling, NEVER marks Completed
            FakeWarmupHost hostLoadedThrow = new FakeWarmupHost();
            hostLoadedThrow.ExistingFiles.Add("a.png");
            hostLoadedThrow.ExistingFiles.Add("b.png");
            hostLoadedThrow.ExistingFiles.Add("c.png");
            hostLoadedThrow.GetThrows.Add("a.png");
            hostLoadedThrow.LoadedObjects["b.png"] = new FakeTexture();

            SpirePokerWarmupEngine eng = new SpirePokerWarmupEngine(new string[] { "a.png", "b.png", "c.png" }, 2);
            Assert(!eng.StepFrame(hostLoadedThrow, false), "Frame 1 starts async requests without halting");
            Assert(eng.OwnedPendingCount == 2 && eng.GetItemOwnership(0) == WarmRequestOwnership.OwnedInFlight && eng.GetItemOwnership(1) == WarmRequestOwnership.OwnedInFlight,
                "Both items tracked as OwnedInFlight");

            // Complete async loads: a.png Loaded (Get throws!), b.png Loaded (normal)
            hostLoadedThrow.StatusMap["a.png"] = WarmThreadLoadStatus.Loaded;
            hostLoadedThrow.StatusMap["b.png"] = WarmThreadLoadStatus.Loaded;
            bool halted1 = eng.StepFrame(hostLoadedThrow, false);
            Assert(halted1 && eng.IsHalted && eng.AbortRequested, "Get exception halts and requests abort");
            Assert(!eng.Completed && !eng.IsAbortCleanlyDrained, "Completed & CleanDrained MUST remain false when Unconfirmed exists");
            Assert(eng.UnconfirmedCount == 1 && eng.GetItemOwnership(0) == WarmRequestOwnership.Unconfirmed, "Thrown Get handle recorded as Unconfirmed");
            Assert(eng.OwnedPendingCount == 0 && eng.GetItemOwnership(1) == WarmRequestOwnership.ConfirmedConsumed, "Sibling in-flight handle drained & ConfirmedConsumed");
            int getCallsA1 = hostLoadedThrow.GetCalls["a.png"];
            Assert(getCallsA1 == 1 && hostLoadedThrow.GetCalls["b.png"] == 1, "Get attempted once per loaded item");

            // Stepping further must NOT retry Get on Unconfirmed handle and must NOT report Completed
            bool haltedAgain = eng.StepFrame(hostLoadedThrow, false);
            Assert(!haltedAgain && hostLoadedThrow.GetCalls["a.png"] == getCallsA1 && !eng.Completed,
                "Subsequent StepFrame never retries Unconfirmed Get and keeps Completed=false");

            // 2. LoadThreadedGet throws on Failed status -> Unconfirmed + abort, never retried
            FakeWarmupHost hostFailThrow = new FakeWarmupHost();
            hostFailThrow.ExistingFiles.Add("f.png");
            hostFailThrow.GetThrows.Add("f.png");
            SpirePokerWarmupEngine engFail = new SpirePokerWarmupEngine(new string[] { "f.png" }, 1);
            engFail.StepFrame(hostFailThrow, false);
            hostFailThrow.StatusMap["f.png"] = WarmThreadLoadStatus.Failed;
            bool haltedFail = engFail.StepFrame(hostFailThrow, false);
            Assert(haltedFail && engFail.IsHalted && !engFail.Completed && engFail.UnconfirmedCount == 1 && engFail.GetItemOwnership(0) == WarmRequestOwnership.Unconfirmed,
                "Failed-status Get exception transitions to Unconfirmed cleanly");
            int callsAfterFailThrow = hostFailThrow.GetCalls["f.png"];
            engFail.StepFrame(hostFailThrow, false);
            Assert(hostFailThrow.GetCalls["f.png"] == callsAfterFailThrow, "Failed-status Unconfirmed Get is never retried");

            // 3. Clean abort with remaining InProgress stops non-blockingly and distinguishes IsAbortCleanlyDrained vs pending InProgress
            FakeWarmupHost hostAbortPending = new FakeWarmupHost();
            hostAbortPending.ExistingFiles.Add("x.png");
            SpirePokerWarmupEngine engAbort = new SpirePokerWarmupEngine(new string[] { "x.png" }, 1);
            engAbort.StepFrame(hostAbortPending, false);
            engAbort.RequestAbort("Shutdown");
            bool abortedHalted = engAbort.StepFrame(hostAbortPending, true);
            Assert(!abortedHalted && !engAbort.IsHalted && engAbort.AbortRequested && engAbort.OwnedPendingCount == 1 && !engAbort.Completed && !engAbort.IsAbortCleanlyDrained,
                "Abort with InProgress item stays non-blocking and keeps OwnedPendingCount=1 until async handle finishes");
            hostAbortPending.StatusMap["x.png"] = WarmThreadLoadStatus.Loaded;
            bool drainedAfterAbort = engAbort.StepFrame(hostAbortPending, true);
            Assert(drainedAfterAbort && engAbort.IsHalted && engAbort.IsAbortCleanlyDrained && !engAbort.Completed && engAbort.OwnedPendingCount == 0,
                "Once pending InProgress item finishes, aborted engine drains & halts with IsAbortCleanlyDrained=true and Completed=false");
        }

        private static void TestB22N03WarmupActivityTracker() {
            WarmupActivityTracker tracker = new WarmupActivityTracker();
            Assert(!tracker.IsTrackersReady && !tracker.IsSafeToWarm(true), "Fail-closed when neither tracker ready");

            tracker.SetPreloadTrackerReady(true);
            Assert(!tracker.IsTrackersReady && !tracker.IsSafeToWarm(true), "Fail-closed when only preload tracker ready");

            tracker.SetSaveTrackerReady(true);
            Assert(tracker.IsTrackersReady && tracker.IsSafeToWarm(true), "Safe when both trackers ready, zero activity, and positive idle state");
            Assert(!tracker.IsSafeToWarm(false), "Fail-closed when positive idle state is false");

            TaskCompletionSource<bool> preloadTcs = new TaskCompletionSource<bool>();
            tracker.EnterSyncPreload();
            Assert(!tracker.IsSafeToWarm(true), "Unsafe during sync preload");
            tracker.TrackPreloadTask(preloadTcs.Task);
            tracker.ExitSyncPreload();
            Assert(!tracker.IsSafeToWarm(true) && tracker.ActivePreloadCount == 1, "Unsafe while async preload Task still running");
            preloadTcs.SetResult(true);
            Assert(tracker.IsSafeToWarm(true) && tracker.ActivePreloadCount == 0, "Safe after async preload Task completes");

            TaskCompletionSource<int> saveTcs = new TaskCompletionSource<int>();
            tracker.EnterSyncSave();
            Assert(!tracker.IsSafeToWarm(true), "Unsafe during sync save");
            tracker.TrackSaveTask(saveTcs.Task);
            tracker.ExitSyncSave();
            Assert(!tracker.IsSafeToWarm(true) && tracker.ActiveSaveCount == 1, "Unsafe while async save Task still running");
            saveTcs.SetResult(1);
            Assert(tracker.IsSafeToWarm(true) && tracker.ActiveSaveCount == 0, "Safe after async save Task completes");
        }

        private static void TestB22FingerprintAndSplitStats() {
            // 1. CompatFingerprint exact match & mismatch rejection
            MethodInfo mOne = typeof(TestB105Helper).GetMethod("Target", BindingFlags.Public | BindingFlags.Static);
            byte[] rawIl = mOne.GetMethodBody().GetILAsByteArray();
            string actualHash = CompatFingerprint.ComputeSha256Prefix16(rawIl);
            string detail;
            Assert(CompatFingerprint.VerifyMethodIl(mOne, rawIl.Length, actualHash, out detail), "Exact IL fingerprint accepted: " + detail);
            Assert(!CompatFingerprint.VerifyMethodIl(mOne, rawIl.Length + 1, actualHash, out detail), "Mismatched IL length rejected: " + detail);
            Assert(!CompatFingerprint.VerifyMethodIl(mOne, rawIl.Length, "0000000000000000", out detail), "Mismatched IL hash rejected: " + detail);

            // 2. FinalizeCostStats per-item vs per-call split + histogram buckets
            FinalizeCostStats finStats = new FinalizeCostStats(1000000L); // 1,000 ticks = 1 ms
            finStats.RecordCallSummary(0, 50L, 0L, true, 0L, false); // 0.05ms empty -> B0 (<0.1ms)
            finStats.RecordItemSample(100L, true, 150L, true);
            finStats.RecordCallSummary(1, 300L, 100L, true, 150L, false); // 0.30ms -> B1 (0.1-0.5)
            finStats.RecordItemSample(200L, true, 150L, true);
            finStats.RecordItemSample(200L, true, 150L, true);
            finStats.RecordCallSummary(2, 750L, 400L, true, 300L, false); // 0.75ms -> B2 (0.5-1)
            finStats.RecordItemSample(250L, true, 750L, true);
            finStats.RecordItemSample(250L, true, 750L, true);
            finStats.RecordCallSummary(2, 2100L, 500L, true, 1500L, false); // 2.10ms -> B3 (1-3)
            finStats.RecordItemSample(2000L, true, 3500L, true);
            finStats.RecordCallSummary(1, 5600L, 2000L, true, 3500L, false); // 5.60ms -> B4 (3-10), Call>=3ms, Add>=3ms
            finStats.RecordItemSample(4000L, true, 7000L, true);
            finStats.RecordCallSummary(1, 11200L, 4000L, true, 7000L, false); // 11.2ms -> B5 (>=10), Call>=3ms, Get>=3ms, Add>=3ms

            FinalizeBucketSnapshot snap = finStats.GetSnapshot();
            Assert(snap.Calls == 6 && snap.EmptyCalls == 1 && snap.NonEmptyCalls == 5 && snap.Items == 7,
                "FinalizeCostStats recorded all calls & items");
            Assert(snap.B0 == 1 && snap.B1 == 1 && snap.B2 == 1 && snap.B3 == 1 && snap.B4 == 1 && snap.B5 == 1,
                "All 6 call histogram buckets populated accurately");
            Assert(snap.SlowCallOver3Ms == 2 && snap.ItemGetOver3MsCount == 1 && snap.ItemAddOver3MsCount == 2,
                "Slow threshold counters match");
            string finText = finStats.FormatSummary();
            Assert(finText.IndexOf("FinAll(Calls=6[e=1,ne=5,inc=0],", StringComparison.Ordinal) == 0 && finText.IndexOf("ItemGet=", StringComparison.Ordinal) > 0 && finText.IndexOf("ItemAddC=", StringComparison.Ordinal) > 0,
                "FinalizeCostStats summary format valid: " + finText);

            // 3. SaveStageStats breakdown & frame drain
            SaveStageStats saveStats = new SaveStageStats(1000000L);
            saveStats.RecordToSave(1200L, 4096L);
            saveStats.RecordRunSaveSyncPrologue(2500L, 8192L);
            saveStats.RecordRunSaveTaskStarted();
            saveStats.RecordRunSaveTaskCompletedOk(15000L);
            saveStats.RecordProgSave(800L, 2048L);
            saveStats.RecordCloudWrite(3100L, 16384L);
            saveStats.RecordSteamWrite(900L, 8192L);
            saveStats.RecordLocalLogicalWrite(500L, 4096L, true);
            saveStats.RecordLocalStoreBuffer(300L, 4096L);
            saveStats.RecordLocalFsync(100L);
            saveStats.RecordLocalRename(50L);

            double toSaveMs, runSyncMs, cloudMs, steamMs, localMs;
            long cloudBytes, steamBytes, localBytes;
            saveStats.DrainFrameBreakdown(out toSaveMs, out runSyncMs, out cloudMs, out cloudBytes, out steamMs, out steamBytes, out localMs, out localBytes);
            Assert(Math.Abs(toSaveMs - 1.2) < 0.01 && Math.Abs(runSyncMs - 2.5) < 0.01 && Math.Abs(cloudMs - 3.1) < 0.01 && cloudBytes == 16384L && steamBytes == 8192L && localBytes == 4096L,
                "SaveStageStats frame drain returns exact per-stage breakdown");
            saveStats.DrainFrameBreakdown(out toSaveMs, out runSyncMs, out cloudMs, out cloudBytes, out steamMs, out steamBytes, out localMs, out localBytes);
            Assert(toSaveMs == 0.0 && cloudBytes == 0L, "Second DrainFrameBreakdown resets frame accumulators to zero");
            string saveText = saveStats.FormatSummary();
            Assert(saveText.IndexOf("SaveSplit[incl](ToSave=1.2ms/x1/4KB", StringComparison.Ordinal) == 0
                && saveText.IndexOf("RunTask=15.0ms(start=1,ok=1,flt=0,cnc=0,pend=0)", StringComparison.Ordinal) > 0
                && saveText.IndexOf("LocalW[logical,incl]=0.5ms/4KB/x1(main=0.5ms/x1,bg=0.0ms/x0)", StringComparison.Ordinal) > 0,
                "SaveStageStats summary format valid: " + saveText);
        }

        private static class B23ProdHarness {
            public static void SyncMainThreadForTest() {
                MainThreadFrameClock.MainThreadId = Thread.CurrentThread.ManagedThreadId;
            }

            // Mirrors SpirePokerVfxWarmup & RunSaveManager outer/inner calling pattern
            public sealed class FakePreloadTarget {
                [MethodImpl(MethodImplOptions.NoInlining)]
                public void OuterLoadAssets(Action body) {
                    InnerLoadAssets();
                    if (body != null) body();
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void InnerLoadAssets() {
                }
            }

            public sealed class FakeSaveRunTarget {
                public bool SyncThrowOuter;
                public Task InnerTask = Task.CompletedTask;
                public Task OuterTask = Task.CompletedTask;

                [MethodImpl(MethodImplOptions.NoInlining)]
                public Task SaveRun(object roomArg) {
                    if (SyncThrowOuter) throw new InvalidOperationException("sync outer save boom");
                    // Real RunSaveManager.SaveRun(AbstractRoom) calls SaveRun(SerializableRun, bool) synchronously in prologue
                    Task t = SaveRun(null, false);
                    return OuterTask != null ? OuterTask : t;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public Task SaveRun(object serializableRun, bool isMultiplayer) {
                    return InnerTask;
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void ToSave() { }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void SaveProgress() { }
            }

            public sealed class FakeGodotFileIoTarget {
                [MethodImpl(MethodImplOptions.NoInlining)]
                public void WriteFile(string path, string content) {
                    byte[] bytes = System.Text.Encoding.UTF8.GetBytes(content ?? string.Empty);
                    WriteFile(path, bytes);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void WriteFile(string path, byte[] bytes) {
                    CopyBackup(path);
                    StoreBufferToFile(path + ".tmp", bytes, path);
                    FsyncFile(path + ".tmp");
                    RenameFile(path + ".tmp", path);
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void CopyBackup(string fullPath) {
                    FsyncFile(fullPath + ".backup.tmp");
                    RenameFile(fullPath + ".backup.tmp", fullPath + ".backup");
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void StoreBufferToFile(string tempPath, byte[] bytes, string path) { }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public static void FsyncFile(string godotPath) { }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void RenameFile(string src, string dst) { }
            }

            public sealed class FakeAssetSessionTarget {
                public readonly Queue<string> Finalizing = new Queue<string>();
                public int LoadMs;
                public int AddMs;
                public bool ThrowOnAdd;
                public int Counter;

                [MethodImpl(MethodImplOptions.NoInlining)]
                public object FakeLoadThreadedGet(string path) {
                    if (LoadMs > 0) Thread.Sleep(LoadMs);
                    return new object();
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void FakeAddToCache(object res, string path) {
                    // Intentionally small body so out-of-order Harmony patching WOULD inline if broken!
                    if (res == null) return;
                    Counter++;
                    if (AddMs > 0) Thread.Sleep(AddMs);
                    if (ThrowOnAdd) throw new InvalidOperationException("add cache boom");
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void FakeFinalizeLoading() {
                    while (Finalizing.Count > 0) {
                        string p = Finalizing.Dequeue();
                        object r = FakeLoadThreadedGet(p);
                        FakeAddToCache(r, p);
                    }
                }

                [MethodImpl(MethodImplOptions.NoInlining)]
                public void FakeProcessVfxQueue(string path) {
                    FakeAddToCache(new object(), path);
                }
            }
        }

        private static void TestB23_R04_RealHarmonyProdFinalizersOneShot() {
            B23ProdHarness.SyncMainThreadForTest();
            Diagnostics.SaveStats.ResetForTest();
            Diagnostics.FinalizeStats.ResetForTest();
            Diagnostics.DepthSaveRun = 0;
            VanillaTelemetryAdapter.ResetObsStateForTest(true);
            SpirePokerVfxWarmup.ActivityTracker.SetPreloadTrackerReady(true);
            SpirePokerVfxWarmup.ActivityTracker.SetSaveTrackerReady(true);

            // Drain any leftover depth on WarmupActivityTracker
            while (SpirePokerVfxWarmup.ActivityTracker.ActivePreloadCount > 0) {
                SpirePokerVfxWarmup.ActivityTracker.ExitSyncPreload();
            }
            while (SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount > 0) {
                SpirePokerVfxWarmup.ActivityTracker.ExitSyncSave();
            }

            Harmony hProd = new Harmony("sts2perf.b23.r04.prod." + Guid.NewGuid().ToString("N"));
            Harmony hOther = new Harmony("sts2perf.b23.r04.other." + Guid.NewGuid().ToString("N"));
            FieldInfo trackWarmup = typeof(SpirePokerVfxWarmup).GetField("_trackNewActivities", BindingFlags.Static | BindingFlags.NonPublic);
            trackWarmup.SetValue(null, true);
            try {
                MethodInfo finDownThrow = typeof(RealHarmonyPatches).GetMethod("DownstreamThrowsFinalizer", BindingFlags.Public | BindingFlags.Static);
                HarmonyMethod hmDownThrow = new HarmonyMethod(finDownThrow);
                hmDownThrow.priority = Priority.Low;

                // 1. SpirePokerVfxWarmup WarmGate FinalizerTrackPreload & FinalizerTrackSave (ref WarmGateScope)
                MethodInfo preWarmPreload = typeof(SpirePokerVfxWarmup).GetMethod("BeforeTrackPreload", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finWarmPreload = typeof(SpirePokerVfxWarmup).GetMethod("FinalizerTrackPreload", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preWarmSave = typeof(SpirePokerVfxWarmup).GetMethod("BeforeTrackSave", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finWarmSave = typeof(SpirePokerVfxWarmup).GetMethod("FinalizerTrackSave", BindingFlags.NonPublic | BindingFlags.Static);

                Assert(preWarmPreload.GetParameters()[0].IsOut && finWarmPreload.GetParameters()[0].ParameterType.IsByRef,
                    "R04: BeforeTrackPreload/FinalizerTrackPreload MUST use out/ref WarmGateScope");
                Assert(preWarmSave.GetParameters()[0].IsOut && finWarmSave.GetParameters()[0].ParameterType.IsByRef,
                    "R04: BeforeTrackSave/FinalizerTrackSave MUST use out/ref WarmGateScope");

                MethodInfo mOuterLoad = typeof(B23ProdHarness.FakePreloadTarget).GetMethod("OuterLoadAssets");
                MethodInfo mInnerLoad = typeof(B23ProdHarness.FakePreloadTarget).GetMethod("InnerLoadAssets");
                hProd.Patch(mOuterLoad, new HarmonyMethod(preWarmPreload), null, null, new HarmonyMethod(finWarmPreload));
                hProd.Patch(mInnerLoad, new HarmonyMethod(preWarmPreload), null, null, new HarmonyMethod(finWarmPreload));
                hOther.Patch(mInnerLoad, null, null, null, hmDownThrow);

                // Even if InnerLoadAssets re-invokes FinalizerTrackPreload when downstream finalizer throws inside Outer,
                // Outer's active depth MUST NOT drop to 0 prematurely!
                B23ProdHarness.FakePreloadTarget preloadTarget = new B23ProdHarness.FakePreloadTarget();
                bool innerCaughtInsideOuter = false;
                try {
                    preloadTarget.OuterLoadAssets(null);
                } catch (InvalidOperationException) {
                    innerCaughtInsideOuter = true;
                }
                Assert(innerCaughtInsideOuter && SpirePokerVfxWarmup.ActivityTracker.ActivePreloadCount == 0,
                    "R04: Real Harmony exception-chain re-invocation on WarmGate preload leaves ActivePreloadCount==0 (actual=" + SpirePokerVfxWarmup.ActivityTracker.ActivePreloadCount + ")");

                // Direct check with outer active frame: invoke FinalizerTrackPreload twice with SAME WarmGateScope
                WarmGateScope directScope;
                object[] preArgs = new object[] { default(WarmGateScope) };
                preWarmPreload.Invoke(null, preArgs); // Active=1 (simulates outer)
                preArgs = new object[] { default(WarmGateScope) };
                preWarmPreload.Invoke(null, preArgs); // Active=2 (simulates inner)
                directScope = (WarmGateScope)preArgs[0];
                object[] finArgs = new object[] { directScope, null };
                finWarmPreload.Invoke(null, finArgs); // Exit 1: 2->1 and clears Active=false
                finWarmPreload.Invoke(null, new object[] { finArgs[0], new InvalidOperationException("reinvoke") }); // Re-invoke MUST be no-op
                Assert(SpirePokerVfxWarmup.ActivityTracker.ActivePreloadCount == 1,
                    "R04: Double finalizer re-invocation preserves outer ActivePreloadCount==1 (got=" + SpirePokerVfxWarmup.ActivityTracker.ActivePreloadCount + ")");
                SpirePokerVfxWarmup.ActivityTracker.ExitSyncPreload();

                // Same for BeforeTrackSave / FinalizerTrackSave
                object[] savePreOuter = new object[] { default(WarmGateScope) };
                preWarmSave.Invoke(null, savePreOuter); // 1
                object[] savePreInner = new object[] { default(WarmGateScope) };
                preWarmSave.Invoke(null, savePreInner); // 2
                object[] saveFinArgs = new object[] { savePreInner[0], null };
                finWarmSave.Invoke(null, saveFinArgs);
                finWarmSave.Invoke(null, new object[] { saveFinArgs[0], new InvalidOperationException("reinvoke") });
                Assert(SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount == 1,
                    "R04: Double FinalizerTrackSave re-invocation preserves outer ActiveSaveCount==1 (got=" + SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount + ")");
                SpirePokerVfxWarmup.ActivityTracker.ExitSyncSave();

                // Stopping submissions must keep a call that entered before the stop balanced.
                MethodInfo postWarmSave = typeof(SpirePokerVfxWarmup).GetMethod("AfterTrackSave", BindingFlags.NonPublic | BindingFlags.Static);
                object[] inFlight = new object[] { default(WarmGateScope) };
                preWarmSave.Invoke(null, inFlight);
                trackWarmup.SetValue(null, false);
                TaskCompletionSource<bool> preStopSave = new TaskCompletionSource<bool>();
                postWarmSave.Invoke(null, new object[] { preStopSave.Task, inFlight[0] });
                finWarmSave.Invoke(null, new object[] { inFlight[0], null });
                Assert(SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount == 1, "A save entered before shutdown of tracking stays counted until its Task finishes");
                object[] afterStop = new object[] { default(WarmGateScope) };
                preWarmSave.Invoke(null, afterStop);
                postWarmSave.Invoke(null, new object[] { new TaskCompletionSource<bool>().Task, afterStop[0] });
                finWarmSave.Invoke(null, new object[] { afterStop[0], null });
                Assert(SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount == 1, "A new save after tracking stops adds no owned continuation");
                preStopSave.SetResult(true);
                Assert(SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount == 0, "Pre-stop save completes without leaking a depth count");

                // 2. VanillaTelemetryAdapter Finalizers under real 0Harmony + downstream throwing finalizer
                MethodInfo preFinObs = typeof(VanillaTelemetryAdapter).GetMethod("BeforeFinalizeObs", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finFinObs = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerFinalizeObs", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preAlloc = typeof(VanillaTelemetryAdapter).GetMethod("BeforeAllocSimple", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finToSave = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerToSave", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finSaveProg = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerSaveProgress", BindingFlags.NonPublic | BindingFlags.Static);

                B23ProdHarness.FakeAssetSessionTarget sess = new B23ProdHarness.FakeAssetSessionTarget();
                B23ProdHarness.FakeSaveRunTarget saveTgt = new B23ProdHarness.FakeSaveRunTarget();
                MethodInfo mFinMethod = typeof(B23ProdHarness.FakeAssetSessionTarget).GetMethod("FakeFinalizeLoading");
                MethodInfo mToSaveMethod = typeof(B23ProdHarness.FakeSaveRunTarget).GetMethod("ToSave");
                MethodInfo mSaveProgMethod = typeof(B23ProdHarness.FakeSaveRunTarget).GetMethod("SaveProgress");

                hProd.Patch(mFinMethod, new HarmonyMethod(preFinObs), null, null, new HarmonyMethod(finFinObs));
                hOther.Patch(mFinMethod, null, null, null, hmDownThrow);

                hProd.Patch(mToSaveMethod, new HarmonyMethod(preAlloc), null, null, new HarmonyMethod(finToSave));
                hOther.Patch(mToSaveMethod, null, null, null, hmDownThrow);

                hProd.Patch(mSaveProgMethod, new HarmonyMethod(preAlloc), null, null, new HarmonyMethod(finSaveProg));
                hOther.Patch(mSaveProgMethod, null, null, null, hmDownThrow);

                try { sess.FakeFinalizeLoading(); } catch (InvalidOperationException) {}
                try { saveTgt.ToSave(); } catch (InvalidOperationException) {}
                try { saveTgt.SaveProgress(); } catch (InvalidOperationException) {}

                Assert(Diagnostics.FinalizeStats.GetSnapshot().Calls == 1L,
                    "R04: Real Harmony FinalizerFinalizeObs with downstream throw counted Calls==1 (got=" + Diagnostics.FinalizeStats.GetSnapshot().Calls + ")");
                SaveStageSnapshot sSnap = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(sSnap.ToSaveCalls == 1L && sSnap.ProgSaveCalls == 1L,
                    "R04: Real Harmony FinalizerToSave/SaveProgress counted once despite downstream throw (toSave=" + sSnap.ToSaveCalls + ", prog=" + sSnap.ProgSaveCalls + ")");
            } finally {
                hProd.UnpatchAll(hProd.Id);
                hOther.UnpatchAll(hOther.Id);
                trackWarmup.SetValue(null, false);
                while (SpirePokerVfxWarmup.ActivityTracker.ActivePreloadCount > 0) SpirePokerVfxWarmup.ActivityTracker.ExitSyncPreload();
                while (SpirePokerVfxWarmup.ActivityTracker.ActiveSaveCount > 0) SpirePokerVfxWarmup.ActivityTracker.ExitSyncSave();
            }
        }

        private static void TestB23_R01_ProdSaveRunNestedAndOutcomes() {
            B23ProdHarness.SyncMainThreadForTest();
            Diagnostics.SaveStats.ResetForTest();
            Diagnostics.DepthSaveRun = 0;

            Harmony h = new Harmony("sts2perf.b23.r01." + Guid.NewGuid().ToString("N"));
            try {
                MethodInfo preSaveRun = typeof(VanillaTelemetryAdapter).GetMethod("BeforeSaveRun", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo postSaveRun = typeof(VanillaTelemetryAdapter).GetMethod("AfterSaveRun", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finSaveRun = typeof(VanillaTelemetryAdapter).GetMethod("FinalizerSaveRun", BindingFlags.NonPublic | BindingFlags.Static);

                MethodInfo mOuter = typeof(B23ProdHarness.FakeSaveRunTarget).GetMethod("SaveRun", new Type[] { typeof(object) });
                MethodInfo mInner = typeof(B23ProdHarness.FakeSaveRunTarget).GetMethod("SaveRun", new Type[] { typeof(object), typeof(bool) });

                // Production order: inner (2-arg) before outer (1-arg)
                h.Patch(mInner, new HarmonyMethod(preSaveRun), new HarmonyMethod(postSaveRun), null, new HarmonyMethod(finSaveRun));
                h.Patch(mOuter, new HarmonyMethod(preSaveRun), new HarmonyMethod(postSaveRun), null, new HarmonyMethod(finSaveRun));

                B23ProdHarness.FakeSaveRunTarget target = new B23ProdHarness.FakeSaveRunTarget();

                // Case 1: Nested SaveRun(room) -> SaveRun(run, false) returning same Task / CompletedTask
                target.InnerTask = Task.CompletedTask;
                target.OuterTask = null; // returns same Task returned by inner!
                Task r1 = target.SaveRun(new object());
                Assert(r1.IsCompleted && Diagnostics.DepthSaveRun == 0, "DepthSaveRun restored to 0 after nested SaveRun");

                SaveStageSnapshot snap1 = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snap1.RunSaveSyncCalls == 1L && snap1.RunSaveTaskStarted == 1L && snap1.RunSaveTaskCompletedOk == 1L && snap1.RunSaveTaskPending == 0L,
                    "R01: Nested SaveRun counted ONCE (sync=" + snap1.RunSaveSyncCalls + ", started=" + snap1.RunSaveTaskStarted + ", ok=" + snap1.RunSaveTaskCompletedOk + ")");
                double wallMs1 = snap1.RunSaveTaskWallTicks * (1000.0 / System.Diagnostics.Stopwatch.Frequency);
                Assert(wallMs1 >= 0.0 && wallMs1 < 5000.0,
                    "R01: Wall time bounded & NEVER subtracted from zero timestamp (wallMs=" + wallMs1 + ")");

                // Case 2: Async incomplete Task -> Started=2, Pending=1 until setResult
                TaskCompletionSource<int> tcsOk = new TaskCompletionSource<int>();
                target.OuterTask = tcsOk.Task;
                target.SaveRun(new object());
                SaveStageSnapshot snapPending = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapPending.RunSaveTaskStarted == 2L && snapPending.RunSaveTaskCompletedOk == 1L && snapPending.RunSaveTaskPending == 1L,
                    "R01: Async Task shows Pending=1 before completion");
                tcsOk.SetResult(1);
                SaveStageSnapshot snapDone2 = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapDone2.RunSaveTaskCompletedOk == 2L && snapDone2.RunSaveTaskPending == 0L,
                    "R01: Async Task transitions Pending->Ok on completion");

                // Case 3: Async Faulted Task
                TaskCompletionSource<int> tcsFault = new TaskCompletionSource<int>();
                target.OuterTask = tcsFault.Task;
                target.SaveRun(new object());
                tcsFault.SetException(new IOException("async save error"));
                SaveStageSnapshot snapFault = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapFault.RunSaveTaskFaulted == 1L && snapFault.RunSaveTaskCompletedOk == 2L && snapFault.RunSaveTaskPending == 0L,
                    "R01: Faulted SaveRun Task recorded under Faulted, not CompletedOk");

                // Case 4: Async Canceled Task
                TaskCompletionSource<int> tcsCancel = new TaskCompletionSource<int>();
                target.OuterTask = tcsCancel.Task;
                target.SaveRun(new object());
                tcsCancel.SetCanceled();
                SaveStageSnapshot snapCancel = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapCancel.RunSaveTaskCanceled == 1L && snapCancel.RunSaveTaskPending == 0L,
                    "R01: Canceled SaveRun Task recorded under Canceled");

                // Case 5: Synchronous exception inside outer SaveRun prologue
                target.SyncThrowOuter = true;
                bool threw = false;
                try { target.SaveRun(new object()); } catch (InvalidOperationException) { threw = true; }
                target.SyncThrowOuter = false;
                Assert(threw && Diagnostics.DepthSaveRun == 0, "Sync SaveRun exception propagates & resets DepthSaveRun");
                SaveStageSnapshot snapSyncErr = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapSyncErr.RunSaveTaskFaulted == 2L && snapSyncErr.RunSaveTaskPending == 0L,
                    "R01: Synchronous SaveRun prologue exception counted under Faulted (faulted=" + snapSyncErr.RunSaveTaskFaulted + ")");

                // Case 6: Direct top-level SaveRun(serializableRun, false) (not nested inside room overload)
                target.SaveRun(null, true);
                SaveStageSnapshot snapDirect = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapDirect.RunSaveTaskStarted == 6L && snapDirect.RunSaveTaskCompletedOk == 3L && snapDirect.RunSaveTaskPending == 0L,
                    "R01: Direct 2-arg SaveRun overload tracked as top-level logical save");
            } finally {
                h.UnpatchAll(h.Id);
                Diagnostics.DepthSaveRun = 0;
            }
        }

        private static void TestB23_R03_ProdLocalWriteDedupLeafAndThreads() {
            B23ProdHarness.SyncMainThreadForTest();
            Diagnostics.SaveStats.ResetForTest();
            VanillaTelemetryAdapter.ResetObsStateForTest(true);

            // 1. Validate REAL sts2.dll GodotFileIo & AssetLoadingSession signatures (catches static/instance mismatch!)
            string err;
            MethodInfo realStoreBuf = MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Saves.GodotFileIo), "StoreBufferToFile",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(void), new Type[] { typeof(string), typeof(byte[]), typeof(string) }, out err);
            Assert(realStoreBuf != null, "R03: Real GodotFileIo.StoreBufferToFile resolves as INSTANCE method: " + err);

            MethodInfo realFsync = MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Saves.GodotFileIo), "FsyncFile",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true, typeof(void), new Type[] { typeof(string) }, out err);
            Assert(realFsync != null, "R03: Real GodotFileIo.FsyncFile resolves as STATIC method: " + err);

            MethodInfo realCopyBackup = MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Saves.GodotFileIo), "CopyBackup",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(void), new Type[] { typeof(string) }, out err);
            Assert(realCopyBackup != null, "R03: Real GodotFileIo.CopyBackup resolves: " + err);

            MethodInfo realRename = MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Saves.GodotFileIo), "RenameFile",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(void), new Type[] { typeof(string), typeof(string) }, out err);
            Assert(realRename != null, "R03: Real GodotFileIo.RenameFile resolves: " + err);

            MethodInfo realLoadGet = MethodLookup.ResolveNonGenericMethodExact(
                typeof(Godot.ResourceLoader), "LoadThreadedGet",
                BindingFlags.Public | BindingFlags.Static,
                true, typeof(Godot.Resource), new Type[] { typeof(string) }, out err);
            Assert(realLoadGet != null, "R02: Real ResourceLoader.LoadThreadedGet(string) resolves: " + err);

            // 2. Patch simulated GodotFileIo mirror using REAL VanillaTelemetryAdapter hooks in leaf-before-caller order
            Harmony h = new Harmony("sts2perf.b23.r03." + Guid.NewGuid().ToString("N"));
            try {
                MethodInfo preAny = typeof(VanillaTelemetryAdapter).GetMethod("BeforeAnyThreadSimple", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preLog = typeof(VanillaTelemetryAdapter).GetMethod("BeforeLocalLogicalWrite", BindingFlags.NonPublic | BindingFlags.Static);

                h.Patch(typeof(B23ProdHarness.FakeGodotFileIoTarget).GetMethod("FsyncFile"),
                    new HarmonyMethod(preAny), null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalFsync", BindingFlags.NonPublic | BindingFlags.Static)));
                h.Patch(typeof(B23ProdHarness.FakeGodotFileIoTarget).GetMethod("RenameFile"),
                    new HarmonyMethod(preAny), null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalRename", BindingFlags.NonPublic | BindingFlags.Static)));
                h.Patch(typeof(B23ProdHarness.FakeGodotFileIoTarget).GetMethod("StoreBufferToFile"),
                    new HarmonyMethod(preAny), null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalStoreBuffer", BindingFlags.NonPublic | BindingFlags.Static)));
                h.Patch(typeof(B23ProdHarness.FakeGodotFileIoTarget).GetMethod("CopyBackup"),
                    new HarmonyMethod(preAny), null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalBackup", BindingFlags.NonPublic | BindingFlags.Static)));
                h.Patch(typeof(B23ProdHarness.FakeGodotFileIoTarget).GetMethod("WriteFile", new Type[] { typeof(string), typeof(byte[]) }),
                    new HarmonyMethod(preLog), null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalLogicalWriteBytes", BindingFlags.NonPublic | BindingFlags.Static)));
                h.Patch(typeof(B23ProdHarness.FakeGodotFileIoTarget).GetMethod("WriteFile", new Type[] { typeof(string), typeof(string) }),
                    new HarmonyMethod(preLog), null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLocalLogicalWriteString", BindingFlags.NonPublic | BindingFlags.Static)));

                B23ProdHarness.FakeGodotFileIoTarget fio = new B23ProdHarness.FakeGodotFileIoTarget();
                string payload = new string('A', 835);
                fio.WriteFile("run.save", payload); // Main thread: WriteFile(str,str) -> WriteFile(str,byte[])

                SaveStageSnapshot snapMain = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapMain.LocalLogicalWriteCalls == 1L && snapMain.LocalLogicalWriteBytes == 835L,
                    "R03: Nested WriteFile(str,str)->WriteFile(str,byte[]) MUST count 1 logical write of 835B (calls=" + snapMain.LocalLogicalWriteCalls + ", bytes=" + snapMain.LocalLogicalWriteBytes + ")");
                Assert(snapMain.LocalLogicalMainCalls == 1L && snapMain.LocalLogicalBgCalls == 0L,
                    "R03: Main thread context tagged cleanly (main=" + snapMain.LocalLogicalMainCalls + ", bg=" + snapMain.LocalLogicalBgCalls + ")");
                Assert(snapMain.LocalStoreBufferCalls == 1L && snapMain.LocalStoreBufferBytes == 835L
                    && snapMain.LocalBackupCalls == 1L && snapMain.LocalFsyncCalls == 2L && snapMain.LocalRenameCalls == 2L,
                    "R03: Leaf IO stages tracked independently (buf=" + snapMain.LocalStoreBufferCalls + ", bak=" + snapMain.LocalBackupCalls + ", fsync=" + snapMain.LocalFsyncCalls + ", ren=" + snapMain.LocalRenameCalls + ")");

                // Direct WriteFile(path, byte[]) on background thread -> BgCalls=1 without touching MainCalls
                byte[] bgBytes = new byte[512];
                Thread bg = new Thread(delegate() { fio.WriteFile("bg.save", bgBytes); });
                bg.Start();
                bg.Join();

                SaveStageSnapshot snapBg = Diagnostics.SaveStats.GetCumulativeSnapshot();
                Assert(snapBg.LocalLogicalWriteCalls == 2L && snapBg.LocalLogicalWriteBytes == 1347L
                    && snapBg.LocalLogicalMainCalls == 1L && snapBg.LocalLogicalBgCalls == 1L
                    && snapBg.LocalStoreBufferCalls == 2L && snapBg.LocalStoreBufferBytes == 1347L,
                    "R03: Background write recorded under BgCalls cleanly without double counting bytes");
            } finally {
                h.UnpatchAll(h.Id);
            }
        }

        private static void TestB23_R02_ProdFinalizeObsPerItemVsCallAndPatchOrder() {
            B23ProdHarness.SyncMainThreadForTest();
            Diagnostics.FinalizeStats.ResetForTest();
            VanillaTelemetryAdapter.ResetObsStateForTest(true);

            Harmony h = new Harmony("sts2perf.b23.r02." + Guid.NewGuid().ToString("N"));
            try {
                // Production patch order: Get & AddToCache FIRST, FinalizeLoading LAST!
                // Even in Release JIT, small FakeAddToCache MUST NOT be inlined into FakeFinalizeLoading!
                h.Patch(typeof(B23ProdHarness.FakeAssetSessionTarget).GetMethod("FakeLoadThreadedGet"),
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("BeforeLoadThreadedGetObs", BindingFlags.NonPublic | BindingFlags.Static)),
                    null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerLoadThreadedGetObs", BindingFlags.NonPublic | BindingFlags.Static)));

                h.Patch(typeof(B23ProdHarness.FakeAssetSessionTarget).GetMethod("FakeAddToCache"),
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("BeforeAddToCacheObs", BindingFlags.NonPublic | BindingFlags.Static)),
                    null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerAddToCacheObs", BindingFlags.NonPublic | BindingFlags.Static)));

                h.Patch(typeof(B23ProdHarness.FakeAssetSessionTarget).GetMethod("FakeFinalizeLoading"),
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("BeforeFinalizeObs", BindingFlags.NonPublic | BindingFlags.Static)),
                    null, null,
                    new HarmonyMethod(typeof(VanillaTelemetryAdapter).GetMethod("FinalizerFinalizeObs", BindingFlags.NonPublic | BindingFlags.Static)));

                B23ProdHarness.FakeAssetSessionTarget sess = new B23ProdHarness.FakeAssetSessionTarget();

                // 1. Empty FinalizeLoading call -> MUST record EmptyCalls=1, Items=0, ItemGetSamples=0 (NO fake Get!)
                sess.FakeFinalizeLoading();
                FinalizeBucketSnapshot s1 = Diagnostics.FinalizeStats.GetSnapshot();
                Assert(s1.Calls == 1L && s1.EmptyCalls == 1L && s1.NonEmptyCalls == 0L && s1.Items == 0L
                    && s1.ItemGetSamples == 0L && s1.ItemAddSamples == 0L,
                    "R02: Empty FinalizeLoading records EmptyCalls=1 and zero fake Get/Add item samples");

                // 2. Batch of TWO ~2ms Get / ~2ms Add items -> ItemGetMax & ItemAddMax are per-item (~2-3ms),
                // NOT batched CallTotal sum (~8-9ms)! Also proves FakeAddToCache was NOT JIT-inlined!
                sess.Finalizing.Enqueue("a.png");
                sess.Finalizing.Enqueue("b.png");
                sess.LoadMs = 2;
                sess.AddMs = 2;
                sess.FakeFinalizeLoading();

                FinalizeBucketSnapshot s2 = Diagnostics.FinalizeStats.GetSnapshot();
                double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double itemGetMaxMs = s2.ItemGetMaxTicks * ticksToMs;
                double itemAddMaxMs = s2.ItemAddMaxTicks * ticksToMs;
                double callMaxMs = s2.MaxCallTicks * ticksToMs;

                Assert(s2.Calls == 2L && s2.EmptyCalls == 1L && s2.NonEmptyCalls == 1L && s2.Items == 2L
                    && s2.ItemGetSamples == 2L && s2.ItemAddSamples == 2L && sess.Counter == 2,
                    "R02: Both items observed through AddToCache & LoadThreadedGet hooks (items=" + s2.Items + ", getN=" + s2.ItemGetSamples + ", addN=" + s2.ItemAddSamples + ")");
                Assert(callMaxMs >= 6.0 && itemGetMaxMs < callMaxMs * 0.7 && itemAddMaxMs < callMaxMs * 0.7,
                    "R02: Per-item maxes (" + itemGetMaxMs.ToString("F2") + "ms / " + itemAddMaxMs.ToString("F2") + "ms) NOT inflated to batch CallMax (" + callMaxMs.ToString("F2") + "ms)");

                // 3. Call outside FinalizeLoading (like ProcessVfxQueue) increments OtherSessionAddCalls, NOT FinAll Items
                sess.LoadMs = 0;
                sess.AddMs = 0;
                sess.FakeProcessVfxQueue("vfx.tscn");
                FinalizeBucketSnapshot s3 = Diagnostics.FinalizeStats.GetSnapshot();
                Assert(s3.OtherSessionAddCalls == 1L && s3.Items == 2L,
                    "R02: Outside AddToCache goes to OtherSessionAddCalls without polluting FinAll Items");

                // 4. Fault inside AddToCache during FinalizeLoading marks IncompleteCalls=1 cleanly & releases _inFinalizeObs
                sess.Finalizing.Enqueue("boom.png");
                sess.ThrowOnAdd = true;
                bool threw = false;
                try { sess.FakeFinalizeLoading(); } catch (InvalidOperationException) { threw = true; }
                sess.ThrowOnAdd = false;
                FinalizeBucketSnapshot s4 = Diagnostics.FinalizeStats.GetSnapshot();
                Assert(threw && s4.IncompleteCalls == 1L && s4.Calls == 3L,
                    "R02: Faulted FinalizeLoading marks IncompleteCalls=1 and cleanly exits obs scope");

                // 5. Unsplit fallback (when Get probe unavailable) MUST label ItemGet=unsplit and keep residual in OtherOrUnsplit
                FinalizeCostStats unsplitStats = new FinalizeCostStats(1000000L);
                unsplitStats.RecordItemSample(0L, false, 300L, true);
                unsplitStats.RecordCallSummary(1, 2000L, 0L, false, 300L, false);
                FinalizeBucketSnapshot su = unsplitStats.GetSnapshot();
                string suText = unsplitStats.FormatSummary();
                Assert(su.ItemGetSamples == 0L && su.UnsplitNonEmptyCalls == 1L && su.OtherOrUnsplitTicks == 1700L
                    && suText.IndexOf("ItemGet=unsplit", StringComparison.Ordinal) > 0,
                    "R02: Absent Get probe labels ItemGet=unsplit and places residual in OtherOrUnsplit: " + suText);
            } finally {
                h.UnpatchAll(h.Id);
                VanillaTelemetryAdapter.ResetObsStateForTest(false);
            }
        }

        private static void TestFullscreenPreference() {
            try {
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
                Assert(!PerfModConfig.EnableExclusiveFullscreen && !CompatConfig.EnableExclusiveFullscreen,
                    "Display mode must be opt-in");
                var sync = typeof(PerfModConfig).GetMethod("SyncToCompatConfig", BindingFlags.Static | BindingFlags.NonPublic);
                PerfModConfig.EnableExclusiveFullscreen = true;
                sync.Invoke(null, new object[] { "Test" });
                Assert(CompatConfig.EnableExclusiveFullscreen, "BaseLib opt-in is observed at startup");
                int applied, ignored;
                CompatConfig.ApplyConfigLines(new[] { "EnableExclusiveFullscreen=0" }, out applied, out ignored);
                Assert(!CompatConfig.EnableExclusiveFullscreen && applied == 1 && ignored == 0,
                    "Explicit local opt-out takes precedence");
                CompatConfig.ApplyConfigLines(new[] { "EnableExclusiveFullscreen=unknown" }, out applied, out ignored);
                Assert(CompatConfig.EnableExclusiveFullscreen && applied == 0 && ignored == 1,
                    "Malformed override preserves user choice");
                string error;
                Assert(MethodLookup.ResolveNonGenericMethodExact(typeof(MegaCrit.Sts2.Core.Nodes.NGame), "ApplyDisplaySettings",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(void), Type.EmptyTypes, out error) != null, "Current display settings entry point");
            } finally {
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestSlimBaseLibPerfModConfigMetadataAndDefaults() {
            Type cfgType = typeof(PerfModConfig);
            Assert(cfgType.IsSubclassOf(typeof(BaseLib.Config.SimpleModConfig)),
                "PerfModConfig must inherit BaseLib.Config.SimpleModConfig");

            string[] optProps = new string[] {
                "EnableSpineReadbackBypass",
                "EnableSharedVisualPreload",
                "EnableHarmonyModuleCache",
                "EnableGodotStringNameAsciiFastPath",
                "EnableSpineAutoPlayerAdapter",
                "EnableCombatHookCapacity",
                "EnableRichTextSineFastPath",
                "EnableProgressBackupText",
                "EnableCardLabelColors",
                "EnablePreloadGcThrottle",
                "EnableSpirePokerOptimization",
                "EnableQuickRestartAdapter",
                "EnableRegentFontLookup",
                "EnableRegentFxDemandGate",
                "EnableClaudeFoolOptimization"
            };
            string[] optionalProps = new string[] {
                "EnableExclusiveFullscreen",
                "EnableRunExternalPortraitWarmup"
            };
            string[] retiredProps = new string[] {
                "EnableSpirePokerAsyncLog",
                "EnableSpirePokerSilhouetteMaskFastPath",
                "EnableCombatPlayersSnapshot",
                "EnableCardModelPileFastPath",
                "EnableControllerInputsCache",
                "EnableCombatModSubscribersFastPath",
                "EnableAnimeWaifuSilentAdapter",
                "EnableNecrobinderPortraitsAdapter"
            };
            for (int r = 0; r < retiredProps.Length; r++) {
                Assert(cfgType.GetProperty(retiredProps[r], BindingFlags.Public | BindingFlags.Static) == null,
                    "Retired experimental property must not exist on PerfModConfig: " + retiredProps[r]);
            }
            string[] diagProps = new string[] {
                "EnableCrashDiagnostics",
                "EnableBasicDiagnostics",
                "EnableDetailedHitchTrace",
                "EnableVanillaTelemetry",
                "EnableCombatSolverTelemetry",
                "EnableClrGcTelemetry",
                "EnableCombatPerfTelemetry"
            };

            for (int i = 0; i < optProps.Length; i++) {
                PropertyInfo pi = cfgType.GetProperty(optProps[i], BindingFlags.Public | BindingFlags.Static);
                Assert(pi != null && pi.PropertyType == typeof(bool) && pi.CanRead && pi.CanWrite && pi.GetGetMethod(false).IsStatic,
                    "Opt property must be public static bool read/write: " + optProps[i]);
                Assert((bool)pi.GetValue(null, null) == true, "Opt property default must be true: " + optProps[i]);
                object[] tips = pi.GetCustomAttributes(typeof(BaseLib.Config.ConfigHoverTipAttribute), false);
                Assert(tips.Length == 1 && ((BaseLib.Config.ConfigHoverTipAttribute)tips[0]).Enabled,
                    "Opt property must declare [ConfigHoverTip(true)]: " + optProps[i]);
            }

            for (int i = 0; i < optionalProps.Length; i++) {
                PropertyInfo pi = cfgType.GetProperty(optionalProps[i], BindingFlags.Public | BindingFlags.Static);
                Assert(pi != null && pi.PropertyType == typeof(bool) && pi.CanRead && pi.CanWrite && pi.GetGetMethod(false).IsStatic,
                    "Optional property must be public static bool read/write: " + optionalProps[i]);
                Assert((bool)pi.GetValue(null, null) == false, "Optional property default must be false: " + optionalProps[i]);
                object[] tips = pi.GetCustomAttributes(typeof(BaseLib.Config.ConfigHoverTipAttribute), false);
                Assert(tips.Length == 1 && ((BaseLib.Config.ConfigHoverTipAttribute)tips[0]).Enabled,
                    "Optional property must declare [ConfigHoverTip(true)]: " + optionalProps[i]);
            }

            for (int i = 0; i < diagProps.Length; i++) {
                PropertyInfo pi = cfgType.GetProperty(diagProps[i], BindingFlags.Public | BindingFlags.Static);
                Assert(pi != null && pi.PropertyType == typeof(bool) && pi.CanRead && pi.CanWrite && pi.GetGetMethod(false).IsStatic,
                    "Diag property must be public static bool read/write: " + diagProps[i]);
                Assert((bool)pi.GetValue(null, null) == false, "Diag property default must be false: " + diagProps[i]);
                object[] tips = pi.GetCustomAttributes(typeof(BaseLib.Config.ConfigHoverTipAttribute), false);
                Assert(tips.Length == 1 && ((BaseLib.Config.ConfigHoverTipAttribute)tips[0]).Enabled,
                    "Diag property must declare [ConfigHoverTip(true)]: " + diagProps[i]);

                if (diagProps[i] != "EnableCrashDiagnostics" && diagProps[i] != "EnableBasicDiagnostics") {
                    object[] vis = pi.GetCustomAttributes(typeof(BaseLib.Config.ConfigVisibleIfAttribute), false);
                    Assert(vis.Length == 1 && ((BaseLib.Config.ConfigVisibleIfAttribute)vis[0]).TargetName == "EnableBasicDiagnostics",
                        "Sub-diagnostic property must declare [ConfigVisibleIf(\"EnableBasicDiagnostics\")]: " + diagProps[i]);
                } else {
                    Assert(pi.GetCustomAttributes(typeof(BaseLib.Config.ConfigVisibleIfAttribute), false).Length == 0,
                        "Top-level diagnostic property must not declare ConfigVisibleIf: " + diagProps[i]);
                }
            }

            PropertyInfo[] allPublicStatic = cfgType.GetProperties(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            Assert(allPublicStatic.Length == optProps.Length + optionalProps.Length + diagProps.Length, "Unexpected number of public options, got " + allPublicStatic.Length);
            Assert(cfgType.GetProperty("EnableCrashDiagnostics").GetCustomAttributes(typeof(BaseLib.Config.ConfigVisibleIfAttribute), false).Length == 0,
                "Crash diagnostics can be enabled independently of other logging.");
            Assert(CrashDiagnostics.SnapshotForIsolation() == "Off:0:0", "Default-off diagnostics do not start a helper.");

            PropertyInfo firstGen = cfgType.GetProperty("EnableSpineReadbackBypass", BindingFlags.Public | BindingFlags.Static);
            object[] genSec = firstGen.GetCustomAttributes(typeof(BaseLib.Config.ConfigSectionAttribute), false);
            Assert(genSec.Length == 1 && ((BaseLib.Config.ConfigSectionAttribute)genSec[0]).Name == "General" &&
                   ((BaseLib.Config.ConfigSectionAttribute)genSec[0]).CollapsedByDefault,
                "General section must default collapsed");

            PropertyInfo firstMod = cfgType.GetProperty("EnableSpirePokerOptimization", BindingFlags.Public | BindingFlags.Static);
            object[] modSec = firstMod.GetCustomAttributes(typeof(BaseLib.Config.ConfigSectionAttribute), false);
            Assert(modSec.Length == 1 && ((BaseLib.Config.ConfigSectionAttribute)modSec[0]).Name == "ModSpecific" &&
                   ((BaseLib.Config.ConfigSectionAttribute)modSec[0]).CollapsedByDefault,
                "ModSpecific section must default collapsed");

            MethodInfo firstRecommended = cfgType.GetMethod("EnableRecommended", BindingFlags.NonPublic | BindingFlags.Instance);
            var optionalSection = (BaseLib.Config.ConfigSectionAttribute)Attribute.GetCustomAttribute(
                cfgType.GetProperty("EnableExclusiveFullscreen"), typeof(BaseLib.Config.ConfigSectionAttribute));
            Assert(optionalSection.Name == "Optional" && optionalSection.CollapsedByDefault, "Optional display and card art start collapsed");
            object[] recommendedSec = firstRecommended.GetCustomAttributes(typeof(BaseLib.Config.ConfigSectionAttribute), false);
            Assert(recommendedSec.Length == 1 && ((BaseLib.Config.ConfigSectionAttribute)recommendedSec[0]).Name == "Recommended" &&
                   !((BaseLib.Config.ConfigSectionAttribute)recommendedSec[0]).CollapsedByDefault,
                "Only the recommended section starts expanded");

            PropertyInfo firstDiag = cfgType.GetProperty("EnableCrashDiagnostics", BindingFlags.Public | BindingFlags.Static);
            object[] diagSec = firstDiag.GetCustomAttributes(typeof(BaseLib.Config.ConfigSectionAttribute), false);
            Assert(diagSec.Length == 1 && ((BaseLib.Config.ConfigSectionAttribute)diagSec[0]).Name == "Diagnostics" &&
                   ((BaseLib.Config.ConfigSectionAttribute)diagSec[0]).CollapsedByDefault,
                "Diagnostics section must start on EnableCrashDiagnostics and default collapsed");
            Assert(cfgType.GetProperty("EnableBasicDiagnostics", BindingFlags.Public | BindingFlags.Static)
                   .GetCustomAttributes(typeof(BaseLib.Config.ConfigSectionAttribute), false).Length == 0,
                "EnableBasicDiagnostics must not redeclare ConfigSectionAttribute");

            // Use BaseLib's real member selection and ordering without constructing native UI or
            // invoking ModConfig's user-file-loading constructor in this offline test process.
            object configShell = RuntimeHelpers.GetUninitializedObject(cfgType);
            FieldInfo configProperties = typeof(BaseLib.Config.ModConfig).GetField("ConfigProperties", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo filteredMembers = typeof(BaseLib.Config.SimpleModConfig).GetMethod("GetFilteredMembers", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert(configProperties != null && filteredMembers != null, "BaseLib configuration member pipeline is available");
            configProperties.SetValue(configShell, new List<PropertyInfo>(allPublicStatic));
            List<MemberInfo> actualMembers = (List<MemberInfo>)filteredMembers.Invoke(configShell, new object[] { cfgType });
            List<string> expectedOrder = new List<string>();
            expectedOrder.Add("EnableRecommended");
            expectedOrder.AddRange(optionalProps);
            expectedOrder.AddRange(optProps);
            expectedOrder.AddRange(diagProps);
            Assert(actualMembers.Count == expectedOrder.Count, "BaseLib exposes the configured settings in expected order");
            for (int i = 0; i < expectedOrder.Count; i++) {
                Assert(actualMembers[i].Name == expectedOrder[i], "BaseLib UI member order at " + i + ": " + actualMembers[i].Name);
            }

            Assert(!firstRecommended.IsDefined(typeof(BaseLib.Config.ConfigVisibleIfAttribute),false),
                "The quick action must always remain visible");
            MethodInfo needs = cfgType.GetMethod("NeedsRecommended", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(needs != null && !(bool)needs.Invoke(null,null), "Default preset matches a clean install");
            firstRecommended.Invoke(configShell,null); // already applied, no disk access
            try {
                PerfModConfig.EnableBasicDiagnostics = true;
                PerfModConfig.EnableDetailedHitchTrace = true;
                PerfModConfig.EnableExclusiveFullscreen = true;
                PerfModConfig.EnableRunExternalPortraitWarmup = true;
                foreach (string name in optProps) {
                    cfgType.GetProperty(name).SetValue(null,false,null);
                    Assert((bool)needs.Invoke(null,null), "Detect custom option " + name);
                    PerfModConfig.ApplyDailyOptimizations();
                    Assert((bool)cfgType.GetProperty(name).GetValue(null,null) && !(bool)needs.Invoke(null,null),
                        "Restore recommended option " + name);
                }
                Assert(PerfModConfig.EnableExclusiveFullscreen && PerfModConfig.EnableBasicDiagnostics &&
                    PerfModConfig.EnableDetailedHitchTrace && PerfModConfig.EnableRunExternalPortraitWarmup &&
                    !PerfModConfig.EnableCrashDiagnostics, "Preserve optional and troubleshooting settings");
            } finally {
                PerfModConfig.ResetStaticDefaultsForTest();
            }

            // Exercise BaseLib's actual saved-value application: moving sections must not
            // overwrite an existing explicit OFF value with the new recommended ON default.
            MethodInfo applySavedValue = typeof(BaseLib.Config.ModConfig).GetMethod("TryApplyPropertyValue", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(applySavedValue != null, "BaseLib saved-value application is available");
            string[] newDefaultOn = optProps;
            try {
                for (int i = 0; i < newDefaultOn.Length; i++) {
                    PropertyInfo property = cfgType.GetProperty(newDefaultOn[i], BindingFlags.Public | BindingFlags.Static);
                    Assert((bool)applySavedValue.Invoke(null, new object[] { property, "False" }), "BaseLib accepts saved OFF: " + property.Name);
                    Assert(!(bool)property.GetValue(null, null), "Existing explicit OFF survives new defaults: " + property.Name);
                    Assert((bool)applySavedValue.Invoke(null, new object[] { property, "True" }), "BaseLib accepts saved ON: " + property.Name);
                    Assert((bool)property.GetValue(null, null), "BaseLib restores ON through the same property: " + property.Name);
                }
            } finally {
                for (int i = 0; i < newDefaultOn.Length; i++) {
                    cfgType.GetProperty(newDefaultOn[i], BindingFlags.Public | BindingFlags.Static).SetValue(null, true, null);
                }
            }

            // Localization coverage across zhs / zht / eng with strictly mod-prefixed keys
            string testPrefix = "STS2PERFCOMPATFIX-";
            Dictionary<string, string> locZhs = PerfModConfig.BuildLocalizedEntries(testPrefix, "zhs");
            Dictionary<string, string> locZht = PerfModConfig.BuildLocalizedEntries(testPrefix, "zht");
            Dictionary<string, string> locEng = PerfModConfig.BuildLocalizedEntries(testPrefix, "eng");

            int expectedKeys = 1 + 5 + 4 + 3 * allPublicStatic.Length;
            Assert(locZhs.Count == expectedKeys && locZht.Count == expectedKeys && locEng.Count == expectedKeys,
                "Expected localized mod title, five sections, one action and three entries per setting. Got zhs=" + locZhs.Count);
            string[] retiredLocKeys = new string[] { "EnableAnimeWaifuSilentAdapter", "EnableNecrobinderPortraitsAdapter" };
            for (int r = 0; r < retiredLocKeys.Length; r++) {
                string slug = testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify(retiredLocKeys[r]);
                Assert(!locZhs.ContainsKey(slug + ".title") && !locZht.ContainsKey(slug + ".title") && !locEng.ContainsKey(slug + ".title"),
                    "Retired portrait guard key must not be localized: " + retiredLocKeys[r]);
            }
            Assert(locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableHarmonyModuleCache") + ".title"] == "加快模组查找" &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableGodotStringNameAsciiFastPath") + ".title"] == "加快界面节点查找",
                "General optimization titles match the approved player-facing wording");
            Assert(locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableRegentFontLookup") + ".title"] == "储君卡面重制（RegentCardsAnimeRework）卡顿优化" &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableRegentFxDemandGate") + ".title"] == "万象辉星（RegentFX）按需特效优化" &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableRichTextSineFastPath") + ".title"] == "优化波浪文字" &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCombatHookCapacity") + ".title"] == "减少战斗临时内存分配" &&
                   locEng[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCombatHookCapacity") + ".title"] == "Reduce temporary allocations in combat" &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpirePokerOptimization") + ".hover.desc"].IndexOf("SpirePoker.log", StringComparison.Ordinal) >= 0 &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpirePokerOptimization") + ".hover.desc"].IndexOf("丢失", StringComparison.Ordinal) >= 0 &&
                   locEng[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpirePokerOptimization") + ".hover.desc"].IndexOf("dropped", StringComparison.Ordinal) >= 0 &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpineReadbackBypass") + ".title"] == "减少动画卡顿（Spine）" &&
                   locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpineReadbackBypass") + ".hover.desc"].IndexOf("0.113.1", StringComparison.Ordinal) < 0 &&
                   locEng[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpineReadbackBypass") + ".hover.desc"].IndexOf("0.113.1", StringComparison.Ordinal) < 0 &&
                   locEng[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpineReadbackBypass") + ".title"] == "Smoother animations (Spine)",
                "Consolidated, Regent and recommended option titles and hover wording exist in localization");
            foreach (var table in new[] { locZhs, locZht, locEng }) {
                foreach (string key in new string[] { "Recommended", "Optional", "EnableRecommended", "EnableRecommendedAction", "EnablePreloadGcThrottle", "EnableExclusiveFullscreen" }) {
                    string slug = testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify(key);
                    Assert(!string.IsNullOrEmpty(table[slug + ".title"]), "Quick setup translation for " + key);
                }
                Assert(!table.ContainsKey(testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("Experimental") + ".title"),
                    "No stale experimental section");
            }

            string spineKey = testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableSpineReadbackBypass") + ".title";
            Assert(PerfModConfig.BuildLocalizedEntries(testPrefix, "zhs", true)[spineKey].Contains("本次未生效") &&
                   PerfModConfig.BuildLocalizedEntries(testPrefix, "zht", true)[spineKey].Contains("本次未生效") &&
                   PerfModConfig.BuildLocalizedEntries(testPrefix, "eng", true)[spineKey].Contains("inactive this session"),
                   "Requested Spine optimization reports a runtime fallback in the option title");

            // First-frame localization retry keeps NeedsLocalizationHook/hookedFlag=false until settings_ui actually merges
            object retryTable1 = new object();
            object retryTable2 = new object();
            object lastTableRef = null;
            bool hookedFlag = false;
            int getCallCount = 0;
            int mergeCount = 0;
            bool mergedNull = PerfModConfig.TryMergeSettingsTableOnce(
                false,
                () => { getCallCount++; return null; },
                _ => mergeCount++,
                ref lastTableRef,
                ref hookedFlag);
            Assert(!mergedNull && !hookedFlag && lastTableRef == null && mergeCount == 0 && getCallCount == 1,
                "Missing settings_ui table must keep hookedFlag=false so next frame retries");

            bool threwRetry = false;
            try {
                PerfModConfig.TryMergeSettingsTableOnce(
                    false,
                    () => { getCallCount++; throw new InvalidOperationException("settings_ui not ready"); },
                    _ => mergeCount++,
                    ref lastTableRef,
                    ref hookedFlag);
            } catch { threwRetry = true; }
            Assert(threwRetry && !hookedFlag && lastTableRef == null && mergeCount == 0,
                "Throwing getTable must keep hookedFlag=false so next frame retries");

            bool mergedReady = PerfModConfig.TryMergeSettingsTableOnce(
                false,
                () => { getCallCount++; return retryTable1; },
                _ => mergeCount++,
                ref lastTableRef,
                ref hookedFlag);
            Assert(mergedReady && hookedFlag && object.ReferenceEquals(lastTableRef, retryTable1) && mergeCount == 1,
                "Successful settings_ui merge flips hookedFlag=true");

            bool mergedSame = PerfModConfig.TryMergeSettingsTableOnce(
                false,
                () => { getCallCount++; return retryTable1; },
                _ => mergeCount++,
                ref lastTableRef,
                ref hookedFlag);
            Assert(!mergedSame && hookedFlag && mergeCount == 1,
                "Same settings_ui table reference skips redundant merge when force=false");

            bool mergedNewTable = PerfModConfig.TryMergeSettingsTableOnce(
                false,
                () => { getCallCount++; return retryTable2; },
                _ => mergeCount++,
                ref lastTableRef,
                ref hookedFlag);
            Assert(mergedNewTable && hookedFlag && object.ReferenceEquals(lastTableRef, retryTable2) && mergeCount == 2,
                "Replaced settings_ui table (locale switch) triggers re-merge cleanly");

            // UI toggle EnableSpineReadbackBypass maps directly to bypass; env/local cfg still override cleanly
            string oldPocEnv = Environment.GetEnvironmentVariable("STS2_SPINE_PTRCALL_POC");
            string oldPocModeEnv = Environment.GetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE");
            try {
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", null);
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE", null);
                CompatConfig.ResetDefaults();

                CompatConfig.ApplyExternalValues("UiBypassOn", true, true, true, true, true, false, true, true, false, false, true, true, true, false, true, true, false, false, false, false, false, false);
                Assert(CompatConfig.EnableSpinePtrcallPoc && CompatConfig.SpinePtrcallPocMode == "bypass",
                    "BaseLib UI EnableSpineReadbackBypass=true enables Spine bypass mode directly");

                CompatConfig.ApplyExternalValues("UiBypassOff", true, true, true, true, true, false, true, true, false, false, true, true, true, false, true, false, false, false, false, false, false, false);
                Assert(!CompatConfig.EnableSpinePtrcallPoc && CompatConfig.SpinePtrcallPocMode == "passthrough",
                    "BaseLib UI EnableSpineReadbackBypass=false keeps Spine PoC off cleanly");

                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", "0");
                CompatConfig.ApplyExternalValues("UiBypassOnEnvOff", true, true, true, true, true, false, true, true, false, false, true, true, true, false, true, true, false, false, false, false, false, false);
                Assert(!CompatConfig.EnableSpinePtrcallPoc, "Env STS2_SPINE_PTRCALL_POC=0 overrides BaseLib UI toggle");

                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", "1");
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE", "passthrough");
                CompatConfig.ApplyExternalValues("UiBypassOnEnvPassthrough", true, true, true, true, true, false, true, true, false, false, true, true, true, false, true, true, false, false, false, false, false, false);
                Assert(CompatConfig.EnableSpinePtrcallPoc && CompatConfig.SpinePtrcallPocMode == "passthrough",
                    "Env STS2_SPINE_PTRCALL_POC_MODE=passthrough overrides BaseLib UI bypass mode");

                int pocApp, pocIgn;
                CompatConfig.ApplyConfigLines(new string[] { "EnableSpinePtrcallPoc=true", "SpinePtrcallPocMode=bypass" }, out pocApp, out pocIgn);
                Assert(pocApp == 2 && pocIgn == 0 && CompatConfig.EnableSpinePtrcallPoc && CompatConfig.SpinePtrcallPocMode == "bypass",
                    "Local cfg overrides both env and BaseLib UI");
            } finally {
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC", oldPocEnv);
                Environment.SetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_MODE", oldPocModeEnv);
                CompatConfig.ResetDefaults();
            }
            Assert(locZhs[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCrashDiagnostics") + ".hover.desc"].IndexOf("立即生效", StringComparison.Ordinal) >= 0 &&
                   locZht[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCrashDiagnostics") + ".hover.desc"].IndexOf("立即生效", StringComparison.Ordinal) >= 0 &&
                   locEng[testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCrashDiagnostics") + ".hover.desc"].IndexOf("Takes effect immediately", StringComparison.Ordinal) >= 0,
                "Crash diagnostics hover indicates immediate effect across zhs/zht/eng");
            string[] subDiagProps = new string[] {
                "EnableDetailedHitchTrace",
                "EnableVanillaTelemetry",
                "EnableCombatSolverTelemetry",
                "EnableClrGcTelemetry",
                "EnableCombatPerfTelemetry"
            };
            for (int i = 0; i < subDiagProps.Length; i++) {
                string subSlug = testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify(subDiagProps[i]);
                Assert(locZhs[subSlug + ".hover.desc"].StartsWith("需先开启故障排查日志", StringComparison.Ordinal) &&
                       locZht[subSlug + ".hover.desc"].StartsWith("需先開啟故障排查日誌", StringComparison.Ordinal),
                    "Sub-diagnostic hover aligns with EnableBasicDiagnostics title: " + subDiagProps[i]);
            }
            Assert(locZhs["STS2PERFCOMPATFIX.mod_title"] == "综合模组优化" &&
                   locZht["STS2PERFCOMPATFIX.mod_title"] == "綜合模組優化" &&
                   locEng["STS2PERFCOMPATFIX.mod_title"] == "STS2 Perf & Compat Fix",
                "ModTitle localized across zhs/zht/eng without bare keys");
            foreach (KeyValuePair<string, string> kv in locEng) {
                Assert(kv.Key.StartsWith("STS2PERFCOMPATFIX", StringComparison.Ordinal),
                    "Localization key must be scoped with mod prefix: " + kv.Key);
                Assert(!string.IsNullOrWhiteSpace(kv.Value), "Empty localized text for " + kv.Key);
                if (kv.Key.EndsWith(".hover.desc", StringComparison.Ordinal) &&
                    kv.Key != testPrefix + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCrashDiagnostics") + ".hover.desc") {
                    Assert(kv.Value.IndexOf("Restart required", StringComparison.Ordinal) >= 0,
                        "English option hover must specify Restart required: " + kv.Key);
                }
            }
        }

        private static void TestBetaLegacyConfigMigration() {
            string tmpDir = Path.Combine(Path.GetTempPath(), "sts2_migrate_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try {
                // 1. Missing file -> no-op
                string note;
                string pMissing = Path.Combine(tmpDir, "missing.cfg");
                Assert(!PerfModConfig.MigrateLegacyUserConfigFile(pMissing, out note) && note == "MissingFile", "Missing cfg skipped");

                // 2. Both legacy True + unrelated key preserved
                string p1 = Path.Combine(tmpDir, "both_true.cfg");
                File.WriteAllText(p1, "{\n  \"EnableSpirePokerFxWarmup\": \"True\",\n  \"EnableSpirePokerAdapter\": \"True\",\n  \"EnableBasicDiagnostics\": \"True\"\n}");
                Assert(PerfModConfig.MigrateLegacyUserConfigFile(p1, out note) && note == "MigratedTrue", "Both true migrates to True");
                Assert(File.Exists(p1 + ".bak"), "Backup .bak created before migration write");
                Dictionary<string, string> d1 = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p1));
                Assert(d1["EnableSpirePokerOptimization"] == "True" && d1["EnableBasicDiagnostics"] == "True" &&
                       !d1.ContainsKey("EnableSpirePokerFxWarmup") && !d1.ContainsKey("EnableSpirePokerAdapter"),
                    "Legacy keys consolidated cleanly while preserving other keys");
                // Idempotent second run
                Assert(!PerfModConfig.MigrateLegacyUserConfigFile(p1, out note) && note == "AlreadyMigrated", "Repeat migration is idempotent");

                // 3. Explicit False on FxWarmup only -> False preserved
                string p2 = Path.Combine(tmpDir, "warm_false.cfg");
                File.WriteAllText(p2, "{\n  \"EnableSpirePokerFxWarmup\": \"False\",\n  \"EnableSpirePokerAdapter\": \"True\"\n}");
                Assert(PerfModConfig.MigrateLegacyUserConfigFile(p2, out note) && note == "ExplicitFalsePreserved", "Warmup False preserved");
                Dictionary<string, string> d2 = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p2));
                Assert(d2["EnableSpirePokerOptimization"] == "False", "Migrated optimization flag is False");

                // 4. Explicit False on Adapter only (Warmup missing) -> False preserved
                string p3 = Path.Combine(tmpDir, "adapt_false_only.cfg");
                File.WriteAllText(p3, "{\n  \"EnableSpirePokerAdapter\": \"False\"\n}");
                Assert(PerfModConfig.MigrateLegacyUserConfigFile(p3, out note) && note == "ExplicitFalsePreserved", "Single adapter False preserved");
                Dictionary<string, string> d3 = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p3));
                Assert(d3["EnableSpirePokerOptimization"] == "False", "Single adapter False yields False");

                // 5. Single FxWarmup True (Adapter missing) -> True
                string p4 = Path.Combine(tmpDir, "warm_true_only.cfg");
                File.WriteAllText(p4, "{\n  \"EnableSpirePokerFxWarmup\": \"True\"\n}");
                Assert(PerfModConfig.MigrateLegacyUserConfigFile(p4, out note) && note == "MigratedTrue", "Single warmup True migrates True");

                // 6. Existing valid new key + conflicting old keys -> new key wins (no overwrite)
                string p5 = Path.Combine(tmpDir, "both_exist.cfg");
                File.WriteAllText(p5, "{\n  \"EnableSpirePokerOptimization\": \"False\",\n  \"EnableSpirePokerFxWarmup\": \"True\",\n  \"EnableSpirePokerAdapter\": \"True\"\n}");
                Assert(!PerfModConfig.MigrateLegacyUserConfigFile(p5, out note) && note == "AlreadyMigrated", "Existing new key wins over legacy keys");
                Dictionary<string, string> d5 = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p5));
                Assert(d5["EnableSpirePokerOptimization"] == "False", "Existing new key False preserved");

                // 7. Invalid legacy value fails closed with backup; corrupt JSON leaves backup intact
                string p6 = Path.Combine(tmpDir, "invalid_val.cfg");
                File.WriteAllText(p6, "{\n  \"EnableSpirePokerFxWarmup\": \"banana\"\n}");
                Assert(PerfModConfig.MigrateLegacyUserConfigFile(p6, out note) && note == "CorruptLegacyFailClosed", "Invalid legacy value fails closed");
                Assert(File.Exists(p6 + ".bak"), "Backup created for invalid legacy cfg");
                Dictionary<string, string> d6 = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(p6));
                Assert(d6["EnableSpirePokerOptimization"] == "False", "Invalid value does not silently enable True");

                string p7 = Path.Combine(tmpDir, "corrupt_json.cfg");
                File.WriteAllText(p7, "{ broken json");
                Assert(!PerfModConfig.MigrateLegacyUserConfigFile(p7, out note) && note.StartsWith("CorruptJson:", StringComparison.Ordinal), "Corrupt JSON handled safely");
                Assert(File.Exists(p7 + ".bak"), "Backup created for corrupt JSON");

                // 8. In-memory property default remains True for Restore Defaults
                Assert(PerfModConfig.EnableSpirePokerOptimization, "Static property default stays True");
            } finally {
                try { Directory.Delete(tmpDir, true); } catch {}
            }
        }

        public sealed class FakeInlinedScanTarget {
            public int ActualScans;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public int TinyFindChildren(string pattern, string type, bool recursive, bool owned) {
                ActualScans++;
                return ActualScans;
            }
        }

        public static class FakeScanHarness {
            internal static SpirePokerScanState Scans;

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            public static int BridgeFindChildren(FakeInlinedScanTarget target, string pattern, string type, bool recursive, bool owned) {
                bool known = pattern == "*" && type == "NCard" && recursive && !owned && Scans != null;
                if (known && Scans.CanSkip(System.Diagnostics.Stopwatch.GetTimestamp())) {
                    Scans.RecordSkipped();
                    return 0;
                }
                int res = target.TinyFindChildren(pattern, type, recursive, owned);
                if (known) Scans.RecordScan(System.Diagnostics.Stopwatch.GetTimestamp(), false);
                return res;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            public static int FakeTick(FakeInlinedScanTarget root) {
                return root.TinyFindChildren("*", "NCard", true, false);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            public static int FakeTickTwoCalls(FakeInlinedScanTarget root) {
                return root.TinyFindChildren("*", "NCard", true, false) + root.TinyFindChildren("*", "NCard", true, false);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            public static int FakeTickZeroCalls(FakeInlinedScanTarget root) {
                return root == null ? 0 : 1;
            }

            public static void DummyHook() { }

            public static IEnumerable<HarmonyLib.CodeInstruction> TranspileFakeTick(IEnumerable<HarmonyLib.CodeInstruction> instructions) {
                MethodInfo expected = typeof(FakeInlinedScanTarget).GetMethod("TinyFindChildren", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo replacement = typeof(FakeScanHarness).GetMethod("BridgeFindChildren", BindingFlags.Public | BindingFlags.Static);
                return SpirePokerAdapter.RewriteFindChildrenCalls(instructions, expected, replacement);
            }
        }

        private static void TestSpirePokerTranspilerInliningAndFailClosed() {
            // 1. Production bridge visibility & NoInlining contract
            Assert(typeof(SpirePokerScanBridge).IsPublic, "SpirePokerScanBridge must be public for dynamic cross-assembly calls");
            MethodInfo prodBridge = typeof(SpirePokerScanBridge).GetMethod("ThrottledFindChildren", BindingFlags.Public | BindingFlags.Static);
            Assert(prodBridge != null && prodBridge.IsPublic && prodBridge.IsStatic, "ThrottledFindChildren must be public static");
            Assert((prodBridge.GetMethodImplementationFlags() & MethodImplAttributes.NoInlining) != 0,
                "ThrottledFindChildren must carry MethodImplOptions.NoInlining");

            // 2. Production transpiler rewrites exact Godot.Node.FindChildren call while preserving labels & blocks
            MethodInfo nodeFind = typeof(Godot.Node).GetMethod(
                "FindChildren",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(string), typeof(string), typeof(bool), typeof(bool) },
                null
            );
            Assert(nodeFind != null, "Godot.Node.FindChildren(string,string,bool,bool) resolved");
            MethodInfo prodTranspiler = typeof(SpirePokerAdapter).GetMethod("CardFramesTickTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            Assert(prodTranspiler != null, "CardFramesTickTranspiler resolved");

            MethodInfo getEnumMethod = typeof(Godot.Collections.Array<Godot.Node>).GetMethod(
                "GetEnumerator",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );
            Assert(getEnumMethod != null, "Godot.Collections.Array<Node>.GetEnumerator() resolved");
            MethodInfo makeReadOnlyMethod = typeof(Godot.Collections.Array<Godot.Node>).GetMethod(
                "MakeReadOnly",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );
            Assert(makeReadOnlyMethod != null, "Godot.Collections.Array<Node>.MakeReadOnly() resolved");

            HarmonyLib.CodeInstruction ciCall = new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, nodeFind);
            System.Reflection.Emit.Label lbl = new System.Reflection.Emit.Label();
            HarmonyLib.ExceptionBlock blk = new HarmonyLib.ExceptionBlock(HarmonyLib.ExceptionBlockType.BeginExceptionBlock);
            ciCall.labels.Add(lbl);
            ciCall.blocks.Add(blk);

            List<HarmonyLib.CodeInstruction> synthetic = new List<HarmonyLib.CodeInstruction> {
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ldnull),
                ciCall,
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Nop),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, getEnumMethod),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Pop),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ret)
            };
            IEnumerable<HarmonyLib.CodeInstruction> rewrittenEnum = (IEnumerable<HarmonyLib.CodeInstruction>)prodTranspiler.Invoke(null, new object[] { synthetic });
            List<HarmonyLib.CodeInstruction> rewritten = new List<HarmonyLib.CodeInstruction>(rewrittenEnum);
            Assert(rewritten.Count == 6, "Synthetic IL length preserved");
            Assert(rewritten[1].opcode == System.Reflection.Emit.OpCodes.Call && object.Equals(rewritten[1].operand, prodBridge),
                "Node.FindChildren Callvirt rewritten to Call SpirePokerScanBridge.ThrottledFindChildren");
            Assert(rewritten[1].labels.Count == 1 && rewritten[1].blocks.Count == 1,
                "Original IL labels & exception blocks preserved on rewritten call");

            // Non-GetEnumerator consumers (e.g. Pop, Dispose, or labeled jump directly to GetEnumerator) must fail closed
            List<HarmonyLib.CodeInstruction> nonEnumConsumer = new List<HarmonyLib.CodeInstruction> {
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ldnull),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, nodeFind),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Pop),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ret)
            };
            bool threwNonEnum = false;
            try {
                new List<HarmonyLib.CodeInstruction>((IEnumerable<HarmonyLib.CodeInstruction>)prodTranspiler.Invoke(null, new object[] { nonEnumConsumer }));
            } catch (TargetInvocationException) {
                threwNonEnum = true;
            }
            Assert(threwNonEnum, "CardFramesTickTranspiler fails closed when FindChildren is not immediately consumed by GetEnumerator()");

            HarmonyLib.CodeInstruction labeledEnum = new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, getEnumMethod);
            labeledEnum.labels.Add(new System.Reflection.Emit.Label());
            List<HarmonyLib.CodeInstruction> labeledConsumer = new List<HarmonyLib.CodeInstruction> {
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ldnull),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Callvirt, nodeFind),
                labeledEnum,
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Pop),
                new HarmonyLib.CodeInstruction(System.Reflection.Emit.OpCodes.Ret)
            };
            bool threwLabeledEnum = false;
            try {
                new List<HarmonyLib.CodeInstruction>((IEnumerable<HarmonyLib.CodeInstruction>)prodTranspiler.Invoke(null, new object[] { labeledConsumer }));
            } catch (TargetInvocationException) {
                threwLabeledEnum = true;
            }
            Assert(threwLabeledEnum, "CardFramesTickTranspiler fails closed when GetEnumerator() has an incoming branch label");

            // 3. Real 0Harmony + .NET 9 RyuJIT inlining regression + fail-closed rollback
            Harmony h = new Harmony("sts2perf.sp.transpiler." + Guid.NewGuid().ToString("N"));
            try {
                PatchRegistry reg = new PatchRegistry(h);
                FakeScanHarness.Scans = new SpirePokerScanState(System.Diagnostics.Stopwatch.Frequency * 60L);

                MethodInfo mTick = typeof(FakeScanHarness).GetMethod("FakeTick", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mTwo = typeof(FakeScanHarness).GetMethod("FakeTickTwoCalls", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mZero = typeof(FakeScanHarness).GetMethod("FakeTickZeroCalls", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mFakeTrans = typeof(FakeScanHarness).GetMethod("TranspileFakeTick", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mDummyHook = typeof(FakeScanHarness).GetMethod("DummyHook", BindingFlags.Public | BindingFlags.Static);

                // Fail-closed on 0 matches & 2 matches, rolling back prior patch cleanly
                bool rollZeroOk = reg.InstallAdapter("SP_TestZero", delegate(List<AppliedHarmonyPatch> applied) {
                    if (!reg.TryPatchExact("SP_TestZero", "DummyHook", mDummyHook, true, typeof(void), Type.EmptyTypes, null, mDummyHook, null, applied))
                        return AdapterInstallResult.Failed;
                    if (!reg.TryTranspile("SP_TestZero", "FakeTickZero", mZero, mFakeTrans, applied))
                        return AdapterInstallResult.Failed;
                    return AdapterInstallResult.Completed;
                });
                Assert(!rollZeroOk && reg.GetAdapterState("SP_TestZero") == AdapterState.RolledBack,
                    "0-match transpiler fails closed and rolls back prior patch cleanly");

                bool rollTwoOk = reg.InstallAdapter("SP_TestTwo", delegate(List<AppliedHarmonyPatch> applied) {
                    if (!reg.TryTranspile("SP_TestTwo", "FakeTickTwo", mTwo, mFakeTrans, applied))
                        return AdapterInstallResult.Failed;
                    return AdapterInstallResult.Completed;
                });
                Assert(!rollTwoOk && reg.GetAdapterState("SP_TestTwo") == AdapterState.Failed,
                    "2-match transpiler fails closed");

                // Real 1-match transpiler on FakeTick calling AggressiveInlining TinyFindChildren
                bool installOk = reg.InstallAdapter("SP_TestLive", delegate(List<AppliedHarmonyPatch> applied) {
                    if (!reg.TryTranspile("SP_TestLive", "FakeTick", mTick, mFakeTrans, applied))
                        return AdapterInstallResult.Failed;
                    return AdapterInstallResult.Completed;
                });
                Assert(installOk && reg.GetAdapterState("SP_TestLive") == AdapterState.Completed,
                    "1-match transpiler installs cleanly via PatchRegistry");

                FakeInlinedScanTarget tgt = new FakeInlinedScanTarget();
                for (int i = 0; i < 15; i++) {
                    FakeScanHarness.FakeTick(tgt);
                }
                Assert(tgt.ActualScans == 1 && FakeScanHarness.Scans.ExecutedScans == 1 && FakeScanHarness.Scans.SkippedScans == 14,
                    "Transpiler defeats JIT inlining: 1 scan executed + 14 skipped (actual=" + tgt.ActualScans + ", exec=" + FakeScanHarness.Scans.ExecutedScans + ", skip=" + FakeScanHarness.Scans.SkippedScans + ")");

                FakeScanHarness.Scans.UseOriginal();
                for (int i = 0; i < 5; i++) {
                    FakeScanHarness.FakeTick(tgt);
                }
                Assert(tgt.ActualScans == 6 && FakeScanHarness.Scans.ExecutedScans == 6 && FakeScanHarness.Scans.SkippedScans == 14,
                    "Known functional filters always execute even after a previously cached empty query");
            } finally {
                h.UnpatchAll(h.Id);
                FakeScanHarness.Scans = null;
            }
        }

        internal static void VerifyWorkshopPackageDirectory(
            string pkgDir,
            string expectedDllSha256,
            string expectedHelperSha256 = null,
            string expectedPocDllSha256 = null,
            string expectedPocGdextSha256 = null) {
            if (string.IsNullOrEmpty(pkgDir) || !Directory.Exists(pkgDir)) {
                throw new InvalidOperationException("Package directory missing: " + (pkgDir ?? "(null)"));
            }
            if ((expectedPocDllSha256 == null) != (expectedPocGdextSha256 == null)) {
                throw new InvalidOperationException("Both expectedPocDllSha256 and expectedPocGdextSha256 must be provided together.");
            }
            bool hasPoc = expectedPocDllSha256 != null;
            if (hasPoc && expectedHelperSha256 == null) {
                throw new InvalidOperationException("5-file Spine PoC package verification requires expectedHelperSha256.");
            }
            string[] dirs = Directory.GetDirectories(pkgDir);
            if (dirs.Length != 0) {
                throw new InvalidOperationException("Package directory must not contain subdirectories, found " + dirs.Length);
            }
            string[] files = Directory.GetFiles(pkgDir);
            int expectedCount = hasPoc ? 5 : (expectedHelperSha256 == null ? 2 : 3);
            if (files.Length != expectedCount) {
                throw new InvalidOperationException("Package directory must contain exactly " + expectedCount + " files, found " + files.Length);
            }

            string dllPath = Path.Combine(pkgDir, "Sts2PerfCompatFix.dll");
            string jsonPath = Path.Combine(pkgDir, "Sts2PerfCompatFix.json");
            if (!File.Exists(dllPath) || !File.Exists(jsonPath)) {
                throw new InvalidOperationException("Expected Sts2PerfCompatFix.dll and Sts2PerfCompatFix.json in package directory.");
            }

            byte[] jsonBytes = File.ReadAllBytes(jsonPath);
            if (jsonBytes.Length >= 3 && jsonBytes[0] == 0xEF && jsonBytes[1] == 0xBB && jsonBytes[2] == 0xBF) {
                throw new InvalidOperationException("Sts2PerfCompatFix.json must be UTF-8 without BOM.");
            }
            string jsonText = System.Text.Encoding.UTF8.GetString(jsonBytes);
            System.Text.Json.JsonDocument doc = System.Text.Json.JsonDocument.Parse(jsonText);
            try {
                System.Text.Json.JsonElement root = doc.RootElement;
                string id = root.GetProperty("id").GetString();
                string name = root.GetProperty("name").GetString();
                string author = root.GetProperty("author").GetString();
                string version = root.GetProperty("version").GetString();
                bool hasPck = root.GetProperty("has_pck").GetBoolean();
                bool hasDll = root.GetProperty("has_dll").GetBoolean();
                if (id != "Sts2PerfCompatFix" || name != "综合模组优化" || author != "Marisa666" ||
                    version != CompatConfig.ModVersion || hasPck || !hasDll) {
                    throw new InvalidOperationException("Manifest metadata validation failed.");
                }
                MegaCrit.Sts2.Core.Debug.SemanticVersion parsedVer;
                if (!MegaCrit.Sts2.Core.Debug.SemanticVersion.TryFromString(version, out parsedVer)) {
                    throw new InvalidOperationException("STS2 SemanticVersion failed to parse manifest version: " + version);
                }
            } finally {
                doc.Dispose();
            }

            byte[] dllBytes = File.ReadAllBytes(dllPath);
            if (!string.IsNullOrEmpty(expectedDllSha256)) {
                byte[] hashBytes = System.Security.Cryptography.SHA256.HashData(dllBytes);
                string actualSha = BitConverter.ToString(hashBytes).Replace("-", string.Empty);
                if (!string.Equals(actualSha, expectedDllSha256, StringComparison.OrdinalIgnoreCase)) {
                    throw new InvalidOperationException("DLL SHA256 mismatch: expected=" + expectedDllSha256 + " actual=" + actualSha);
                }
            }

            var fs = new MemoryStream(dllBytes, false);
            try {
                System.Reflection.PortableExecutable.PEReader pe = new System.Reflection.PortableExecutable.PEReader(fs);
                try {
                    System.Collections.Immutable.ImmutableArray<System.Reflection.PortableExecutable.DebugDirectoryEntry> dbg = pe.ReadDebugDirectory();
                    for (int i = 0; i < dbg.Length; i++) {
                        System.Reflection.PortableExecutable.DebugDirectoryEntry entry = dbg[i];
                        if (entry.Type != System.Reflection.PortableExecutable.DebugDirectoryEntryType.Reproducible || entry.DataSize != 0) {
                            throw new InvalidOperationException("Unexpected PE Debug Directory entry: Type=" + entry.Type + " DataSize=" + entry.DataSize);
                        }
                    }
                    VerifyManagedText(dllBytes, pe);
                } finally {
                    pe.Dispose();
                }
            } finally {
                fs.Dispose();
            }
            if (expectedHelperSha256 != null) {
                VerifyCaptureHelper(pkgDir, dllBytes, expectedHelperSha256);
            }
            if (hasPoc) {
                VerifySpinePocArtifacts(pkgDir, dllBytes, expectedPocDllSha256, expectedPocGdextSha256);
            }
        }

        private static void VerifySpinePocArtifacts(string pkgDir, byte[] modBytes, string expectedPocDllSha256, string expectedPocGdextSha256) {
            string pocDllPath = Path.Combine(pkgDir, "Sts2SpinePtrcallPoc.dll");
            string pocGdextPath = Path.Combine(pkgDir, "Sts2SpinePtrcallPoc.gdextension");
            if (!File.Exists(pocDllPath) || !File.Exists(pocGdextPath)) {
                throw new InvalidOperationException("Expected Sts2SpinePtrcallPoc.dll and Sts2SpinePtrcallPoc.gdextension in 5-file package.");
            }

            byte[] pocBytes = File.ReadAllBytes(pocDllPath);
            string actualPocSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pocBytes));
            byte[] embeddedPocPin = System.Text.Encoding.Unicode.GetBytes(expectedPocDllSha256);
            if (!string.Equals(actualPocSha, expectedPocDllSha256, StringComparison.OrdinalIgnoreCase) ||
                System.MemoryExtensions.IndexOf(System.MemoryExtensions.AsSpan(modBytes), embeddedPocPin) < 0) {
                throw new InvalidOperationException("The packaged Spine PoC DLL and the managed SHA-256 pin must match.");
            }

            using (var stream = new MemoryStream(pocBytes))
            using (var pe = new System.Reflection.PortableExecutable.PEReader(stream)) {
                if (pe.PEHeaders.CoffHeader.Machine != System.Reflection.PortableExecutable.Machine.Amd64 ||
                    pe.HasMetadata || pe.ReadDebugDirectory().Length != 0) {
                    throw new InvalidOperationException("Sts2SpinePtrcallPoc.dll must be a Windows x64 native DLL with no debug directory.");
                }
            }
            VerifyTextClean(System.Text.Encoding.UTF8.GetString(pocBytes), "PocDllUTF8");
            VerifyTextClean(System.Text.Encoding.Unicode.GetString(pocBytes), "PocDllUTF16LE");

            VerifyGdextensionManifest(pocGdextPath, modBytes, expectedPocGdextSha256);
        }

        private static void VerifyGdextensionManifest(string gdextPath, byte[] modBytes, string expectedPocGdextSha256) {
            byte[] gdBytes = File.ReadAllBytes(gdextPath);
            if (gdBytes.Length >= 3 && gdBytes[0] == 0xEF && gdBytes[1] == 0xBB && gdBytes[2] == 0xBF) {
                throw new InvalidOperationException("Sts2SpinePtrcallPoc.gdextension must be UTF-8 without BOM.");
            }
            string actualGdSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(gdBytes));
            byte[] embeddedGdPin = System.Text.Encoding.Unicode.GetBytes(expectedPocGdextSha256);
            if (!string.Equals(actualGdSha, expectedPocGdextSha256, StringComparison.OrdinalIgnoreCase) ||
                System.MemoryExtensions.IndexOf(System.MemoryExtensions.AsSpan(modBytes), embeddedGdPin) < 0) {
                throw new InvalidOperationException("The packaged .gdextension manifest and the managed SHA-256 pin must match.");
            }
            string gdText = System.Text.Encoding.UTF8.GetString(gdBytes);
            VerifyTextClean(gdText, "GdextUTF8");

            var configSection = new Dictionary<string, string>(StringComparer.Ordinal);
            var librariesSection = new Dictionary<string, string>(StringComparer.Ordinal);
            string currentSection = string.Empty;
            string[] lines = gdText.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            foreach (string rawLine in lines) {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == ';' || line[0] == '#') {
                    continue;
                }
                if (line[0] == '[' && line[line.Length - 1] == ']' && line.Length >= 3) {
                    currentSection = line.Substring(1, line.Length - 2).Trim();
                    if (currentSection != "configuration" && currentSection != "libraries") {
                        throw new InvalidOperationException("Unexpected section in .gdextension: [" + currentSection + "]");
                    }
                    continue;
                }
                int eqIdx = line.IndexOf('=');
                if (eqIdx <= 0 || string.IsNullOrEmpty(currentSection)) {
                    throw new InvalidOperationException("Malformed INI line in .gdextension: " + line);
                }
                string key = line.Substring(0, eqIdx).Trim();
                string rawVal = line.Substring(eqIdx + 1).Trim();
                string val;
                if (rawVal.StartsWith("\"", StringComparison.Ordinal)) {
                    int closeQuote = rawVal.IndexOf('"', 1);
                    if (closeQuote <= 1) {
                        throw new InvalidOperationException("Unterminated quoted value in .gdextension for key: " + key);
                    }
                    string trailing = rawVal.Substring(closeQuote + 1).Trim();
                    if (trailing.Length > 0 && trailing[0] != ';' && trailing[0] != '#') {
                        throw new InvalidOperationException("Unexpected trailing tokens in .gdextension value for key: " + key);
                    }
                    val = rawVal.Substring(0, closeQuote + 1);
                } else {
                    int cmtIdx = rawVal.IndexOfAny(new[] { ';', '#' });
                    val = (cmtIdx >= 0 ? rawVal.Substring(0, cmtIdx) : rawVal).Trim();
                }
                Dictionary<string, string> targetMap = currentSection == "configuration" ? configSection : librariesSection;
                if (targetMap.ContainsKey(key)) {
                    throw new InvalidOperationException("Duplicate key '" + key + "' in [" + currentSection + "] of .gdextension.");
                }
                targetMap[key] = val;
            }

            string entrySym;
            if (!configSection.TryGetValue("entry_symbol", out entrySym) || entrySym != "\"sts2_spine_poc_entry\"") {
                throw new InvalidOperationException(".gdextension [configuration] must set entry_symbol = \"sts2_spine_poc_entry\".");
            }
            string compatMin;
            if (!configSection.TryGetValue("compatibility_minimum", out compatMin) || compatMin.Trim('"').Length == 0) {
                throw new InvalidOperationException(".gdextension [configuration] must specify non-empty compatibility_minimum.");
            }
            if (!librariesSection.ContainsKey("windows.release.x86_64") || !librariesSection.ContainsKey("windows.debug.x86_64")) {
                throw new InvalidOperationException(".gdextension [libraries] must specify windows.release.x86_64 and windows.debug.x86_64.");
            }
            foreach (KeyValuePair<string, string> kv in librariesSection) {
                if (kv.Value != "\"Sts2SpinePtrcallPoc.dll\"") {
                    throw new InvalidOperationException(".gdextension [libraries] key '" + kv.Key + "' has invalid target: " + kv.Value);
                }
            }
        }

        private static void VerifyCaptureHelper(string pkgDir, byte[] modBytes, string expectedSha256) {
            string path = Path.Combine(pkgDir, "Sts2CrashCapture.exe");
            byte[] helper = File.ReadAllBytes(path);
            string actualSha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(helper));
            byte[] embeddedPin = System.Text.Encoding.Unicode.GetBytes(expectedSha256);
            if (actualSha256 != expectedSha256 ||
                System.MemoryExtensions.IndexOf(System.MemoryExtensions.AsSpan(modBytes), embeddedPin) < 0) {
                throw new InvalidOperationException("The packaged capture helper and the managed SHA-256 pin must match.");
            }

            using (var stream = new MemoryStream(helper))
            using (var pe = new System.Reflection.PortableExecutable.PEReader(stream)) {
                if (pe.PEHeaders.CoffHeader.Machine != System.Reflection.PortableExecutable.Machine.Amd64 ||
                    pe.HasMetadata || pe.ReadDebugDirectory().Length != 0) {
                    throw new InvalidOperationException("The capture helper must be a Windows x64 native executable with no debug directory.");
                }
            }
        }

        // StandAloneSig contains only 2- or 4-byte indexes into #Blob. Two
        // consecutive rows (0x3A4D, 0x3A5C) can spell an ASCII drive prefix.
        // Mask just these indexes in the scan copy, never in the package or
        // its hash input. Keep the pointed-to blob heap and every string.
        private static void VerifyManagedText(byte[] image, System.Reflection.PortableExecutable.PEReader pe) {
            var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var table = System.Reflection.Metadata.Ecma335.TableIndex.StandAloneSig;
            var bytes = (byte[])image.Clone();
            int rows = System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount(metadata, table);
            if (rows > 0) {
                int start = System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableMetadataOffset(metadata, table);
                int width = System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowSize(metadata, table);
                if (width != 2 && width != 4) throw new BadImageFormatException("Unexpected signature index size");
                int count = checked(rows * width);
                if (start < 0 || start > pe.PEHeaders.MetadataSize - count) throw new BadImageFormatException("Invalid signature table");
                Array.Clear(bytes, checked(pe.PEHeaders.MetadataStartOffset + start), count);
            }
            VerifyTextClean(System.Text.Encoding.UTF8.GetString(bytes), "UTF8");
            VerifyTextClean(System.Text.Encoding.Unicode.GetString(bytes), "UTF16LE");
            VerifyTextClean(System.Text.Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1), "UTF16LE+1");
        }

        private static void TestManagedTextBoundaries() {
            using (var fs = File.OpenRead(typeof(Program).Assembly.Location))
            using (var pe = new System.Reflection.PortableExecutable.PEReader(fs)) {
                var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
                var table = System.Reflection.Metadata.Ecma335.TableIndex.StandAloneSig;
                int root = pe.PEHeaders.MetadataStartOffset;
                int at = root + System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableMetadataOffset(md, table);
                Assert(System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetTableRowCount(md, table) > 1, "Need two rows");
                byte[] sample = new byte[checked((int)fs.Length)];
                sample[at] = 0x4D; sample[at+1] = 0x3A; sample[at+2] = 0x5C; sample[at+3] = 0x3A;
                bool hit = false;
                try { VerifyTextClean(System.Text.Encoding.UTF8.GetString(sample), "raw"); }
                catch (InvalidOperationException) { hit = true; }
                Assert(hit, "Unstructured scan must reproduce the false match");
                VerifyManagedText(sample, pe);
                Assert(sample[at] == 0x4D && sample[at+2] == 0x5C, "Keep package input intact");
                foreach (var h in new[] { System.Reflection.Metadata.Ecma335.HeapIndex.String,
                    System.Reflection.Metadata.Ecma335.HeapIndex.UserString, System.Reflection.Metadata.Ecma335.HeapIndex.Blob }) {
                    int heap = root + System.Reflection.Metadata.Ecma335.MetadataReaderExtensions.GetHeapMetadataOffset(md, h);
                    for (int mode = 0; mode < 3; mode++) {
                        byte[] probe = (byte[])sample.Clone();
                        var enc = mode == 0 ? System.Text.Encoding.UTF8 : System.Text.Encoding.Unicode;
                        byte[] leak = enc.GetBytes(@"M:\build\test");
                        Array.Copy(leak, 0, probe, heap + (mode == 2 ? 1 : 0), leak.Length);
                        hit = false;
                        try { VerifyManagedText(probe, pe); } catch (InvalidOperationException) { hit = true; }
                        Assert(hit, "Missing real path in heap " + h + " mode " + mode);
                    }
                }
            }
        }

        private static void VerifyTextClean(string text, string encodingLabel) {
            if (string.IsNullOrEmpty(text)) return;
            string[] patterns = new string[] {
                @"[A-Za-z]:\\",
                @"\\\\[A-Za-z0-9._\$-]+\\",
                @"\.pdb",
                @"RSDS"
            };
            for (int i = 0; i < patterns.Length; i++) {
                System.Text.RegularExpressions.Match m = System.Text.RegularExpressions.Regex.Match(text, patterns[i]);
                if (m.Success) {
                    throw new InvalidOperationException("Sensitive pattern '" + patterns[i] + "' matched in " + encodingLabel + ": " + m.Value);
                }
            }

            string user = Environment.UserName;
            if (!string.IsNullOrWhiteSpace(user)) {
                string trimmedUser = user.Trim();
                string[] userFragments = new string[] {
                    @"Users\" + trimmedUser,
                    "Users/" + trimmedUser
                };
                for (int i = 0; i < userFragments.Length; i++) {
                    if (text.IndexOf(userFragments[i], StringComparison.OrdinalIgnoreCase) >= 0) {
                        throw new InvalidOperationException("Sensitive user-path literal matched in " + encodingLabel + ": " + userFragments[i]);
                    }
                }
            }

            string extraEnv = Environment.GetEnvironmentVariable("STS2_EXTRA_SENSITIVE_PATTERNS");
            if (!string.IsNullOrWhiteSpace(extraEnv)) {
                string[] extras = extraEnv.Split(';');
                for (int i = 0; i < extras.Length; i++) {
                    string lit = extras[i] != null ? extras[i].Trim() : string.Empty;
                    if (lit.Length == 0) continue;
                    if (text.IndexOf(lit, StringComparison.OrdinalIgnoreCase) >= 0) {
                        throw new InvalidOperationException("Sensitive custom literal matched in " + encodingLabel + ": " + lit);
                    }
                }
            }
        }

        private static void TestWorkshopPackageHygieneGate() {
            string tmpDir = Path.Combine(Path.GetTempPath(), "sts2_pkg_gate_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try {
                string cleanJson = "{\n  \"id\": \"Sts2PerfCompatFix\",\n  \"name\": \"综合模组优化\",\n  \"author\": \"Marisa666\",\n  \"version\": \"" + CompatConfig.ModVersion + "\",\n  \"has_pck\": false,\n  \"has_dll\": true\n}\n";
                System.Text.UTF8Encoding noBom = new System.Text.UTF8Encoding(false);
                System.Text.UTF8Encoding withBom = new System.Text.UTF8Encoding(true);

                // Case 1: UTF-8 BOM JSON rejected
                string dBom = Path.Combine(tmpDir, "bom");
                Directory.CreateDirectory(dBom);
                File.WriteAllText(Path.Combine(dBom, "Sts2PerfCompatFix.json"), cleanJson, withBom);
                File.WriteAllBytes(Path.Combine(dBom, "Sts2PerfCompatFix.dll"), new byte[] { 0, 1, 2 });
                bool threwBom = false;
                try { VerifyWorkshopPackageDirectory(dBom, null); } catch { threwBom = true; }
                Assert(threwBom, "Package gate rejects UTF-8 BOM manifest");

                // Case 2: UTF-16LE local path rejected
                string utf16Leak = "F:\\secret\\user";
                bool threwUtf16 = false;
                try { VerifyTextClean(utf16Leak, "UTF16LE"); } catch { threwUtf16 = true; }
                Assert(threwUtf16, "Dual-encoding scanner detects drive path in UTF-16LE");

                // Case 3: UNC path rejected
                bool threwUnc = false;
                try { VerifyTextClean("\\\\WORKSTATION-01\\share\\mod", "UTF8"); } catch { threwUnc = true; }
                Assert(threwUnc, "Dual-encoding scanner detects UNC path");

                // Case 4: Extra file rejected
                string dExtra = Path.Combine(tmpDir, "extra");
                Directory.CreateDirectory(dExtra);
                File.WriteAllText(Path.Combine(dExtra, "Sts2PerfCompatFix.json"), cleanJson, noBom);
                File.WriteAllBytes(Path.Combine(dExtra, "Sts2PerfCompatFix.dll"), new byte[] { 0 });
                File.WriteAllText(Path.Combine(dExtra, "Sts2PerfCompatFix.pdb"), "pdb");
                bool threwExtra = false;
                try { VerifyWorkshopPackageDirectory(dExtra, null); } catch { threwExtra = true; }
                Assert(threwExtra, "Package gate rejects extra files (.pdb/.deps/.cfg)");

                // Case 5: DLL carrying CodeView PDB debug directory (e.g. test runner assembly itself) rejected
                string testAsmLoc = typeof(Program).Assembly.Location;
                if (!string.IsNullOrEmpty(testAsmLoc) && File.Exists(testAsmLoc)) {
                    string dCv = Path.Combine(tmpDir, "codeview");
                    Directory.CreateDirectory(dCv);
                    File.WriteAllText(Path.Combine(dCv, "Sts2PerfCompatFix.json"), cleanJson, noBom);
                    File.Copy(testAsmLoc, Path.Combine(dCv, "Sts2PerfCompatFix.dll"), true);
                    bool threwCv = false;
                    try { VerifyWorkshopPackageDirectory(dCv, null); } catch { threwCv = true; }
                    Assert(threwCv, "Package gate rejects DLL with CodeView/PDB debug directory");
                }

                // Case 6: 5-file package rejects extra .cfg file (6 files)
                string d5ExtraCfg = Path.Combine(tmpDir, "five_with_cfg");
                Directory.CreateDirectory(d5ExtraCfg);
                File.WriteAllText(Path.Combine(d5ExtraCfg, "Sts2PerfCompatFix.json"), cleanJson, noBom);
                File.WriteAllBytes(Path.Combine(d5ExtraCfg, "Sts2PerfCompatFix.dll"), new byte[] { 0 });
                File.WriteAllBytes(Path.Combine(d5ExtraCfg, "Sts2CrashCapture.exe"), new byte[] { 1 });
                File.WriteAllBytes(Path.Combine(d5ExtraCfg, "Sts2SpinePtrcallPoc.dll"), new byte[] { 2 });
                File.WriteAllText(Path.Combine(d5ExtraCfg, "Sts2SpinePtrcallPoc.gdextension"), "windows.release.x86_64 = \"Sts2SpinePtrcallPoc.dll\"\n", noBom);
                File.WriteAllText(Path.Combine(d5ExtraCfg, "Sts2PerfCompatFix.cfg"), "EnableSpinePtrcallPoc=true\n", noBom);
                bool threw5Cfg = false;
                try { VerifyWorkshopPackageDirectory(d5ExtraCfg, null, "00", "11", "22"); } catch { threw5Cfg = true; }
                Assert(threw5Cfg, "5-file package gate rejects extra .cfg file");

                // Case 7: .gdextension strict INI parser rejects BOM, subdir paths, and unexpected.dll even when comment contains valid name
                string gdGoodText = "[configuration]\nentry_symbol = \"sts2_spine_poc_entry\"\ncompatibility_minimum = \"4.1\"\n[libraries]\nwindows.release.x86_64 = \"Sts2SpinePtrcallPoc.dll\"\nwindows.debug.x86_64 = \"Sts2SpinePtrcallPoc.dll\"\n";
                string gdShaGood = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(noBom.GetBytes(gdGoodText)));
                byte[] fakeModWithPin = System.Text.Encoding.Unicode.GetBytes("PIN:" + gdShaGood);
                string gdPathGood = Path.Combine(tmpDir, "good.gdextension");
                File.WriteAllText(gdPathGood, gdGoodText, noBom);
                VerifyGdextensionManifest(gdPathGood, fakeModWithPin, gdShaGood);

                string gdPathBom = Path.Combine(tmpDir, "bom.gdextension");
                File.WriteAllText(gdPathBom, gdGoodText, withBom);
                bool threwGdBom = false;
                try { VerifyGdextensionManifest(gdPathBom, fakeModWithPin, gdShaGood); } catch { threwGdBom = true; }
                Assert(threwGdBom, ".gdextension gate rejects UTF-8 BOM");

                string gdAbsText = "[configuration]\nentry_symbol = \"sts2_spine_poc_entry\"\ncompatibility_minimum = \"4.1\"\n[libraries]\nwindows.release.x86_64 = \"sub/Sts2SpinePtrcallPoc.dll\"\nwindows.debug.x86_64 = \"Sts2SpinePtrcallPoc.dll\"\n";
                string gdShaAbs = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(noBom.GetBytes(gdAbsText)));
                byte[] fakeModAbsPin = System.Text.Encoding.Unicode.GetBytes("PIN:" + gdShaAbs);
                string gdPathAbs = Path.Combine(tmpDir, "rel_subdir.gdextension");
                File.WriteAllText(gdPathAbs, gdAbsText, noBom);
                bool threwGdAbs = false;
                try { VerifyGdextensionManifest(gdPathAbs, fakeModAbsPin, gdShaAbs); } catch { threwGdAbs = true; }
                Assert(threwGdAbs, ".gdextension gate rejects relative subdir or absolute DLL path");

                string gdCommentTrickText = "[configuration]\nentry_symbol = \"sts2_spine_poc_entry\"\ncompatibility_minimum = \"4.1\"\n\n[libraries]\n; \"Sts2SpinePtrcallPoc.dll\"\nwindows.release.x86_64 = \"unexpected.dll\"\nwindows.debug.x86_64 = \"Sts2SpinePtrcallPoc.dll\"\n";
                string gdShaTrick = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(noBom.GetBytes(gdCommentTrickText)));
                byte[] fakeModTrickPin = System.Text.Encoding.Unicode.GetBytes("PIN:" + gdShaTrick);
                string gdPathTrick = Path.Combine(tmpDir, "comment_trick.gdextension");
                File.WriteAllText(gdPathTrick, gdCommentTrickText, noBom);
                bool threwGdTrick = false;
                try { VerifyGdextensionManifest(gdPathTrick, fakeModTrickPin, gdShaTrick); } catch { threwGdTrick = true; }
                Assert(threwGdTrick, ".gdextension gate rejects unexpected.dll even when comment mentions Sts2SpinePtrcallPoc.dll");
            } finally {
                try { Directory.Delete(tmpDir, true); } catch {}
            }
        }

        private sealed class FakeRenderingInfoProvider : IRenderingInfoProvider {
            public bool Succeed = true;
            public RenderingPipelineSnapshot NextSnapshot;

            public bool TryCapture(out RenderingPipelineSnapshot snapshot) {
                snapshot = NextSnapshot;
                return Succeed;
            }
        }

        private sealed class FakeSharedPreloadHost : ISharedPreloadHost {
            public readonly HashSet<string> Existing = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> Cached = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, SharedPreloadStatus> Statuses = new Dictionary<string, SharedPreloadStatus>(StringComparer.Ordinal);
            public readonly HashSet<string> RequestFail = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> GetThrows = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> GetThrowsBeforeConsuming = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> UnexpectedTypes = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> OutstandingRequests = new HashSet<string>(StringComparer.Ordinal);
            public readonly List<string> RequestedPaths = new List<string>();
            public readonly List<string> LoadThreadedGetPaths = new List<string>();
            public readonly HashSet<object> ValidObjects = new HashSet<object>();
            public readonly HashSet<object> ExpectedVisualObjects = new HashSet<object>();
            public int TrialCharge = 2048;
            public int TrialChecks;
            public int TrialTextureKiB(string path,object obj) {
                TrialChecks++;
                return TrialCharge;
            }
            public readonly Dictionary<object, long> ObjectBytes = new Dictionary<object, long>();
            public readonly Dictionary<string, long> PerPathResourceBytes = new Dictionary<string, long>(StringComparer.Ordinal);
            public long DefaultResourceBytes = 4096L;
            public int CheckCalls;
            public long NowTicks = 1000L;
            public long StepTicksPerCall = 0L;

            public bool FileExists(string path) {
                CheckCalls++;
                return Existing.Contains(path);
            }
            public bool HasCached(string path) {
                CheckCalls++;
                return Cached.Contains(path);
            }
            public SharedPreloadStatus GetThreadLoadStatus(string path) {
                CheckCalls++;
                SharedPreloadStatus st;
                return Statuses.TryGetValue(path, out st) ? st : SharedPreloadStatus.InvalidResource;
            }
            public bool RequestThreadedLoad(string path) {
                RequestedPaths.Add(path);
                if (RequestFail.Contains(path)) return false;
                OutstandingRequests.Add(path);
                Statuses[path] = SharedPreloadStatus.InProgress;
                return true;
            }
            public object LoadThreadedGet(string path) {
                LoadThreadedGetPaths.Add(path);
                if (GetThrowsBeforeConsuming.Contains(path)) {
                    throw new InvalidOperationException("Simulated pre-consume LoadThreadedGet error for " + path);
                }
                OutstandingRequests.Remove(path);
                if (GetThrows.Contains(path)) {
                    throw new InvalidOperationException("Simulated LoadThreadedGet error for " + path);
                }
                SharedPreloadStatus st;
                if (Statuses.TryGetValue(path, out st) && st == SharedPreloadStatus.Failed) {
                    return null;
                }
                object obj = new object();
                ValidObjects.Add(obj);
                if (!UnexpectedTypes.Contains(path)) {
                    ExpectedVisualObjects.Add(obj);
                }
                long pathBytes;
                ObjectBytes[obj] = PerPathResourceBytes.TryGetValue(path, out pathBytes) ? pathBytes : DefaultResourceBytes;
                Cached.Add(path);
                return obj;
            }
            public bool IsValidInstance(object obj) {
                return obj != null && ValidObjects.Contains(obj);
            }
            public bool IsExpectedVisualResource(object obj) {
                return obj != null && ExpectedVisualObjects.Contains(obj);
            }
            public long EstimateResourceBytes(object obj) {
                long b;
                return obj != null && ObjectBytes.TryGetValue(obj, out b) ? b : 0L;
            }
            public long GetTimestamp() {
                NowTicks += StepTicksPerCall;
                return NowTicks;
            }
        }

        private static void TestP1P2CompatConfigDefaultsAndEnv() {
            string oldTel = Environment.GetEnvironmentVariable("STS2_COMBAT_PERF_TEL");
            string oldPre = Environment.GetEnvironmentVariable("STS2_SHARED_VISUAL_PRELOAD");
            string oldMode = Environment.GetEnvironmentVariable("STS2_SHARED_PRELOAD_MODE");
            string oldHmc = Environment.GetEnvironmentVariable("STS2_HARMONY_MODULE_CACHE");
            string oldChc = Environment.GetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY");
            string oldSpa = Environment.GetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG");
            string oldCps = Environment.GetEnvironmentVariable("STS2_COMBAT_PLAYERS_SNAPSHOT");
            string oldRfl = Environment.GetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP");
            string oldRfm = Environment.GetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE");
            string oldSna = Environment.GetEnvironmentVariable("STS2_GODOT_STRINGNAME_ASCII");
            try {
                Environment.SetEnvironmentVariable("STS2_COMBAT_PERF_TEL", null);
                Environment.SetEnvironmentVariable("STS2_SHARED_VISUAL_PRELOAD", null);
                Environment.SetEnvironmentVariable("STS2_SHARED_PRELOAD_MODE", null);
                Environment.SetEnvironmentVariable("STS2_HARMONY_MODULE_CACHE", null);
                Environment.SetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY", null);
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", null);
                Environment.SetEnvironmentVariable("STS2_COMBAT_PLAYERS_SNAPSHOT", null);
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP", null);
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE", null);
                Environment.SetEnvironmentVariable("STS2_GODOT_STRINGNAME_ASCII", null);
                CompatConfig.ResetDefaults();

                Assert(!CompatConfig.EnableCombatPerfTelemetry, "EnableCombatPerfTelemetry defaults false");
                Assert(!CompatConfig.EnableSharedVisualPreload, "EnableSharedVisualPreload defaults false");
                Assert(CompatConfig.EnableHarmonyModuleCache, "EnableHarmonyModuleCache defaults true");
                Assert(CompatConfig.EnableCombatHookCapacity, "EnableCombatHookCapacity defaults true");
                Assert(CompatConfig.EnableSpirePokerAsyncLog, "EnableSpirePokerAsyncLog defaults true under beta.5 SpirePoker master");
                Assert(CompatConfig.EnableCombatPlayersSnapshot, "EnableCombatPlayersSnapshot defaults true under beta.5 CombatAlloc master");
                Assert(CompatConfig.EnableRegentFontLookup, "EnableRegentFontLookup defaults true");
                Assert(CompatConfig.RegentFontLookupMode == "SlashAndChildIndex", "RegentFontLookupMode defaults SlashAndChildIndex");
                Assert(CompatConfig.EnableGodotStringNameAsciiFastPath, "EnableGodotStringNameAsciiFastPath defaults true");
                Assert(CompatConfig.SharedVisualPreloadMode == "ActiveCombatCards", "SharedVisualPreloadMode defaults ActiveCombatCards");

                // BaseLib UI external toggles work independently and obey BasicDiag master gate for telemetry.
                CompatConfig.ApplyExternalValues("BaseLibUiExpOnly", true, true, true, true, true, true, true, true, true, true, true, true, false, false, false, false, false, true);
                Assert(CompatConfig.EnableSharedVisualPreload, "BaseLib UI toggle can enable SharedVisualPreload cleanly");
                Assert(CompatConfig.EnableHarmonyModuleCache, "BaseLib UI toggle can enable HarmonyModuleCache cleanly");
                Assert(CompatConfig.EnableCombatHookCapacity, "BaseLib UI toggle can enable CombatHookCapacity cleanly");
                Assert(CompatConfig.EnableSpirePokerAsyncLog, "BaseLib UI toggle can enable SpirePokerAsyncLog cleanly");
                Assert(CompatConfig.EnableCombatPlayersSnapshot, "BaseLib UI toggle can enable CombatPlayersSnapshot cleanly");
                Assert(CompatConfig.EnableRegentFontLookup, "BaseLib UI toggle can enable RegentFontLookup cleanly");
                Assert(CompatConfig.EnableGodotStringNameAsciiFastPath, "BaseLib UI toggle can enable GodotStringNameAsciiFastPath cleanly");
                Assert(!CompatConfig.EnableCombatPerfTelemetry, "Master gate keeps BaseLib CombatPerfTelemetry OFF when BasicDiag=false");

                CompatConfig.ApplyExternalValues("BaseLibUiBothOn", true, true, true, true, true, true, false, false, false, false, false, false, true, false, false, false, false, true);
                Assert(CompatConfig.EnableCombatPerfTelemetry, "BaseLib UI toggle enables CombatPerfTelemetry when BasicDiag=true");
                Assert(!CompatConfig.EnableHarmonyModuleCache, "BaseLib UI toggle can disable HarmonyModuleCache independently");
                Assert(!CompatConfig.EnableCombatHookCapacity, "BaseLib UI toggle can disable CombatHookCapacity independently");
                Assert(!CompatConfig.EnableSpirePokerAsyncLog, "BaseLib UI toggle can disable SpirePokerAsyncLog independently");
                Assert(!CompatConfig.EnableCombatPlayersSnapshot, "BaseLib UI toggle can disable CombatPlayersSnapshot independently");
                Assert(!CompatConfig.EnableRegentFontLookup, "BaseLib UI toggle can disable RegentFontLookup independently");
                Assert(!CompatConfig.EnableGodotStringNameAsciiFastPath, "BaseLib UI toggle can disable GodotStringNameAsciiFastPath independently");

                CompatConfig.ResetDefaults();

                Environment.SetEnvironmentVariable("STS2_COMBAT_PERF_TEL", "1");
                Environment.SetEnvironmentVariable("STS2_SHARED_VISUAL_PRELOAD", "1");
                Environment.SetEnvironmentVariable("STS2_SHARED_PRELOAD_MODE", "ActiveCombatCards");
                Environment.SetEnvironmentVariable("STS2_HARMONY_MODULE_CACHE", "1");
                Environment.SetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY", "1");
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", "1");
                Environment.SetEnvironmentVariable("STS2_COMBAT_PLAYERS_SNAPSHOT", "1");
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP", "1");
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE", "SlashOnly");
                Environment.SetEnvironmentVariable("STS2_GODOT_STRINGNAME_ASCII", "1");

                // With BasicDiag OFF, CombatPerfTel must remain master-gated OFF; SpirePoker master ON activates SpirePokerAsyncLog,
                // while CombatAlloc master OFF keeps CombatHookCapacity & CombatPlayersSnapshot master-gated OFF.
                CompatConfig.ApplyExternalValues("TestOff", true, true, true, true, true, false, false, false, false, false);
                Assert(!CompatConfig.EnableCombatPerfTelemetry, "Master gate keeps CombatPerfTel OFF when BasicDiag=false");
                Assert(CompatConfig.EnableSharedVisualPreload, "SharedVisualPreload activates via env even when BasicDiag=false");
                Assert(CompatConfig.EnableHarmonyModuleCache, "HarmonyModuleCache activates via env even when BasicDiag=false");
                Assert(!CompatConfig.EnableCombatHookCapacity, "CombatAlloc master OFF blocks env CombatHookCapacity even when BasicDiag=false");
                Assert(CompatConfig.EnableSpirePokerAsyncLog, "SpirePokerAsyncLog activates via env when SpirePoker master=true");
                Assert(!CompatConfig.EnableCombatPlayersSnapshot, "CombatAlloc master OFF blocks env CombatPlayersSnapshot even when BasicDiag=false");
                Assert(CompatConfig.EnableRegentFontLookup, "RegentFontLookup activates via env even when BasicDiag=false");
                Assert(CompatConfig.RegentFontLookupMode == "SlashOnly", "RegentFontLookupMode activates via env");
                Assert(CompatConfig.EnableGodotStringNameAsciiFastPath, "GodotStringNameAsciiFastPath activates via env even when BasicDiag=false");
                Assert(CompatConfig.SharedVisualPreloadMode == "ActiveCombatCards", "Mode activates via env");

                // With BasicDiag ON and CombatHookCapacity master ON, env activates CombatPerfTel and Combat sub-items too.
                CompatConfig.ApplyBeta5UiValues("TestOn", true, true, true, true, true, true, true, true, true, true, true, false, false, false, false, true, false, false, false, false, false);
                Assert(CompatConfig.EnableCombatPerfTelemetry, "CombatPerfTel activates when BasicDiag=true and env=1");
                Assert(CompatConfig.EnableCombatHookCapacity && CompatConfig.EnableCombatPlayersSnapshot,
                    "Combat sub-items activate via env when master is ON");

                // Local cfg lines override env safely.
                int appliedCount;
                int ignoredCount;
                CompatConfig.ApplyConfigLines(
                    new string[] {
                        "EnableCombatPerfTelemetry=false",
                        "EnableSharedVisualPreload=false",
                        "EnableHarmonyModuleCache=false",
                        "EnableCombatHookCapacity=false",
                        "EnableSpirePokerAsyncLog=false",
                        "EnableCombatPlayersSnapshot=false",
                        "EnableRegentFontLookup=false",
                        "RegentFontLookupMode=SlashAndChildIndex",
                        "EnableGodotStringNameAsciiFastPath=false",
                        "SharedVisualPreloadMode=Pilot3Png"
                    },
                    out appliedCount,
                    out ignoredCount
                );
                Assert(appliedCount == 10 && ignoredCount == 0, "All 10 local override keys recognized");
                Assert(!CompatConfig.EnableCombatPerfTelemetry, "Local override disables CombatPerfTel");
                Assert(!CompatConfig.EnableSharedVisualPreload, "Local override disables SharedVisualPreload");
                Assert(!CompatConfig.EnableHarmonyModuleCache, "Local override disables HarmonyModuleCache");
                Assert(!CompatConfig.EnableCombatHookCapacity, "Local override disables CombatHookCapacity");
                Assert(!CompatConfig.EnableSpirePokerAsyncLog, "Local override disables SpirePokerAsyncLog");
                Assert(!CompatConfig.EnableCombatPlayersSnapshot, "Local override disables CombatPlayersSnapshot");
                Assert(!CompatConfig.EnableRegentFontLookup, "Local override disables RegentFontLookup");
                Assert(!CompatConfig.EnableGodotStringNameAsciiFastPath, "Local override disables GodotStringNameAsciiFastPath");
                Assert(CompatConfig.RegentFontLookupMode == "SlashAndChildIndex", "Local override sets SlashAndChildIndex");
                Assert(CompatConfig.SharedVisualPreloadMode == "Pilot3Png", "Local override sets Pilot3Png");
            } finally {
                Environment.SetEnvironmentVariable("STS2_COMBAT_PERF_TEL", oldTel);
                Environment.SetEnvironmentVariable("STS2_SHARED_VISUAL_PRELOAD", oldPre);
                Environment.SetEnvironmentVariable("STS2_SHARED_PRELOAD_MODE", oldMode);
                Environment.SetEnvironmentVariable("STS2_HARMONY_MODULE_CACHE", oldHmc);
                Environment.SetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY", oldChc);
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", oldSpa);
                Environment.SetEnvironmentVariable("STS2_COMBAT_PLAYERS_SNAPSHOT", oldCps);
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP", oldRfl);
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE", oldRfm);
                Environment.SetEnvironmentVariable("STS2_GODOT_STRINGNAME_ASCII", oldSna);
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestP1CombatPerfTelemetry() {
            FakeRenderingInfoProvider fakePipe = new FakeRenderingInfoProvider();
            double ticksToMs = 0.001; // 1000 ticks = 1ms
            CombatPerfTracker tracker = new CombatPerfTracker(fakePipe, ticksToMs);

            Assert(tracker.CurrentPhase == CombatWindowPhase.Unknown, "Starts in Unknown window");
            Assert(!tracker.IsCombatWindowActive, "Unknown is not active combat window");

            fakePipe.NextSnapshot = new RenderingPipelineSnapshot {
                Canvas = 10, Mesh = 4, Surface = 2, Draw = 20, Specialization = 1,
                TextureMemBytes = 100L * 1024L * 1024L,
                VideoMemBytes = 200L * 1024L * 1024L
            };
            CombatPerfFrameSample f0;
            tracker.CaptureFrameSample(out f0);
            Assert(f0.HasPipelineSnapshot, "First snapshot captured");
            Assert(!f0.PipeDelta.HasAnyPipelineCompilations(), "First frame establishes baseline without spurious delta");

            tracker.OnMenuEntered();
            Assert(tracker.CurrentPhase == CombatWindowPhase.Menu, "Menu window recorded");
            int ctok1 = tracker.OnCombatSetupStart("C1");
            Assert(tracker.CurrentPhase == CombatWindowPhase.CombatSetup, "CombatSetup window active");
            Assert(tracker.IsCombatWindowActive, "CombatSetup counts as active combat window");
            tracker.OnCombatSetupEnd(ctok1);
            Assert(tracker.CurrentPhase == CombatWindowPhase.CombatPlay, "CombatPlay active after setup");

            tracker.RecordCardPlay();
            tracker.RecordCardDraw();
            tracker.RecordUpdatePortrait(5000L);
            tracker.RecordPortraitGetter(12000L);
            tracker.RecordPlayFxTop("Burst", 8500L);

            // Fast cached load (<2ms) must NOT consume candidate slots.
            tracker.RecordRawResLoad("res://fast_cached.png", 200L, true, false, true, true);
            // Uncached combat load + held preload + slow load MUST be captured cleanly.
            tracker.RecordRawResLoad("res://card_portraits/memento_mori.png", 1500L, false, false, true, true);
            tracker.RecordRawResLoad("res://expertise.png", 3500L, true, true, true, true);
            tracker.RecordRawResLoad("res://bubble_bubble.png", 6000L, false, true, true, true);
            tracker.RecordRawResLoad("res://slow_misc.png", 9000L, false, false, true, true);
            tracker.RecordRawResLoad("res://even_slower.gdshader", 14000L, false, false, true, true);

            fakePipe.NextSnapshot = new RenderingPipelineSnapshot {
                Canvas = 13, Mesh = 4, Surface = 3, Draw = 22, Specialization = 1,
                TextureMemBytes = 124L * 1024L * 1024L,
                VideoMemBytes = 230L * 1024L * 1024L
            };
            CombatPerfFrameSample f1;
            tracker.CaptureFrameSample(out f1);
            Assert(f1.Phase == CombatWindowPhase.CombatPlay, "Sample records CombatPlay");
            Assert(f1.CardPlayCount == 1 && f1.CardDrawCount == 1, "Card play/draw counts recorded");
            Assert(f1.PipeDelta.Canvas == 3 && f1.PipeDelta.Surface == 1 && f1.PipeDelta.Draw == 2, "Pipeline deltas exact");
            Assert(f1.CandidateCount == 4, "At most 4 candidate slots retained when >4 qualifying loads occur");

            string suffix = tracker.FormatHitchTelemetrySuffix(ref f1);
            Assert(suffix.IndexOf("Win=CombatPlay", StringComparison.Ordinal) >= 0, "Suffix contains window");
            Assert(suffix.IndexOf("PipeDelta[c=3,m=0,s=1,d=2,sp=0]", StringComparison.Ordinal) >= 0, "Suffix contains PipeDelta");
            Assert(suffix.IndexOf("PlayFx[pick=Burst", StringComparison.Ordinal) >= 0, "Suffix contains PlayFx pick");
            Assert(suffix.IndexOf("even_slower.gdshader=14.00ms", StringComparison.Ordinal) >= 0, "Slowest candidate displaced faster one cleanly");
            Assert(suffix.IndexOf("fast_cached.png", StringComparison.Ordinal) < 0, "Fast sub-threshold cached load omitted");

            int endTok = tracker.BeginCombatEndTransition();
            Assert(tracker.CurrentPhase == CombatWindowPhase.CombatTransition, "CombatTransition recorded");
            TaskCompletionSource<bool> tcsEnd = new TaskCompletionSource<bool>();
            tracker.ObserveEndCombatTask(tcsEnd.Task, endTok, null);
            Assert(tracker.CurrentPhase == CombatWindowPhase.CombatTransition, "Remains CombatTransition until Task finishes");
            tcsEnd.SetResult(true);
            tracker.DrainPendingCompletionsOnMainThread();
            Assert(tracker.CurrentPhase == CombatWindowPhase.Unknown, "Returns to Unknown cleanly after async end Task finishes");

            string sum = tracker.BuildSessionSummaryLine();
            Assert(sum.IndexOf("CombatTel[setups=1,endStart=1,endDone=1", StringComparison.Ordinal) >= 0, "Summary contains async setup/end counts");
            Assert(sum.IndexOf("heldValid=2", StringComparison.Ordinal) >= 0, "Summary verifies held valid reuse consumes");
            Assert(sum.IndexOf("UncachedCat[card=1", StringComparison.Ordinal) >= 0, "Summary breaks down uncached combat categories");
        }

        private static void TestP2SharedVisualPreloadCoordinator() {
            FakeSharedPreloadHost host = new FakeSharedPreloadHost();
            host.Existing.Add("res://a.png");
            host.Existing.Add("res://b.png");
            host.Existing.Add("res://cached.png");
            host.Cached.Add("res://cached.png");
            host.Existing.Add("res://busy_external.png");
            host.Statuses["res://busy_external.png"] = SharedPreloadStatus.InProgress;
            host.Existing.Add("res://c.png");
            host.Existing.Add("res://d.png");

            SharedVisualPreloadCoordinator coord = new SharedVisualPreloadCoordinator(
                host, 2, 6, 16, 32, 2, 1024L * 1024L, 2, 32, 5.0, 0.001
            );

            Assert(coord.EnqueueCandidate("res://a.png"), "Enqueues new candidate");
            Assert(!coord.EnqueueCandidate("res://a.png"), "Deduplicates same-generation candidate");
            coord.EnqueueCandidate("res://missing.png");
            coord.EnqueueCandidate("res://cached.png");
            coord.EnqueueCandidate("res://busy_external.png");
            coord.EnqueueCandidate("res://b.png");
            coord.EnqueueCandidate("res://c.png");
            coord.EnqueueCandidate("res://d.png");

            // When yieldToPriorityWarmup is true, nothing should be submitted yet.
            coord.PumpFrame(true);
            Assert(host.RequestedPaths.Count == 0, "Yields submission while priority VFX warmup gate active");

            // First active pump: skips missing/cached/busy, submits only up to MaxInFlight=2 (a.png, b.png).
            coord.PumpFrame(false);
            SharedPreloadSnapshot s1 = coord.GetSnapshot();
            Assert(s1.SkippedMissingCount == 1, "Missing skipped cleanly");
            Assert(s1.AlreadyCachedCount == 1, "Already cached skipped without LoadThreadedRequest");
            Assert(s1.SkippedBusyCount == 1, "External InProgress skipped without hijacking ownership");
            Assert(host.RequestedPaths.Count == 2 && host.RequestedPaths[0] == "res://a.png" && host.RequestedPaths[1] == "res://b.png", "Respects MaxInFlight=2");
            Assert(host.LoadThreadedGetPaths.Count == 0, "Never calls LoadThreadedGet while InProgress");

            // Mark a.png & b.png loaded; external busy finishes too (must NEVER trigger LoadThreadedGet on busy_external.png).
            host.Statuses["res://a.png"] = SharedPreloadStatus.Loaded;
            host.Statuses["res://b.png"] = SharedPreloadStatus.Loaded;
            host.Statuses["res://busy_external.png"] = SharedPreloadStatus.Loaded;

            coord.PumpFrame(false);
            Assert(host.LoadThreadedGetPaths.Count == 2, "Claims owned Loaded paths cleanly");
            Assert(!host.LoadThreadedGetPaths.Contains("res://busy_external.png"), "Never calls LoadThreadedGet on non-owned external path");
            Assert(coord.IsRetainedForCurrentGeneration("res://a.png"), "Retains a.png in generation 1");
            Assert(coord.IsRetainedForCurrentGeneration("res://b.png"), "Retains b.png in generation 1");

            // c.png & d.png load next -> MaxRetained=2 triggers bounded FIFO eviction of oldest entries.
            host.Statuses["res://c.png"] = SharedPreloadStatus.Loaded;
            host.Statuses["res://d.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            SharedPreloadSnapshot s2 = coord.GetSnapshot();
            Assert(s2.RetainedCount == 2 && s2.EvictedCount == 2, "Bounded retention evicts oldest without Dispose");
            Assert(!coord.IsRetainedForCurrentGeneration("res://a.png"), "Oldest retained evicted cleanly");
            Assert(coord.IsRetainedForCurrentGeneration("res://c.png") && coord.IsRetainedForCurrentGeneration("res://d.png"), "Newest kept cleanly");

            // Consume observation tracks valid held Reuse vs mismatch vs cached vs unmatched.
            coord.RecordConsumeObservation("res://c.png", true, true, true);
            coord.RecordConsumeObservation("res://c.png", true, true, false);
            coord.RecordConsumeObservation("res://cached.png", true, true, true);
            coord.RecordConsumeObservation("res://other.png", false, true, true);
            SharedPreloadSnapshot s3 = coord.GetSnapshot();
            Assert(s3.ConsumeMatchedHeldCount == 1 && s3.ConsumeHeldMismatchCount == 1 && s3.ConsumeMatchedCacheCount == 1 && s3.ConsumeUnmatchedCount == 1, "Consume observations partitioned cleanly");

            coord.InvalidateGeneration("CombatEnded");
            Assert(coord.CurrentGeneration == 2, "Generation incremented on invalidation");
            Assert(!coord.IsRetainedForCurrentGeneration("res://c.png"), "Held cleared on CombatEnded");
            Assert(host.OutstandingRequests.Count == 0, "All settled with zero orphan host requests");
        }

        private static void TestR1SettlementDrainAndFailures() {
            FakeSharedPreloadHost host = new FakeSharedPreloadHost();
            host.Existing.Add("res://inflight.png");
            host.Existing.Add("res://ready_abandoned.png");
            host.Existing.Add("res://fail_load.png");
            host.Existing.Add("res://throw_get.png");
            host.GetThrows.Add("res://throw_get.png");

            SharedVisualPreloadCoordinator coord = new SharedVisualPreloadCoordinator(
                host, 4, 8, 16, 32, 8, 1024L * 1024L, 4, 32, 10.0, 0.001
            );

            // 1. InProgress at InvalidateGeneration + duplicate same-path enqueue while draining
            coord.EnqueueCandidate("res://inflight.png");
            coord.PumpFrame(false);
            Assert(host.OutstandingRequests.Contains("res://inflight.png"), "Request submitted");
            coord.InvalidateGeneration("CombatEndEarly");
            Assert(coord.GetSnapshot().DrainingCount == 1, "In-flight moved to draining instead of dropped");

            // Enqueue same path again in Gen 2 BEFORE Gen 1 finished draining -> must NOT double-request!
            coord.EnqueueCandidate("res://inflight.png");
            coord.PumpFrame(false);
            Assert(host.RequestedPaths.Count == 1, "Does not double-submit while old generation drain is still InProgress");
            Assert(host.OutstandingRequests.Count == 1, "Still exactly 1 host request live");

            // Now inflight finishes -> drain settles it ONCE and does NOT retain in Gen 2!
            host.Statuses["res://inflight.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            Assert(host.OutstandingRequests.Count == 0, "Drained request settled cleanly via LoadThreadedGet");
            Assert(coord.GetSnapshot().DrainedCount == 1, "DrainedCount incremented");
            Assert(!coord.IsRetainedForCurrentGeneration("res://inflight.png"), "Stale drained result never published to current generation");

            // 2. Loaded item sitting in readyToClaim during InvalidateGeneration -> drained cleanly
            coord.EnqueueCandidate("res://ready_abandoned.png");
            coord.PumpFrame(false);
            host.Statuses["res://ready_abandoned.png"] = SharedPreloadStatus.Loaded;
            // Poll only (yield=true), moves it into _readyToClaim without claiming yet
            coord.PumpFrame(true);
            Assert(coord.GetSnapshot().ReadyToClaimCount == 1, "Loaded item sits in ReadyToClaim");
            coord.InvalidateGeneration("SwitchDuringReady");
            coord.PumpFrame(false);
            Assert(host.OutstandingRequests.Count == 0, "Abandoned ReadyToClaim item settled cleanly");
            Assert(!coord.IsRetainedForCurrentGeneration("res://ready_abandoned.png"), "Stale ReadyToClaim item never retained");

            // 3. Failed status during poll -> settled ONCE via LoadThreadedGet, FailedCount++
            coord.EnqueueCandidate("res://fail_load.png");
            coord.PumpFrame(false);
            host.Statuses["res://fail_load.png"] = SharedPreloadStatus.Failed;
            coord.PumpFrame(false);
            Assert(coord.GetSnapshot().FailedCount == 1, "Failed status counted");
            Assert(host.OutstandingRequests.Count == 0, "Failed request settled cleanly without leaking outstanding token");

            // 4. LoadThreadedGet throws -> NEVER blind-retried; marked unconfirmed
            coord.EnqueueCandidate("res://throw_get.png");
            coord.PumpFrame(false);
            host.Statuses["res://throw_get.png"] = SharedPreloadStatus.Loaded;
            int getsBeforeThrow = host.LoadThreadedGetPaths.Count;
            coord.PumpFrame(false);
            int getsAfterThrow1 = host.LoadThreadedGetPaths.Count;
            coord.PumpFrame(false);
            int getsAfterThrow2 = host.LoadThreadedGetPaths.Count;
            Assert(getsAfterThrow1 == getsBeforeThrow + 1 && getsAfterThrow2 == getsAfterThrow1, "Throwing Get is called at most once and never blind-retried");
            Assert(coord.GetSnapshot().UnconfirmedCount == 1, "Throwing Get increments UnconfirmedCount");

            // 5. ShutdownNonBlocking reports honest unsettled count if request still InProgress, and MarkProcessExit skips main-thread Godot calls
            coord.EnqueueCandidate("res://recheck_shutdown.png");
            host.Existing.Add("res://recheck_shutdown.png");
            coord.PumpFrame(false);
            int unsettled = coord.ShutdownNonBlocking();
            Assert(unsettled == 1 && coord.GetSnapshot().UnsettledOnShutdownCount == 1, "ShutdownNonBlocking honestly reports still-InProgress requests without blocking");
            host.Statuses["res://recheck_shutdown.png"] = SharedPreloadStatus.Loaded;
            int getsBeforeExit = host.LoadThreadedGetPaths.Count;
            coord.MarkProcessExitWithoutMainThreadDrain();
            Assert(host.LoadThreadedGetPaths.Count == getsBeforeExit, "ProcessExit path does not touch main-thread LoadThreadedGet");
        }

        private static void TestR2UnifiedBudgetBackpressureAndByteCap() {
            // 1. Cached-check storm: 128 cached items with 1ms simulated cost per check, budget = 2.0ms
            FakeSharedPreloadHost slowHost = new FakeSharedPreloadHost();
            slowHost.StepTicksPerCall = 1000L; // 1.0ms per timestamp read
            SharedVisualPreloadCoordinator budgetCoord = new SharedVisualPreloadCoordinator(
                slowHost, 3, 6, 128, 256, 64, 64L * 1024L * 1024L, 2, 16, 2.0, 0.001
            );
            for (int i = 0; i < 128; i++) {
                string p = "res://cached_" + i + ".png";
                slowHost.Existing.Add(p);
                slowHost.Cached.Add(p);
                budgetCoord.EnqueueCandidate(p);
            }
            int checksBefore = slowHost.CheckCalls;
            budgetCoord.PumpFrame(false);
            int checksUsed = slowHost.CheckCalls - checksBefore;
            Assert(checksUsed < 10, "Unified pump budget stops cached-check storm well below full 128 queue (checks=" + checksUsed + ")");
            Assert(budgetCoord.GetSnapshot().QueuedCount > 100, "Remaining cached items wait for later frames");

            // 2. Backlog backpressure: simulate poll completing faster than claim (maxInFlight=3, maxClaim=2, maxOutstanding=6)
            FakeSharedPreloadHost backlogHost = new FakeSharedPreloadHost();
            SharedVisualPreloadCoordinator backlogCoord = new SharedVisualPreloadCoordinator(
                backlogHost, 3, 6, 64, 128, 64, 64L * 1024L * 1024L, 2, 32, 20.0, 0.001
            );
            for (int i = 0; i < 40; i++) {
                string p = "res://blk_" + i + ".png";
                backlogHost.Existing.Add(p);
                backlogCoord.EnqueueCandidate(p);
            }
            for (int f = 0; f < 25; f++) {
                // Force every live request to Loaded before pump so poll finishes 3 while claim handles 2
                foreach (string live in backlogHost.RequestedPaths) {
                    backlogHost.Statuses[live] = SharedPreloadStatus.Loaded;
                }
                backlogCoord.PumpFrame(false);
                SharedPreloadSnapshot snap = backlogCoord.GetSnapshot();
                int liveTotal = snap.InFlightCount + snap.ReadyToClaimCount + snap.DrainingCount;
                Assert(liveTotal <= 6, "Combined outstanding backlog respects cap <= 6 (got " + liveTotal + ")");
            }
            Assert(backlogCoord.GetSnapshot().PeakReadyCount <= 6, "Peak ready backlog stayed bounded");

            // 3. Queue drop must NOT poison _seenGenerationPaths; unexpected resource type & byte cap eviction
            FakeSharedPreloadHost byteHost = new FakeSharedPreloadHost();
            byteHost.DefaultResourceBytes = 600L; // maxRetainedBytes = 1000L => at most 1 entry kept even when maxRetained = 10
            byteHost.Existing.Add("res://q1.png");
            byteHost.Existing.Add("res://q2.png");
            byteHost.Existing.Add("res://overflow_retry.png");
            byteHost.Existing.Add("res://bad_type.tres");
            byteHost.UnexpectedTypes.Add("res://bad_type.tres");

            SharedVisualPreloadCoordinator byteCoord = new SharedVisualPreloadCoordinator(
                byteHost, 4, 8, 2, 16, 10, 1000L, 4, 16, 10.0, 0.001
            );
            Assert(byteCoord.EnqueueCandidate("res://q1.png"), "q1 enqueued");
            Assert(byteCoord.EnqueueCandidate("res://q2.png"), "q2 enqueued");
            Assert(!byteCoord.EnqueueCandidate("res://overflow_retry.png"), "Drops when queue full");
            Assert(byteCoord.GetSnapshot().QueueDroppedCount == 1, "Queue drop counted");
            byteCoord.PumpFrame(false); // submits q1 & q2, emptying queue
            Assert(byteCoord.EnqueueCandidate("res://overflow_retry.png"), "Dropped path is NOT poisoned in _seenGenerationPaths and can retry once queue drains");

            byteHost.Statuses["res://q1.png"] = SharedPreloadStatus.Loaded;
            byteHost.Statuses["res://q2.png"] = SharedPreloadStatus.Loaded;
            byteCoord.PumpFrame(false); // claims q1 (600B), then q2 (600B) evicts q1 due to 1000B byte limit
            SharedPreloadSnapshot bs = byteCoord.GetSnapshot();
            Assert(bs.RetainedCount == 1 && bs.RetainedBytes == 600L && bs.EvictedCount == 1, "Byte budget enforces eviction before count limit");

            byteCoord.EnqueueCandidate("res://bad_type.tres");
            byteCoord.PumpFrame(false);
            byteHost.Statuses["res://bad_type.tres"] = SharedPreloadStatus.Loaded;
            byteCoord.PumpFrame(false);
            Assert(byteCoord.GetSnapshot().UnexpectedTypeCount == 1, "Non-expected resource type settled but not retained");
            Assert(!byteCoord.IsRetainedForCurrentGeneration("res://bad_type.tres"), "Non-expected resource type not held");
        }

        private sealed class FakeAsyncCombatHarness {
            public static TaskCompletionSource<bool> NextEndTcs;
            public static int InnerRunCount;
            public int InstanceToken = 1;

            [MethodImpl(MethodImplOptions.NoInlining)]
            public Task EndCombatOuter() {
                return EndCombatInner(0);
            }

            [MethodImpl(MethodImplOptions.NoInlining)]
            public Task EndCombatInner(int state) {
                InnerRunCount++;
                return NextEndTcs != null ? (Task)NextEndTcs.Task : Task.FromResult(true);
            }
        }

        private static class FakeAsyncHarmonyPatches {
            public static CombatPerfTracker ActiveTracker;
            private static int _depth;

            public static void BeforeEnd(out int __state) {
                bool outer = _depth == 0;
                _depth++;
                __state = outer && ActiveTracker != null ? ActiveTracker.BeginCombatEndTransition() : 0;
            }

            public static Exception FinalizerEnd(ref int __state, Task __result, Exception __exception) {
                if (_depth > 0) _depth--;
                if (__state > 0 && ActiveTracker != null) {
                    ActiveTracker.ObserveEndCombatTask(__exception == null ? __result : null, __state, null);
                }
                return __exception;
            }
        }

        private static void TestR3R4RealHarmonyAsyncAndRollback() {
            // 1. Real 0Harmony test on nested async Task-returning methods (EndCombatOuter -> EndCombatInner)
            Harmony h = new Harmony("test.r3.async.end." + Guid.NewGuid().ToString("N"));
            CombatPerfTracker tracker = new CombatPerfTracker(new FakeRenderingInfoProvider(), 0.001);
            FakeAsyncHarmonyPatches.ActiveTracker = tracker;
            try {
                MethodInfo mOuter = typeof(FakeAsyncCombatHarness).GetMethod("EndCombatOuter", Type.EmptyTypes);
                MethodInfo mInner = typeof(FakeAsyncCombatHarness).GetMethod("EndCombatInner", new Type[] { typeof(int) });
                MethodInfo pre = typeof(FakeAsyncHarmonyPatches).GetMethod("BeforeEnd", BindingFlags.Public | BindingFlags.Static);
                MethodInfo fin = typeof(FakeAsyncHarmonyPatches).GetMethod("FinalizerEnd", BindingFlags.Public | BindingFlags.Static);
                h.Patch(mOuter, new HarmonyMethod(pre), null, null, new HarmonyMethod(fin));
                h.Patch(mInner, new HarmonyMethod(pre), null, null, new HarmonyMethod(fin));

                FakeAsyncCombatHarness cm = new FakeAsyncCombatHarness();
                int t1 = tracker.OnCombatSetupStart("C1");
                tracker.OnCombatSetupEnd(t1);

                TaskCompletionSource<bool> tcs1 = new TaskCompletionSource<bool>();
                FakeAsyncCombatHarness.NextEndTcs = tcs1;
                Task endTask1 = cm.EndCombatOuter();

                Assert(!endTask1.IsCompleted, "Uncompleted async Task returned untouched");
                Assert(tracker.CurrentPhase == CombatWindowPhase.CombatTransition, "Phase MUST remain CombatTransition while async Task pending");
                Assert(tracker.BuildSessionSummaryLine().IndexOf("endStart=1,endDone=0", StringComparison.Ordinal) >= 0, "Nested EndCombatOuter/Inner deduplicated to single endStart=1 and endDone=0");

                // Simulate a stale Task finishing AFTER combat #2 has already started!
                int t2 = tracker.OnCombatSetupStart("C2");
                tracker.OnCombatSetupEnd(t2);
                Assert(tracker.CurrentPhase == CombatWindowPhase.CombatPlay, "Combat 2 active");

                tcs1.SetResult(true);
                tracker.DrainPendingCompletionsOnMainThread();
                Assert(tracker.CurrentPhase == CombatWindowPhase.CombatPlay, "Stale Combat 1 Task completion MUST NOT mark active Combat 2 as Unknown");
                Assert(tracker.BuildSessionSummaryLine().IndexOf("staleEndIgn=1", StringComparison.Ordinal) >= 0, "Stale async completion counted and ignored cleanly");

                // Now Combat 2 ends normally with real async completion
                TaskCompletionSource<bool> tcs2 = new TaskCompletionSource<bool>();
                FakeAsyncCombatHarness.NextEndTcs = tcs2;
                Task endTask2 = cm.EndCombatOuter();
                Assert(tracker.CurrentPhase == CombatWindowPhase.CombatTransition, "Combat 2 waits in CombatTransition");
                tcs2.SetResult(true);
                tracker.DrainPendingCompletionsOnMainThread();
                Assert(tracker.CurrentPhase == CombatWindowPhase.Unknown, "Combat 2 moves to Unknown ONLY after Task completes");
                Assert(tracker.BuildSessionSummaryLine().IndexOf("endStart=2,endDone=1", StringComparison.Ordinal) >= 0, "Only completed non-stale combat end counted in endDone");
            } finally {
                FakeAsyncHarmonyPatches.ActiveTracker = null;
                FakeAsyncCombatHarness.NextEndTcs = null;
                h.UnpatchAll(h.Id);
            }

            // 2. R4 Transactional rollback test: verify PatchCoordinator rolls back all prior P2 hooks if a required signature fails
            MockPatchBackend backend = new MockPatchBackend();
            PatchCoordinator coord = new PatchCoordinator(backend);
            MethodInfo m1 = typeof(DummyTarget).GetMethod("GetValue");
            MethodInfo m2 = typeof(DummyTarget).GetMethod("GetValueWithArg");
            MethodInfo okPre = typeof(DummyPatches).GetMethod("PassPrefix");
            bool txOk = coord.InstallAdapter("SharedPreloadLifecycle", delegate(List<AppliedPatch> applied) {
                Assert(coord.TryPatchExact("SharedPreloadLifecycle", "Req1", m1, true, typeof(int), Type.EmptyTypes, okPre, null, null, applied), "First required hook installs");
                // Second required check expects WRONG return type (void instead of int) -> must fail exact check and trigger full rollback
                bool req2 = coord.TryPatchExact("SharedPreloadLifecycle", "Req2_BadSig", m2, true, typeof(void), new Type[] { typeof(int) }, okPre, null, null, applied);
                Assert(!req2, "Wrong return type rejected by TryPatchExact");
                return AdapterInstallResult.Failed;
            });
            Assert(!txOk, "Transactional P2 adapter returns false on required hook failure");
            Assert(backend.RemoveCalls == 1 && backend.Active.Count == 0, "Previously installed P2 Req1 hook cleanly rolled back with zero half-patched hooks left");

            // Also verify Faulted/Canceled EndCombat Task preserves exception and stays Transition -> Unknown on failure settlement without false endDone++
            CombatPerfTracker errTracker = new CombatPerfTracker(new FakeRenderingInfoProvider(), 0.001);
            int et = errTracker.OnCombatSetupStart("CErr");
            errTracker.OnCombatSetupEnd(et);
            int ee = errTracker.BeginCombatEndTransition();
            TaskCompletionSource<bool> tcsErr = new TaskCompletionSource<bool>();
            errTracker.ObserveEndCombatTask(tcsErr.Task, ee, null);
            tcsErr.SetException(new InvalidOperationException("combat end fault"));
            errTracker.DrainPendingCompletionsOnMainThread();
            Assert(errTracker.CurrentPhase == CombatWindowPhase.Unknown, "Faulted end Task settles transition cleanly");
            Assert(errTracker.BuildSessionSummaryLine().IndexOf("endStart=1,endDone=0", StringComparison.Ordinal) >= 0, "Faulted end Task does NOT count as endDone");

            // 3. Real sts2.dll signature contract verification for all required P2 lifecycle hooks
            string err;
            Assert(MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Combat.CombatManager), "SetUpCombat",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(void), new Type[] { typeof(MegaCrit.Sts2.Core.Combat.CombatState) }, out err) != null,
                "sts2.dll CombatManager.SetUpCombat(CombatState)->void matched: " + (err ?? "ok"));
            Assert(MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Combat.CombatManager), "EndCombatInternal",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(Task), Type.EmptyTypes, out err) != null,
                "sts2.dll CombatManager.EndCombatInternal()->Task matched: " + (err ?? "ok"));
            Type tTurnState = typeof(MegaCrit.Sts2.Core.Combat.CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", false);
            Assert(tTurnState != null, "sts2.dll CombatTurnState type found");
            Assert(MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Combat.CombatManager), "EndCombatInternal",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(Task), new Type[] { tTurnState }, out err) != null,
                "sts2.dll CombatManager.EndCombatInternal(CombatTurnState)->Task matched: " + (err ?? "ok"));
            Assert(MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Hooks.Hook), "AfterCardGeneratedForCombat",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true, typeof(Task), new Type[] {
                    typeof(MegaCrit.Sts2.Core.Combat.ICombatState),
                    typeof(MegaCrit.Sts2.Core.Models.CardModel),
                    typeof(MegaCrit.Sts2.Core.Entities.Players.Player)
                }, out err) != null,
                "sts2.dll Hook.AfterCardGeneratedForCombat()->Task matched: " + (err ?? "ok"));
            Assert(MethodLookup.ResolveNonGenericMethodExact(
                typeof(MegaCrit.Sts2.Core.Combat.CombatManager), "Reset",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false, typeof(void), new Type[] { typeof(bool) }, out err) != null,
                "sts2.dll CombatManager.Reset(bool)->void matched: " + (err ?? "ok"));
        }

        private static void TestCombatResetAndCardArtClassification() {
            FakeRenderingInfoProvider pipe = new FakeRenderingInfoProvider();
            CombatPerfTracker tracker = new CombatPerfTracker(pipe, 0.001);

            int tok = tracker.OnCombatSetupStart("CAbort");
            tracker.OnCombatSetupEnd(tok);
            Assert(tracker.IsCombatWindowActive, "CombatPlay active before abandon/reset");

            // Both card_portraits/... and runtime .../assets/card_art/..._card_art.png classify under card=
            tracker.RecordRawResLoad("res://AnimeWaifuSilent/card_portraits/silent/Shiv.png", 5000L, false, false, true, true);
            tracker.RecordRawResLoad("res://generated/runtime/regentCardsAnimeRework/assets/card_art/MegaCrit.Sts2.Core.Models.Cards.StrikeRegent_card_art.png", 3500L, false, false, true, true);
            // Unrelated texture must stay in tex=, NOT card=
            tracker.RecordRawResLoad("res://images/relics/paels_eye_base.png", 1000L, false, false, true, true);

            // Simulates RunManager.CleanUp -> CombatManager.Reset(bool) BEFORE LoadCommonAndMainMenuAssets runs
            tracker.OnCombatReset();
            Assert(!tracker.IsCombatWindowActive, "OnCombatReset clears active combat window immediately");
            Assert(tracker.CurrentPhase == CombatWindowPhase.Unknown, "Phase resets to Unknown on combat reset");

            // Menu assets loaded after Reset MUST count as uncachedOther, NEVER uncachedCombat
            tracker.RecordRawResLoad("res://ATA_IronClad/images/packed/character_select/char_select_ironclad.png", 6000L, false, false, true, true);
            tracker.RecordRawResLoad("res://scenes/screens/main_menu.tscn", 4000L, false, false, true, true);
            tracker.OnMenuEntered();
            Assert(tracker.CurrentPhase == CombatWindowPhase.Menu, "Menu phase recorded cleanly after Reset");

            // Fallback: entering menu directly if combat was still active clears window once without double-counting
            int tok2 = tracker.OnCombatSetupStart("CAbort2");
            tracker.OnCombatSetupEnd(tok2);
            tracker.OnMenuEntered();
            Assert(!tracker.IsCombatWindowActive && tracker.CurrentPhase == CombatWindowPhase.Menu, "OnMenuEntered fallback closes active combat window");

            string sum = tracker.BuildSessionSummaryLine();
            Assert(sum.IndexOf("resets=2", StringComparison.Ordinal) >= 0, "Summary reports aborted resets=2");
            Assert(sum.IndexOf("uncachedCombat=3,uncachedOther=2", StringComparison.Ordinal) >= 0, "Menu assets excluded from uncachedCombat cleanly");
            Assert(sum.IndexOf("UncachedCat[card=2,tex=1", StringComparison.Ordinal) >= 0, "Both card_portraits and card_art classify into card=2 while relic stays tex=1");

            // Coordinator also drops held assets on CombatReset generation invalidation without stalling ready claims
            FakeSharedPreloadHost host = new FakeSharedPreloadHost();
            host.Existing.Add("res://card_a.png");
            SharedVisualPreloadCoordinator coord = new SharedVisualPreloadCoordinator(host, 3, 6, 16, 32, 16, 16L * 1024L * 1024L, 2, 16, 2.0, 0.001);
            coord.EnqueueCandidate("res://card_a.png");
            coord.PumpFrame(false);
            host.Statuses["res://card_a.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            Assert(coord.GetSnapshot().RetainedCount == 1, "Held before reset");
            coord.InvalidateGeneration("CombatReset");
            SharedPreloadSnapshot afterReset = coord.GetSnapshot();
            Assert(afterReset.RetainedCount == 0 && afterReset.RetainedBytes == 0L, "Retained held assets freed immediately on CombatReset");
        }

        private static int CountPathOccurrences(List<string> items, string target) {
            int count = 0;
            for (int i = 0; i < items.Count; i++) {
                if (string.Equals(items[i], target, StringComparison.Ordinal)) {
                    count++;
                }
            }
            return count;
        }

        private static void TestF1UnconfirmedSettlementQuarantineAndHaltedSubmit() {
            // Subcase A: LoadThreadedGet throws BEFORE host consumes outstanding request;
            // pending candidates must clear, other known requests still settle, generation invalidation must NOT clear unconfirmed,
            // and both ShutdownNonBlocking & ProcessExit must report live unconfirmed responsibility.
            FakeSharedPreloadHost hostA = new FakeSharedPreloadHost();
            hostA.Existing.Add("res://f1/throw_before.png");
            hostA.Existing.Add("res://f1/valid_peer.png");
            hostA.Existing.Add("res://f1/queued_later.png");
            hostA.Existing.Add("res://f1/new_after_halt.png");
            hostA.GetThrowsBeforeConsuming.Add("res://f1/throw_before.png");

            SharedVisualPreloadCoordinator coordA = new SharedVisualPreloadCoordinator(hostA, 2, 6, 16, 16, 16, 16L * 1024L * 1024L, 2, 16, 2.0, 0.001);
            Assert(coordA.EnqueueCandidate("res://f1/throw_before.png"), "Enqueue throw_before");
            Assert(coordA.EnqueueCandidate("res://f1/valid_peer.png"), "Enqueue valid_peer");
            coordA.PumpFrame(false);
            Assert(hostA.OutstandingRequests.Count == 2, "Both in-flight before throw");

            Assert(coordA.EnqueueCandidate("res://f1/queued_later.png"), "Enqueue queued_later while full in-flight");
            hostA.Statuses["res://f1/throw_before.png"] = SharedPreloadStatus.Loaded;
            hostA.Statuses["res://f1/valid_peer.png"] = SharedPreloadStatus.Loaded;
            coordA.PumpFrame(false);

            SharedPreloadSnapshot snapA1 = coordA.GetSnapshot();
            Assert(snapA1.UnconfirmedCount == 1L && snapA1.LiveUnconfirmedCount == 1, "Unconfirmed path recorded once");
            Assert(snapA1.HaltedByUnconfirmed && snapA1.HaltReason == "ClaimLoadedGetException", "Coordinator halted new preload submissions");
            Assert(snapA1.QueuedCount == 0 && hostA.RequestedPaths.Count == 2, "Pending queue cleared and queued_later never submitted");
            Assert(snapA1.ClaimedCount == 1L && !hostA.OutstandingRequests.Contains("res://f1/valid_peer.png"), "Known peer still claimed cleanly");
            Assert(hostA.OutstandingRequests.Contains("res://f1/throw_before.png"), "Pre-consume throw leaves host outstanding=1");
            Assert(CountPathOccurrences(hostA.LoadThreadedGetPaths, "res://f1/throw_before.png") == 1, "No blind LoadThreadedGet retry");

            Assert(!coordA.EnqueueCandidate("res://f1/throw_before.png"), "Quarantined path rejected");
            Assert(!coordA.EnqueueCandidate("res://f1/new_after_halt.png"), "New path rejected while halted");

            coordA.InvalidateGeneration("CombatSetUp");
            SharedPreloadSnapshot snapA2 = coordA.GetSnapshot();
            Assert(snapA2.LiveUnconfirmedCount == 1 && snapA2.HaltedByUnconfirmed, "Generation invalidation preserves unconfirmed quarantine and halt");
            Assert(!coordA.EnqueueCandidate("res://f1/throw_before.png"), "Still blocked across generations");
            Assert(!coordA.EnqueueCandidate("res://f1/new_after_halt.png"), "New submissions stay halted across generations");

            int shutdownUnsettledA = coordA.ShutdownNonBlocking();
            int exitUnsettledA = coordA.MarkProcessExitWithoutMainThreadDrain();
            Assert(shutdownUnsettledA == 1 && exitUnsettledA == 1, "Both Shutdown and ProcessExit include live unconfirmed responsibility");

            // Subcase B: LoadThreadedGet throws AFTER host consumes request during stale Drain;
            // still recorded as unconfirmed (NOT drained/completed) and another valid draining request settles cleanly.
            FakeSharedPreloadHost hostB = new FakeSharedPreloadHost();
            hostB.Existing.Add("res://f1/drain_throw.png");
            hostB.Existing.Add("res://f1/drain_ok.png");
            hostB.Existing.Add("res://f1/after_b.png");
            hostB.GetThrows.Add("res://f1/drain_throw.png");

            SharedVisualPreloadCoordinator coordB = new SharedVisualPreloadCoordinator(hostB, 3, 6, 16, 16, 16, 16L * 1024L * 1024L, 2, 16, 2.0, 0.001);
            Assert(coordB.EnqueueCandidate("res://f1/drain_throw.png"), "Enqueue drain_throw");
            Assert(coordB.EnqueueCandidate("res://f1/drain_ok.png"), "Enqueue drain_ok");
            coordB.PumpFrame(false);
            coordB.InvalidateGeneration("CombatEnded");
            hostB.Statuses["res://f1/drain_throw.png"] = SharedPreloadStatus.Loaded;
            hostB.Statuses["res://f1/drain_ok.png"] = SharedPreloadStatus.Loaded;
            coordB.PumpFrame(false);

            SharedPreloadSnapshot snapB = coordB.GetSnapshot();
            Assert(snapB.UnconfirmedCount == 1L && snapB.LiveUnconfirmedCount == 1, "Post-consume throw recorded as unconfirmed");
            Assert(snapB.DrainedCount == 1L && snapB.DrainingCount == 0, "Only drain_ok counted drained; drain_throw NOT counted complete");
            Assert(snapB.HaltedByUnconfirmed && !coordB.EnqueueCandidate("res://f1/after_b.png"), "Halted new candidates after drain throw");
            Assert(CountPathOccurrences(hostB.LoadThreadedGetPaths, "res://f1/drain_throw.png") == 1, "No retry after drain throw");
            Assert(coordB.ShutdownNonBlocking() == 1, "Shutdown retains unconfirmed count=1");

            // Subcase C: Owned in-flight unexpected InvalidResource status + Ready InvalidResource status + Failed Claim Get exception
            FakeSharedPreloadHost hostC1 = new FakeSharedPreloadHost();
            hostC1.Existing.Add("res://f1/inv_flight.png");
            SharedVisualPreloadCoordinator coordC1 = new SharedVisualPreloadCoordinator(hostC1, 3, 6, 16, 16, 16, 16L * 1024L * 1024L, 2, 16, 2.0, 0.001);
            coordC1.EnqueueCandidate("res://f1/inv_flight.png");
            coordC1.PumpFrame(false);
            hostC1.Statuses["res://f1/inv_flight.png"] = SharedPreloadStatus.InvalidResource;
            coordC1.PumpFrame(false);
            SharedPreloadSnapshot snapC1 = coordC1.GetSnapshot();
            Assert(snapC1.LiveUnconfirmedCount == 1 && snapC1.HaltReason == "InFlightInvalidStatus", "In-flight InvalidResource quarantined");
            Assert(hostC1.LoadThreadedGetPaths.Count == 0 && coordC1.ShutdownNonBlocking() == 1, "No Get on InvalidResource; Shutdown=1");

            FakeSharedPreloadHost hostC2 = new FakeSharedPreloadHost();
            hostC2.Existing.Add("res://f1/failed_throw.png");
            hostC2.GetThrowsBeforeConsuming.Add("res://f1/failed_throw.png");
            SharedVisualPreloadCoordinator coordC2 = new SharedVisualPreloadCoordinator(hostC2, 3, 6, 16, 16, 16, 16L * 1024L * 1024L, 2, 16, 2.0, 0.001);
            coordC2.EnqueueCandidate("res://f1/failed_throw.png");
            coordC2.PumpFrame(false);
            hostC2.Statuses["res://f1/failed_throw.png"] = SharedPreloadStatus.Loaded;
            coordC2.PumpFrame(true); // Poll moves to _readyToClaim without claiming
            hostC2.Statuses["res://f1/failed_throw.png"] = SharedPreloadStatus.Failed;
            coordC2.PumpFrame(false); // Claim checks status == Failed, calls LoadThreadedGet, throws
            SharedPreloadSnapshot snapC2 = coordC2.GetSnapshot();
            Assert(snapC2.LiveUnconfirmedCount == 1 && snapC2.HaltReason == "ClaimFailedGetException", "ClaimFailedGetException quarantined");
            Assert(snapC2.FailedCount == 1L && snapC2.DrainedCount == 0L && coordC2.ShutdownNonBlocking() == 1, "Failed throw not counted drained; Shutdown=1");

            FakeSharedPreloadHost hostC3 = new FakeSharedPreloadHost();
            hostC3.Existing.Add("res://f1/ready_inv.png");
            SharedVisualPreloadCoordinator coordC3 = new SharedVisualPreloadCoordinator(hostC3, 3, 6, 16, 16, 16, 16L * 1024L * 1024L, 2, 16, 2.0, 0.001);
            coordC3.EnqueueCandidate("res://f1/ready_inv.png");
            coordC3.PumpFrame(false);
            hostC3.Statuses["res://f1/ready_inv.png"] = SharedPreloadStatus.Loaded;
            coordC3.PumpFrame(true); // yield=true: PollOwnedInFlight moves ready_inv.png to _readyToClaim without ClaimReadyBounded running yet
            hostC3.Statuses["res://f1/ready_inv.png"] = SharedPreloadStatus.InvalidResource;
            coordC3.PumpFrame(false);
            SharedPreloadSnapshot snapC3 = coordC3.GetSnapshot();
            Assert(snapC3.LiveUnconfirmedCount == 1 && snapC3.HaltReason == "ReadyInvalidStatus", "Ready InvalidResource quarantined");
            Assert(coordC3.MarkProcessExitWithoutMainThreadDrain() == 1, "ProcessExit reports ReadyInvalidStatus unconfirmed");
        }

        private static void TestF2OversizedResourceAndUnifiedByteBudget() {
            const long MiB = 1024L * 1024L;
            const long LimitBytes = 64L * MiB;

            FakeSharedPreloadHost host = new FakeSharedPreloadHost();
            host.Existing.Add("res://f2/big_empty.png");
            host.Existing.Add("res://f2/a20.png");
            host.Existing.Add("res://f2/b20.png");
            host.Existing.Add("res://f2/big_keep_old.png");
            host.Existing.Add("res://f2/n30_1.png");
            host.Existing.Add("res://f2/n30_2.png");
            host.Existing.Add("res://f2/n30_3.png");
            host.Existing.Add("res://f2/exact64.png");
            host.Existing.Add("res://f2/neg_bytes.png");

            host.PerPathResourceBytes["res://f2/big_empty.png"] = 128L * MiB;
            host.PerPathResourceBytes["res://f2/a20.png"] = 20L * MiB;
            host.PerPathResourceBytes["res://f2/b20.png"] = 20L * MiB;
            host.PerPathResourceBytes["res://f2/big_keep_old.png"] = 128L * MiB;
            host.PerPathResourceBytes["res://f2/n30_1.png"] = 30L * MiB;
            host.PerPathResourceBytes["res://f2/n30_2.png"] = 30L * MiB;
            host.PerPathResourceBytes["res://f2/n30_3.png"] = 30L * MiB;
            host.PerPathResourceBytes["res://f2/exact64.png"] = 64L * MiB;
            host.PerPathResourceBytes["res://f2/neg_bytes.png"] = -512L;

            SharedVisualPreloadCoordinator coord = new SharedVisualPreloadCoordinator(host, 4, 8, 16, 32, 16, LimitBytes, 4, 16, 2.0, 0.001);

            // 1. Oversized item on empty cache: settles Get, skips retention, RetainedBytes == 0
            Assert(coord.EnqueueCandidate("res://f2/big_empty.png"), "Enqueue big_empty");
            coord.PumpFrame(false);
            host.Statuses["res://f2/big_empty.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            SharedPreloadSnapshot s1 = coord.GetSnapshot();
            Assert(s1.ClaimedCount == 1L && host.OutstandingRequests.Count == 0, "Oversized request settled via Get");
            Assert(s1.OversizedSkippedCount == 1L && s1.RetainedCount == 0 && s1.RetainedBytes == 0L, "128MiB oversized NOT retained on empty cache");
            Assert(!coord.IsRetainedForCurrentGeneration("res://f2/big_empty.png"), "Oversized not in retained map");

            // 2. Populated cache (20+20 MiB) + 128 MiB oversized: must NOT evict existing cache
            coord.EnqueueCandidate("res://f2/a20.png");
            coord.EnqueueCandidate("res://f2/b20.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/a20.png"] = SharedPreloadStatus.Loaded;
            host.Statuses["res://f2/b20.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            Assert(coord.GetSnapshot().RetainedBytes == 40L * MiB, "40MiB cached before second oversized");

            coord.EnqueueCandidate("res://f2/big_keep_old.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/big_keep_old.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            SharedPreloadSnapshot s2 = coord.GetSnapshot();
            Assert(s2.OversizedSkippedCount == 2L && s2.EvictedCount == 0L, "Oversized skipped without evicting useful cache");
            Assert(s2.RetainedCount == 2 && s2.RetainedBytes == 40L * MiB, "Existing 40MiB preserved");
            Assert(coord.IsRetainedForCurrentGeneration("res://f2/a20.png") && coord.IsRetainedForCurrentGeneration("res://f2/b20.png"), "Old entries intact");

            // 3. Multiple normal items totaling >64 MiB (30+30+30 => 60 MiB held, 1 evicted)
            coord.InvalidateGeneration("F2NormalOverflow");
            coord.EnqueueCandidate("res://f2/n30_1.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/n30_1.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);

            coord.EnqueueCandidate("res://f2/n30_2.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/n30_2.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);

            coord.EnqueueCandidate("res://f2/n30_3.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/n30_3.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            SharedPreloadSnapshot s3 = coord.GetSnapshot();
            Assert(s3.EvictedCount == 1L && s3.RetainedCount == 2 && s3.RetainedBytes == 60L * MiB, "Oldest 30MiB evicted, 60MiB retained <= 64MiB");
            Assert(!coord.IsRetainedForCurrentGeneration("res://f2/n30_1.png") && coord.IsRetainedForCurrentGeneration("res://f2/n30_3.png"), "FIFO eviction verified");

            // 4. Exact 64 MiB limit IS accepted after evicting old entries
            coord.EnqueueCandidate("res://f2/exact64.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/exact64.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            SharedPreloadSnapshot s4 = coord.GetSnapshot();
            Assert(s4.RetainedCount == 1 && s4.RetainedBytes == LimitBytes && s4.OversizedSkippedCount == 2L, "Exact 64MiB retained cleanly");
            Assert(coord.IsRetainedForCurrentGeneration("res://f2/exact64.png"), "Exact limit path retained");

            // 5. Negative byte estimate clamped to 0 and evicts full exact64 only when over count? No: 64 + 0 == 64 <= 64 so both fit!
            coord.EnqueueCandidate("res://f2/neg_bytes.png");
            coord.PumpFrame(false);
            host.Statuses["res://f2/neg_bytes.png"] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false);
            SharedPreloadSnapshot s5 = coord.GetSnapshot();
            Assert(s5.RetainedCount == 2 && s5.RetainedBytes == LimitBytes && s5.OversizedSkippedCount == 2L, "Negative bytes clamped to 0 without overflow");
        }

        private sealed class FakeReadOnlyEmptyCollection {
            public bool ReadOnly;
            public bool Disposed;
        }

        private static void TestCrashAuditSpirePokerReadOnlySkipCache() {
            // 1. Static initialization of SpirePokerAdapter must NOT touch native Godot.Collections.Array in isolated test host
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(SpirePokerAdapter).TypeHandle);

            bool hostActive = false;
            int createCount = 0;
            int warnCount = 0;
            ReadOnlyEmptySkipCache<FakeReadOnlyEmptyCollection> cache = new ReadOnlyEmptySkipCache<FakeReadOnlyEmptyCollection>(
                delegate() { return hostActive; },
                delegate() {
                    createCount++;
                    FakeReadOnlyEmptyCollection c = new FakeReadOnlyEmptyCollection();
                    c.ReadOnly = true;
                    return c;
                },
                delegate(FakeReadOnlyEmptyCollection c) {
                    return c != null && c.ReadOnly && !c.Disposed;
                },
                delegate(string msg) {
                    warnCount++;
                }
            );

            // 2. Lazy: nothing created until first actual skip, and inactive host stays uncreated & non-faulted
            Assert(!cache.HasCached && !cache.IsFaulted && createCount == 0, "No eager creation before first skip");
            FakeReadOnlyEmptyCollection v0;
            Assert(!cache.TryGetReusable(out v0) && v0 == null && createCount == 0 && !cache.IsFaulted && warnCount == 0,
                "Inactive host returns false without creating or faulting");

            // 3. First active skip creates once & marks ReadOnly; repeated skips reuse exact same instance
            hostActive = true;
            FakeReadOnlyEmptyCollection v1, v2, v3;
            Assert(cache.TryGetReusable(out v1) && v1 != null && v1.ReadOnly && !v1.Disposed, "First active skip creates read-only empty cache");
            Assert(cache.HasCached && createCount == 1 && !cache.IsFaulted && warnCount == 0, "Created exactly once");
            Assert(cache.TryGetReusable(out v2) && object.ReferenceEquals(v1, v2) && createCount == 1, "Second skip reuses same instance");
            Assert(cache.TryGetReusable(out v3) && object.ReferenceEquals(v1, v3) && createCount == 1 && !v1.Disposed, "Repeated skips preserve strong ref without disposing");

            // 4. Shutdown / inactive host stops returning cached object cleanly
            hostActive = false;
            FakeReadOnlyEmptyCollection vDown;
            Assert(!cache.TryGetReusable(out vDown) && vDown == null && createCount == 1 && !cache.IsFaulted,
                "Shutdown / non-active host falls back safely without touching cache");

            // 5. Reusability failure (e.g., unexpected external disposal) latches fault once and avoids 500ms retry/log spam
            hostActive = true;
            v1.Disposed = true;
            FakeReadOnlyEmptyCollection vAfterDispose, vLater;
            Assert(!cache.TryGetReusable(out vAfterDispose) && vAfterDispose == null && cache.IsFaulted && !cache.HasCached && warnCount == 1,
                "Disposed cache triggers single warning & latches fault");
            Assert(!cache.TryGetReusable(out vLater) && vLater == null && createCount == 1 && warnCount == 1,
                "Faulted skip cache does NOT retry creation or spam warnings");

            // 6. Creation failure on first skip latches fault once and never spams retries
            int failCreateCount = 0;
            int failWarnCount = 0;
            ReadOnlyEmptySkipCache<FakeReadOnlyEmptyCollection> failCache = new ReadOnlyEmptySkipCache<FakeReadOnlyEmptyCollection>(
                delegate() { return true; },
                delegate() {
                    failCreateCount++;
                    throw new InvalidOperationException("Simulated native init failure");
                },
                delegate(FakeReadOnlyEmptyCollection c) { return c != null; },
                delegate(string msg) { failWarnCount++; }
            );
            FakeReadOnlyEmptyCollection f1, f2;
            Assert(!failCache.TryGetReusable(out f1) && f1 == null && failCache.IsFaulted && failCreateCount == 1 && failWarnCount == 1,
                "Creation exception fails closed and warns once");
            Assert(!failCache.TryGetReusable(out f2) && f2 == null && failCreateCount == 1 && failWarnCount == 1,
                "Subsequent frames skip cleanly without retrying or warning");
        }

        private static byte[] BuildPersistedAssemblyBytes(string asmName, bool withLookupCaller) {
            System.Reflection.Emit.PersistedAssemblyBuilder pab = new System.Reflection.Emit.PersistedAssemblyBuilder(
                new AssemblyName(asmName),
                typeof(object).Assembly
            );
            System.Reflection.Emit.ModuleBuilder mb = pab.DefineDynamicModule(asmName + ".dll");
            System.Reflection.Emit.TypeBuilder tb = mb.DefineType(
                asmName + ".SampleTarget",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed
            );

            System.Reflection.Emit.MethodBuilder ping = tb.DefineMethod(
                "Ping",
                MethodAttributes.Public | MethodAttributes.Static,
                typeof(int),
                Type.EmptyTypes
            );
            System.Reflection.Emit.ILGenerator pingIl = ping.GetILGenerator();
            pingIl.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_7);
            pingIl.Emit(System.Reflection.Emit.OpCodes.Ret);

            if (withLookupCaller) {
                System.Reflection.Emit.MethodBuilder caller = tb.DefineMethod(
                    "ResolveViaAccessTools",
                    MethodAttributes.Public | MethodAttributes.Static,
                    typeof(MethodInfo),
                    new Type[] { typeof(string), typeof(int) }
                );
                System.Reflection.Emit.ILGenerator cil = caller.GetILGenerator();
                cil.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                cil.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
                cil.Emit(System.Reflection.Emit.OpCodes.Call, typeof(AccessTools).GetMethod(
                    "GetMethodByModuleAndToken",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new Type[] { typeof(string), typeof(int) },
                    null
                ));
                cil.Emit(System.Reflection.Emit.OpCodes.Ret);
            }

            tb.CreateType();
            using (MemoryStream ms = new MemoryStream()) {
                pab.Save(ms);
                return ms.ToArray();
            }
        }

        private static MethodInfo InvokePersistedCaller(Assembly callerAsm, string mvidStr, int token) {
            Type t = callerAsm.GetType(callerAsm.GetName().Name + ".SampleTarget", true);
            MethodInfo m = t.GetMethod("ResolveViaAccessTools", BindingFlags.Public | BindingFlags.Static);
            try {
                return (MethodInfo)m.Invoke(null, new object[] { mvidStr, token });
            } catch (TargetInvocationException tie) {
                if (tie.InnerException != null) throw tie.InnerException;
                throw;
            }
        }

        private static void TestG1EngineSnapshotAndSafetyBoundaries() {
            byte[] uniqBytes = BuildPersistedAssemblyBytes("G1UnitUniqueTarget", false);
            byte[] dupBytes = BuildPersistedAssemblyBytes("G1UnitDupTarget", false);

            AssemblyLoadContext alcNormal = new AssemblyLoadContext("G1UnitNormal", false);
            AssemblyLoadContext alcDup1 = new AssemblyLoadContext("G1UnitDup1", false);
            AssemblyLoadContext alcDup2 = new AssemblyLoadContext("G1UnitDup2", false);
            AssemblyLoadContext alcCollectible = new AssemblyLoadContext("G1UnitCollectible", true);
            try {
                Assembly asmNormal = alcNormal.LoadFromStream(new MemoryStream(uniqBytes));
                Assembly asmDup1 = alcDup1.LoadFromStream(new MemoryStream(dupBytes));
                Assembly asmDup2 = alcDup2.LoadFromStream(new MemoryStream(dupBytes));
                Assembly asmColl = alcCollectible.LoadFromStream(new MemoryStream(BuildPersistedAssemblyBytes("G1UnitCollTarget", false)));

                System.Reflection.Emit.AssemblyBuilder dynAsm = System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
                    new AssemblyName("G1UnitDynamicAsm"),
                    System.Reflection.Emit.AssemblyBuilderAccess.Run
                );
                dynAsm.DefineDynamicModule("G1UnitDynamicMod");

                bool safePoint = false;
                bool shuttingDown = false;
                bool throwInGetAssemblies = false;
                bool triggerReentrantLookupInScan = false;
                int getAssembliesCalls = 0;
                List<Assembly> assemblyFeed = new List<Assembly> {
                    typeof(object).Assembly,
                    typeof(AccessTools).Assembly
                };

                HarmonyModuleCacheEngine engine = null;
                engine = new HarmonyModuleCacheEngine(
                    delegate() {
                        getAssembliesCalls++;
                        if (throwInGetAssemblies) {
                            throw new InvalidOperationException("Simulated partial scan failure");
                        }
                        if (triggerReentrantLookupInScan && engine != null) {
                            Module recMod;
                            bool recOk = engine.TryGetUniqueModule(typeof(AccessTools).Module.ModuleVersionId.ToString(), out recMod);
                            Assert(!recOk && recMod == null, "Reentrant lookup during scan must fail closed");
                        }
                        return assemblyFeed.ToArray();
                    },
                    delegate(Assembly asm) {
                        return AssemblyLoadContext.GetLoadContext(asm);
                    },
                    delegate() { return safePoint; },
                    delegate() { return shuttingDown; }
                );

                // 1. Not installed yet -> fallback without building
                Module outMod;
                Assert(!engine.TryGetUniqueModule(typeof(AccessTools).Module.ModuleVersionId.ToString(), out outMod), "Before MarkInstalled falls back");
                Assert(!engine.TryRebuildIfSafeAndNeeded(true, true), "Before MarkInstalled does not build");

                engine.MarkInstalled();

                // 2. Unsafe context defers rebuild; query falls back without touching scan or locking
                Assert(!engine.TryRebuildIfSafeAndNeeded(false, true) && getAssembliesCalls == 0, "Unsafe point skips rebuild");
                Assert(!engine.TryGetUniqueModule(typeof(AccessTools).Module.ModuleVersionId.ToString(), out outMod), "Unbuilt snapshot falls back");

                // 3. Reentrant lookup during scan falls back via FbReentrancy, snapshot still builds cleanly
                safePoint = true;
                triggerReentrantLookupInScan = true;
                Assert(engine.TryRebuildIfSafeAndNeeded(false, true), "Safe point builds snapshot");
                triggerReentrantLookupInScan = false;
                Assert(getAssembliesCalls == 1, "Built once");
                Assert(engine.GetStats(true).FbReentrancy == 1, "Reentrant query counted under FbReentrancy");

                // 4. Subsequent frame pumps in same generation are no-ops
                Assert(!engine.TryRebuildIfSafeAndNeeded(false, true) && getAssembliesCalls == 1, "No duplicate rebuild in same generation");

                // 5. Cache hit for unique static module; valid unknown GUID falls back via FbNotFound; bad GUID via FbBadGuid
                Assert(engine.TryGetUniqueModule(typeof(AccessTools).Module.ModuleVersionId.ToString("N"), out outMod) &&
                       object.ReferenceEquals(outMod, typeof(AccessTools).Module), "Hits unique module");
                Assert(!engine.TryGetUniqueModule("not-a-guid", out outMod) && outMod == null, "Bad GUID falls back");
                Assert(!engine.TryGetUniqueModule(null, out outMod) && outMod == null, "Null GUID falls back");
                Assert(!engine.TryGetUniqueModule(asmNormal.ManifestModule.ModuleVersionId.ToString(), out outMod), "Missing GUID falls back (not negative cached)");
                Assert(engine.GetStats(true).FbNotFound == 1 && engine.GetStats(true).FbBadGuid == 2, "Fallback counters categorized accurately");

                // 6. Burst AssemblyLoad coalesces multiple generations into at most 1 rebuild; new unique module now hits!
                assemblyFeed.Add(asmNormal);
                assemblyFeed.Add(asmDup1);
                assemblyFeed.Add(asmDup2);
                assemblyFeed.Add(asmColl);
                assemblyFeed.Add(dynAsm);
                engine.NotifyAssemblyLoaded();
                engine.NotifyAssemblyLoaded();
                long burstGen = engine.NotifyAssemblyLoaded();

                Assert(!engine.TryGetUniqueModule(typeof(AccessTools).Module.ModuleVersionId.ToString(), out outMod), "Stale generation forces fallback");
                Assert(engine.TryRebuildIfSafeAndNeeded(false, true), "Coalesced burst rebuilds once");
                Assert(getAssembliesCalls == 2 && engine.GetStats(true).SnapshotGeneration == burstGen, "Coalesced to latest generation in 1 scan");

                Assert(engine.TryGetUniqueModule(asmNormal.ManifestModule.ModuleVersionId.ToString(), out outMod) &&
                       object.ReferenceEquals(outMod, asmNormal.ManifestModule), "Newly loaded unique assembly hits cache (strong)");
                Assert(engine.TryGetUniqueModule(asmColl.ManifestModule.ModuleVersionId.ToString(), out outMod) &&
                       object.ReferenceEquals(outMod, asmColl.ManifestModule), "Unique non-dynamic collectible ALC assembly hits weak cache");
                Assert(!engine.TryGetUniqueModule(asmDup1.ManifestModule.ModuleVersionId.ToString(), out outMod), "Duplicate MVID across ALCs falls back");
                Assert(!engine.TryGetUniqueModule(dynAsm.ManifestModule.ModuleVersionId.ToString(), out outMod), "Dynamic assembly excluded and falls back");
                HarmonyModuleCacheStats burstStats = engine.GetStats(true);
                Assert(burstStats.StrongHits >= 1 && burstStats.WeakHits == 1 &&
                       burstStats.FbDuplicateMvid == 1 && burstStats.FbDynamicOrUnsupported == 1 &&
                       burstStats.AlcSubNewCount == 1,
                    "StrongHit/WeakHit/Duplicate/Dynamic/AlcSubNewCount tracked accurately: w=" + burstStats.WeakHits +
                    " dup=" + burstStats.FbDuplicateMvid + " dyn=" + burstStats.FbDynamicOrUnsupported + " sub=" + burstStats.AlcSubNewCount);

                // Rebuild again in a new generation -> same ALC must NOT re-subscribe (idempotent subscription)
                engine.NotifyAssemblyLoaded();
                Assert(engine.TryRebuildIfSafeAndNeeded(false, true), "Rebuilds cleanly on gen bump");
                Assert(engine.GetStats(true).AlcSubNewCount == 1, "Idempotent ALC subscription does not double-subscribe");

                // 7. Build failure must NOT publish partial snapshot & attempts at most once per generation
                throwInGetAssemblies = true;
                engine.NotifyAssemblyLoaded();
                Assert(!engine.TryRebuildIfSafeAndNeeded(false, true), "Failed build returns false");
                Assert(engine.GetStats(true).BuildErrorCount == 1, "BuildErrorCount incremented");
                Assert(!engine.TryRebuildIfSafeAndNeeded(false, true) && getAssembliesCalls == 4, "Same failed generation does not retry in tight loop");
                Assert(!engine.TryGetUniqueModule(typeof(AccessTools).Module.ModuleVersionId.ToString(), out outMod), "Prior stale snapshot never pretends to serve failed new generation");
                throwInGetAssemblies = false;

                // 8. Concurrent readers + generation flip stress (must never throw or return wrong module)
                engine.NotifyAssemblyLoaded();
                Assert(engine.TryRebuildIfSafeAndNeeded(false, true), "Recovered on next generation");
                Exception asyncErr = null;
                int stop = 0;
                Task[] workers = new Task[4];
                string targetGuid = typeof(AccessTools).Module.ModuleVersionId.ToString();
                for (int w = 0; w < workers.Length; w++) {
                    int wid = w;
                    workers[w] = Task.Run(delegate() {
                        try {
                            for (int iter = 0; iter < 500 && Volatile.Read(ref stop) == 0; iter++) {
                                if (wid == 0 && (iter % 100 == 50)) {
                                    engine.NotifyAssemblyLoaded();
                                    engine.TryRebuildIfSafeAndNeeded(true, false);
                                } else {
                                    Module rm;
                                    if (engine.TryGetUniqueModule(targetGuid, out rm)) {
                                        if (!object.ReferenceEquals(rm, typeof(AccessTools).Module)) {
                                            throw new Exception("Returned unexpected module under concurrency");
                                        }
                                    }
                                }
                            }
                        } catch (Exception ex) {
                            Volatile.Write(ref asyncErr, ex);
                            Volatile.Write(ref stop, 1);
                        }
                    });
                }
                Task.WaitAll(workers);
                Assert(asyncErr == null, "Concurrent readers/rebuilds threw: " + asyncErr);

                // 9. Shutdown disables cache immediately
                shuttingDown = true;
                Assert(!engine.TryGetUniqueModule(targetGuid, out outMod), "Shutdown immediately disables lookups");
                engine.Disable("TestShutdown");
                Assert(engine.GetStats(true).StatusTag == "Disabled(TestShutdown)", "Disabled status reflected accurately");
            } finally {
                alcCollectible.Unload();
            }
        }

        private static string _coexistPrefixOverrideGuid;
        private static bool _coexistPrefixSkip;
        private static int _coexistPrefixCalls;
        private static MethodInfo _coexistPostfixOverride;
        private static int _coexistPostfixCalls;
        private static int _coexistFinalizerCalls;
        private static bool _corruptTranspilerInvoked;

        private static bool TestCoexistPrefix(ref string moduleGUID, ref MethodInfo __result) {
            _coexistPrefixCalls++;
            if (_coexistPrefixOverrideGuid != null) {
                moduleGUID = _coexistPrefixOverrideGuid;
            }
            if (_coexistPrefixSkip) {
                __result = typeof(DummyTarget).GetMethod("GetValue", BindingFlags.Public | BindingFlags.Static);
                return false;
            }
            return true;
        }

        private static void TestCoexistPostfix(ref MethodInfo __result) {
            _coexistPostfixCalls++;
            if (_coexistPostfixOverride != null) {
                __result = _coexistPostfixOverride;
            }
        }

        private static Exception TestCoexistFinalizer(Exception __exception) {
            _coexistFinalizerCalls++;
            return __exception;
        }

        private static IEnumerable<CodeInstruction> IncompatibleEarlierTranspiler(IEnumerable<CodeInstruction> instructions, System.Reflection.Emit.ILGenerator il) {
            _corruptTranspilerInvoked = true;
            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            for (int i = 0; i < list.Count; i++) {
                if (list[i].opcode == System.Reflection.Emit.OpCodes.Call &&
                    list[i].operand is MethodInfo &&
                    ((MethodInfo)list[i].operand).DeclaringType == typeof(System.Threading.Tasks.Parallel)) {
                    // Define a real ILGenerator label on Pop inside the scan span so G1 detects unexpected IL shape cleanly.
                    System.Reflection.Emit.Label dummyLabel = il.DefineLabel();
                    list[i + 1].labels.Add(dummyLabel);
                    list.Insert(i + 1, new CodeInstruction(System.Reflection.Emit.OpCodes.Br, dummyLabel));
                    break;
                }
            }
            return list;
        }

        private static void TestG1RealHarmonyTranspilerCoexistenceAndMismatch() {
            byte[] callerAlphaBytes = BuildPersistedAssemblyBytes("G1CallerAlpha", true);
            byte[] callerBetaBytes = BuildPersistedAssemblyBytes("G1CallerBeta", true);
            byte[] lateTargetBytes = BuildPersistedAssemblyBytes("G1LateUniqueTarget", false);
            byte[] dupTargetBytes = BuildPersistedAssemblyBytes("G1RealDupTarget", false);
            byte[] collTargetBytes = BuildPersistedAssemblyBytes("G1RealCollTarget", false);

            AssemblyLoadContext alcA = new AssemblyLoadContext("G1AlcA", false);
            AssemblyLoadContext alcB = new AssemblyLoadContext("G1AlcB", false);
            AssemblyLoadContext alcLate = new AssemblyLoadContext("G1AlcLate", false);
            AssemblyLoadContext alcDup1 = new AssemblyLoadContext("G1AlcDup1", false);
            AssemblyLoadContext alcDup2 = new AssemblyLoadContext("G1AlcDup2", false);
            AssemblyLoadContext alcColl = new AssemblyLoadContext("G1AlcColl", true);

            Harmony g1Harmony = new Harmony("test.sts2.g1.host." + Guid.NewGuid().ToString("N"));
            Harmony thirdPartyHarmony = new Harmony("test.sts2.g1.thirdparty." + Guid.NewGuid().ToString("N"));
            MethodInfo target = typeof(AccessTools).GetMethod(
                "GetMethodByModuleAndToken",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(string), typeof(int) },
                null
            );
            Assert(target != null, "Resolved real AccessTools.GetMethodByModuleAndToken");

            // Test initial fail-closed rewrite rejection on tampered IL (copy-on-write must leave input intact)
            List<CodeInstruction> tampered = new List<CodeInstruction> {
                new CodeInstruction(System.Reflection.Emit.OpCodes.Ldnull, null),
                new CodeInstruction(System.Reflection.Emit.OpCodes.Ret, null)
            };
            List<CodeInstruction> ignoredOut;
            string ignoredReason;
            System.Reflection.Emit.DynamicMethod dm = new System.Reflection.Emit.DynamicMethod("G1Dummy", typeof(void), Type.EmptyTypes, typeof(Program));
            Assert(!HarmonyModuleCacheAdapter.TryRewriteModuleAndTokenInstructions(
                tampered,
                dm.GetILGenerator(),
                typeof(HarmonyModuleCacheBridge).GetMethod("TryGetUniqueModule", BindingFlags.Public | BindingFlags.Static),
                out ignoredOut,
                out ignoredReason
            ) && tampered.Count == 2, "Initial incompatible IL returns false and does not mutate input");

            MethodInfo expectedGetValue = typeof(DummyTarget).GetMethod("GetValue", BindingFlags.Public | BindingFlags.Static);
            MethodInfo expectedGetValueArg = typeof(DummyTarget).GetMethod("GetValueWithArg", BindingFlags.Public | BindingFlags.Static);
            string dummyMvid = expectedGetValue.Module.ModuleVersionId.ToString();
            int dummyToken = expectedGetValue.MetadataToken;
            int dummyArgToken = expectedGetValueArg.MetadataToken;

            _coexistPrefixOverrideGuid = null;
            _coexistPrefixSkip = false;
            _coexistPrefixCalls = 0;
            _coexistPostfixOverride = null;
            _coexistPostfixCalls = 0;
            _coexistFinalizerCalls = 0;
            _corruptTranspilerInvoked = false;

            HarmonyModuleCacheEngine prevEngine = HarmonyModuleCacheBridge.ActiveEngine;
            bool oldConfigFlag = CompatConfig.EnableHarmonyModuleCache;
            try {
                Assembly callerA = alcA.LoadFromStream(new MemoryStream(callerAlphaBytes));
                Assembly callerB = alcB.LoadFromStream(new MemoryStream(callerBetaBytes));

                // Pre-install baseline behavior via two independent caller assemblies
                MethodInfo baseA = InvokePersistedCaller(callerA, dummyMvid, dummyToken);
                MethodInfo baseB = InvokePersistedCaller(callerB, dummyMvid, dummyToken);
                Assert(baseA == expectedGetValue && baseB == expectedGetValue, "Baseline callers resolve expected MethodInfo");

                // Install G1 onto real AccessTools.GetMethodByModuleAndToken via PatchRegistry
                CompatConfig.ApplyExternalValues("G1RealTest", true, true, true, true, true, false, true, false, false, false, false, false, false);
                PatchRegistry reg = new PatchRegistry(g1Harmony);
                MethodInfo g1Transpiler = typeof(HarmonyModuleCacheAdapter).GetMethod("GetMethodByModuleAndTokenTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
                Assert(g1Transpiler != null, "Located G1 Transpiler");

                // Use HarmonyModuleCacheAdapter's real production TryInstall on isolated registry
                // Reset adapter install state via clean helper for repeatable test
                List<string> infoLogs = new List<string>();
                List<string> warnLogs = new List<string>();
                HarmonyModuleCacheAdapter.ResetForTest();
                HarmonyModuleCacheAdapter.TryInstall(
                    reg,
                    delegate(string m) { infoLogs.Add(m); },
                    delegate(string m) { warnLogs.Add(m); }
                );
                HarmonyModuleCacheStats st0 = HarmonyModuleCacheAdapter.GetStatsSnapshot();
                Assert(st0.StatusTag == "Active(Cached)" && st0.TranspilerApplyCount == 1 && st0.UniqueModuleCount > 0 && infoLogs.Count == 1 && warnLogs.Count == 0,
                    "Real 0Harmony G1 installed cleanly: status=" + st0.StatusTag + " unique=" + st0.UniqueModuleCount);

                // 1. Both independent calling assemblies hit G1 automatically without any caller whitelist
                long hBefore = HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits;
                MethodInfo hitA = InvokePersistedCaller(callerA, dummyMvid, dummyToken);
                MethodInfo hitB = InvokePersistedCaller(callerB, dummyMvid, dummyArgToken);
                long hAfter = HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits;
                Assert(hitA == expectedGetValue && hitB == expectedGetValueArg && (hAfter - hBefore) == 2,
                    "Two independent calling assemblies both hit G1: deltaHits=" + (hAfter - hBefore));

                // 2. Preserved native semantics: bad GUID throws FormatException, null throws ArgumentNullException, unknown GUID returns null, bad token throws
                bool threwFmt = false;
                try { InvokePersistedCaller(callerA, "invalid-guid", dummyToken); } catch (FormatException) { threwFmt = true; }
                Assert(threwFmt, "Invalid GUID still throws FormatException");

                bool threwNull = false;
                try { InvokePersistedCaller(callerA, null, dummyToken); } catch (ArgumentNullException) { threwNull = true; }
                Assert(threwNull, "Null GUID still throws ArgumentNullException");

                Assert(InvokePersistedCaller(callerA, Guid.NewGuid().ToString(), dummyToken) == null, "Unknown valid GUID still returns null");

                bool threwBadTok = false;
                try { InvokePersistedCaller(callerA, dummyMvid, 0x06FFFFFF); } catch (Exception) { threwBadTok = true; }
                Assert(threwBadTok, "Invalid metadata token on cached module still throws ResolveMethod exception");

                // 3. New assembly load invalidates & rebuilds at safe point -> hits cache on next call
                Assembly lateAsm = alcLate.LoadFromStream(new MemoryStream(lateTargetBytes));
                MethodInfo latePing = lateAsm.GetType("G1LateUniqueTarget.SampleTarget").GetMethod("Ping");
                HarmonyModuleCacheAdapter.OnAssemblyLoadEvent();
                HarmonyModuleCacheAdapter.TryPumpSafeRebuild();
                long hLateBefore = HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits;
                MethodInfo resolvedLate = InvokePersistedCaller(callerA, latePing.Module.ModuleVersionId.ToString(), latePing.MetadataToken);
                Assert(resolvedLate == latePing && HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits == hLateBefore + 1,
                    "Newly loaded assembly rebuilt on safe pump and hit cache");

                // 4. Unique collectible ALC hits WeakHits; Duplicate MVID across ALCs falls back safely via original path
                Assembly dup1 = alcDup1.LoadFromStream(new MemoryStream(dupTargetBytes));
                Assembly dup2 = alcDup2.LoadFromStream(new MemoryStream(dupTargetBytes));
                Assembly collAsm = alcColl.LoadFromStream(new MemoryStream(collTargetBytes));
                HarmonyModuleCacheAdapter.OnAssemblyLoadEvent();
                HarmonyModuleCacheAdapter.TryPumpSafeRebuild();

                long weakBefore = HarmonyModuleCacheAdapter.GetStatsSnapshot().WeakHits;
                MethodInfo collPing = collAsm.GetType("G1RealCollTarget.SampleTarget").GetMethod("Ping");
                MethodInfo resolvedColl = AccessTools.GetMethodByModuleAndToken(collPing.Module.ModuleVersionId.ToString(), collPing.MetadataToken);
                Assert(resolvedColl == collPing && HarmonyModuleCacheAdapter.GetStatsSnapshot().WeakHits == weakBefore + 1,
                    "Unique non-dynamic collectible ALC hit weak cache via real AccessTools");

                long dupBefore = HarmonyModuleCacheAdapter.GetStatsSnapshot().FbDuplicateMvid;
                MethodInfo dupPing = dup1.GetType("G1RealDupTarget.SampleTarget").GetMethod("Ping");
                MethodInfo resolvedDup = AccessTools.GetMethodByModuleAndToken(dupPing.Module.ModuleVersionId.ToString(), dupPing.MetadataToken);
                Assert(resolvedDup != null && HarmonyModuleCacheAdapter.GetStatsSnapshot().FbDuplicateMvid == dupBefore + 1,
                    "Duplicate MVID fell back cleanly via original scan");

                // 5. Third-party Prefix / Postfix / Finalizer coexistence on AccessTools.GetMethodByModuleAndToken
                MethodInfo mPre = typeof(Program).GetMethod("TestCoexistPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mPost = typeof(Program).GetMethod("TestCoexistPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mFin = typeof(Program).GetMethod("TestCoexistFinalizer", BindingFlags.NonPublic | BindingFlags.Static);
                thirdPartyHarmony.Patch(target, new HarmonyMethod(mPre), new HarmonyMethod(mPost), null, new HarmonyMethod(mFin));

                long hCoBefore = HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits;
                MethodInfo coRes = InvokePersistedCaller(callerB, dummyMvid, dummyToken);
                Assert(coRes == expectedGetValue && _coexistPrefixCalls == 1 && _coexistPostfixCalls == 1 && _coexistFinalizerCalls == 1 &&
                       HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits == hCoBefore + 1,
                    "Third-party Prefix/Postfix/Finalizer all run normally alongside G1 cache hit");

                // Prefix modifies moduleGUID to valid arg's module (same module here) + Postfix overrides result
                _coexistPostfixOverride = expectedGetValueArg;
                Assert(InvokePersistedCaller(callerA, dummyMvid, dummyToken) == expectedGetValueArg, "Postfix override honored with G1");
                _coexistPostfixOverride = null;

                // Prefix skips original (return false)
                _coexistPrefixSkip = true;
                long hSkipBefore = HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits;
                Assert(InvokePersistedCaller(callerA, dummyMvid, dummyArgToken) == expectedGetValue &&
                       HarmonyModuleCacheAdapter.GetStatsSnapshot().Hits == hSkipBefore,
                    "Prefix return false bypasses G1 body cleanly");
                _coexistPrefixSkip = false;

                // 6. Subsequent incompatible Transpiler installed with Priority.First triggers non-blocking self-deactivation
                MethodInfo mIncompat = typeof(Program).GetMethod("IncompatibleEarlierTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
                HarmonyMethod hmIncompat = new HarmonyMethod(mIncompat);
                hmIncompat.priority = Priority.First;
                thirdPartyHarmony.Patch(target, null, null, hmIncompat, null);

                Assert(_corruptTranspilerInvoked, "Incompatible third-party Transpiler applied without being blocked");
                HarmonyModuleCacheStats stAfterMismatch = HarmonyModuleCacheAdapter.GetStatsSnapshot();
                Assert(stAfterMismatch.Disabled && stAfterMismatch.StatusTag.StartsWith("Disabled(RebuildMismatch:", StringComparison.Ordinal) && warnLogs.Count == 1,
                    "G1 deactivated honestly on subsequent IL mismatch: " + stAfterMismatch.StatusTag);

                // Calling after self-deactivation continues working through original fallback path
                Assert(InvokePersistedCaller(callerA, dummyMvid, dummyToken) == expectedGetValue,
                    "Original resolution keeps working after G1 self-deactivation");
            } finally {
                try { thirdPartyHarmony.UnpatchAll(thirdPartyHarmony.Id); } catch {}
                try { g1Harmony.UnpatchAll(g1Harmony.Id); } catch {}
                HarmonyModuleCacheAdapter.ResetForTest();
                Volatile.Write(ref HarmonyModuleCacheBridge.ActiveEngine, prevEngine);
                if (!oldConfigFlag) CompatConfig.ResetDefaults();
                alcColl.Unload();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference CreateCollectiblePayloadNoInlining(
            byte[] asmBytes,
            string typeName,
            string contextName,
            HarmonyModuleCacheEngine optionalEngine,
            List<Assembly> optionalFeed,
            out WeakReference asmWr,
            out string mvidStr,
            out int pingToken
        ) {
            AssemblyLoadContext alc = new AssemblyLoadContext(contextName, true);
            Assembly asm = alc.LoadFromStream(new MemoryStream(asmBytes));
            MethodInfo ping = asm.GetType(typeName).GetMethod("Ping");
            mvidStr = ping.Module.ModuleVersionId.ToString();
            pingToken = ping.MetadataToken;
            asmWr = new WeakReference(asm, true);
            if (optionalFeed != null) {
                optionalFeed.Add(asm);
            }
            if (optionalEngine != null) {
                optionalEngine.NotifyAssemblyLoaded();
                Assert(optionalEngine.TryRebuildIfSafeAndNeeded(true, true), "Snapshot builds cleanly with collectible payload");
            }
            return new WeakReference(alc, true);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool QueryAndResolveOnceNoInlining(
            HarmonyModuleCacheEngine engine,
            string mvidStr,
            int pingToken,
            out bool cacheHit
        ) {
            Module mod;
            cacheHit = engine.TryGetUniqueModule(mvidStr, out mod);
            if (!cacheHit || mod == null) return false;
            MethodBase resolved = mod.ResolveMethod(pingToken);
            return resolved != null && resolved.Name == "Ping";
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UnloadFromWeakRefNoInlining(WeakReference alcWr) {
            AssemblyLoadContext alc = alcWr != null ? (alcWr.Target as AssemblyLoadContext) : null;
            if (alc != null) {
                alc.Unload();
            }
        }

        private static bool WaitForBoundedReclaim(WeakReference alcWr, WeakReference asmWr, int maxGcRounds) {
            for (int i = 0; i < maxGcRounds; i++) {
                if (!alcWr.IsAlive && !asmWr.IsAlive) return true;
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            return !alcWr.IsAlive && !asmWr.IsAlive;
        }

        private static void TestG1AlcReclaimAndWeakLoss() {
            byte[] payloadBytes = BuildPersistedAssemblyBytes("G1AlcReclaimMod", false);

            // 1. Baseline without G1 (bounded reclaim check)
            WeakReference baseAsmWr;
            string baseMvid;
            int baseTok;
            WeakReference baseAlcWr = CreateCollectiblePayloadNoInlining(
                payloadBytes, "G1AlcReclaimMod.SampleTarget", "G1BaseAlc", null, null,
                out baseAsmWr, out baseMvid, out baseTok
            );
            UnloadFromWeakRefNoInlining(baseAlcWr);
            Assert(WaitForBoundedReclaim(baseAlcWr, baseAsmWr, 25), "Baseline collectible ALC must reclaim within 25 GC rounds");

            // 2. With G1-ALC ON + live engine + live snapshot: must hit WeakHits, keep in-flight local Module valid,
            //    invalidate immediately on Unloading, and still allow bounded GC reclaim while engine & snapshot stay alive!
            List<Assembly> feed = new List<Assembly> { typeof(object).Assembly, typeof(AccessTools).Assembly };
            HarmonyModuleCacheEngine engine = new HarmonyModuleCacheEngine(
                delegate() { return feed.ToArray(); },
                delegate(Assembly asm) { return AssemblyLoadContext.GetLoadContext(asm); },
                delegate() { return true; },
                delegate() { return false; }
            );
            engine.MarkInstalled();

            WeakReference g1AsmWr;
            string g1Mvid;
            int g1Tok;
            WeakReference g1AlcWr = CreateCollectiblePayloadNoInlining(
                payloadBytes, "G1AlcReclaimMod.SampleTarget", "G1LiveAlc", engine, feed,
                out g1AsmWr, out g1Mvid, out g1Tok
            );

            bool hitOk;
            Assert(QueryAndResolveOnceNoInlining(engine, g1Mvid, g1Tok, out hitOk) && hitOk, "Live collectible payload hits weak cache and resolves token");
            Assert(engine.GetStats(true).WeakHits == 1, "WeakHits == 1");

            // Clear test feed (mirroring AppDomain dropping unloaded ALC once GC runs), trigger Unload, keep engine ALIVE!
            feed.RemoveAt(feed.Count - 1);
            UnloadFromWeakRefNoInlining(g1AlcWr);
            Assert(engine.GetStats(true).AlcUnloadingEvents == 1, "Unloading event observed immediately");

            // Queries right after Unloading observe generation change and fall back without hitting dead cache
            Module postUnloadMod;
            Assert(!engine.TryGetUniqueModule(g1Mvid, out postUnloadMod) && postUnloadMod == null,
                "Post-Unload lookup falls back safely");
            Assert(engine.GetStats(true).FbStaleOrNotReady >= 1, "Post-Unload fallback counted cleanly");

            // Bounded GC reclaim MUST succeed while engine & current snapshot stay alive!
            bool reclaimed = WaitForBoundedReclaim(g1AlcWr, g1AsmWr, 25);
            GC.KeepAlive(engine);
            Assert(reclaimed, "G1-ALC engine + live snapshot must NOT pin collectible ALC or Assembly past 25 GC rounds");

            // 3. Interleaved build + Unloading race: scan that observes Unloading mid-scan aborts publish;
            //    rebuilding while an unloading ALC is still in feed classifies it into UnloadingMvids AND preserves duplicate check!
            byte[] dupMixBytes = BuildPersistedAssemblyBytes("G1MixDupMod", false);
            AssemblyLoadContext alcStrongNonColl = new AssemblyLoadContext("G1MixStrongNonColl", false);
            AssemblyLoadContext alcWeakA = new AssemblyLoadContext("G1MixWeakA", true);
            AssemblyLoadContext alcWeakB = new AssemblyLoadContext("G1MixWeakB", true);
            try {
                Assembly aStrong = alcStrongNonColl.LoadFromStream(new MemoryStream(dupMixBytes));
                Assembly aWeakA = alcWeakA.LoadFromStream(new MemoryStream(dupMixBytes));
                Assembly aWeakB = alcWeakB.LoadFromStream(new MemoryStream(dupMixBytes));
                string mixMvidStr = aWeakA.ManifestModule.ModuleVersionId.ToString();

                // 3a: strong + weak mix -> DuplicateMvids
                feed.Clear();
                feed.Add(aStrong);
                feed.Add(aWeakA);
                engine.NotifyAssemblyLoaded();
                Assert(engine.TryRebuildIfSafeAndNeeded(true, true), "Strong+Weak snapshot built");
                Module mixOut;
                Assert(!engine.TryGetUniqueModule(mixMvidStr, out mixOut) && engine.GetStats(true).DuplicateMvidCount == 1,
                    "Strong+Weak same MVID classified as DuplicateMvid");

                // 3b: weak + weak mix -> DuplicateMvids
                feed.Clear();
                feed.Add(aWeakA);
                feed.Add(aWeakB);
                engine.NotifyAssemblyLoaded();
                Assert(engine.TryRebuildIfSafeAndNeeded(true, true), "Weak+Weak snapshot built");
                Assert(!engine.TryGetUniqueModule(mixMvidStr, out mixOut) && engine.GetStats(true).DuplicateMvidCount == 1,
                    "Weak+Weak same MVID classified as DuplicateMvid");

                // 3c: Unloading weak + live weak with SAME MVID both still enumerable -> MUST still be DuplicateMvid!
                alcWeakA.Unload();
                engine.NotifyAssemblyLoaded();
                Assert(engine.TryRebuildIfSafeAndNeeded(true, true), "Unloading+Live duplicate snapshot built");
                Assert(!engine.TryGetUniqueModule(mixMvidStr, out mixOut), "Unloading+Live duplicate falls back");
                HarmonyModuleCacheStats mixStats = engine.GetStats(true);
                Assert(mixStats.DuplicateMvidCount == 1 && mixStats.WeakModuleCount == 0 && mixStats.FbDuplicateMvid >= 1,
                    "Unloading old copy + live new copy of same MVID must remain DuplicateMvid (not treated as unique!)");

                // 3d: Unloading weak alone in feed -> classified as UnloadingMvids, falls back via FbUnloadingObserved
                feed.Clear();
                feed.Add(aWeakA);
                engine.NotifyAssemblyLoaded();
                Assert(engine.TryRebuildIfSafeAndNeeded(true, true), "Unloading-alone snapshot built");
                Assert(!engine.TryGetUniqueModule(mixMvidStr, out mixOut), "Unloading-alone lookup falls back");
                HarmonyModuleCacheStats unldStats = engine.GetStats(true);
                Assert(unldStats.UnloadingMvidCount == 1 && unldStats.FbUnloadingObserved >= 1,
                    "Unloading-only ALC module classified as UnloadingMvid and falls back: unld=" + unldStats.UnloadingMvidCount + " fb=" + unldStats.FbUnloadingObserved);

                // 3e: Unload interleaves DURING getAssemblies scan -> Unloading handler bumps generation mid-scan -> aborts stale publish!
                byte[] freshRaceBytes = BuildPersistedAssemblyBytes("G1RaceFresh", false);
                AssemblyLoadContext alcRace = new AssemblyLoadContext("G1RaceAlc", true);
                try {
                    bool unloadMidScan = false;
                    List<Assembly> raceFeed = new List<Assembly> {
                        alcRace.LoadFromStream(new MemoryStream(freshRaceBytes))
                    };
                    HarmonyModuleCacheEngine raceEngine = new HarmonyModuleCacheEngine(
                        delegate() {
                            if (unloadMidScan) {
                                unloadMidScan = false;
                                alcRace.Unload();
                            }
                            return raceFeed.ToArray();
                        },
                        delegate(Assembly asm) { return AssemblyLoadContext.GetLoadContext(asm); },
                        delegate() { return true; },
                        delegate() { return false; }
                    );
                    raceEngine.MarkInstalled();
                    Assert(raceEngine.TryRebuildIfSafeAndNeeded(true, true), "Initial race snapshot subscribes alcRace");
                    long genBeforeRace = raceEngine.GetStats(true).SnapshotGeneration;

                    unloadMidScan = true;
                    raceEngine.NotifyAssemblyLoaded();
                    Assert(!raceEngine.TryRebuildIfSafeAndNeeded(true, true) &&
                           raceEngine.GetStats(true).AlcUnloadingEvents == 1 &&
                           raceEngine.GetStats(true).StaleAbortedBuildCount == 1 &&
                           raceEngine.GetStats(true).SnapshotGeneration == genBeforeRace,
                        "Mid-scan ALC.Unload() aborts stale publish cleanly without publishing partial snapshot");
                } finally {
                    try { alcRace.Unload(); } catch {}
                }
            } finally {
                try { alcWeakB.Unload(); } catch {}
            }

            // 4. Weak target loss coalesced refresh: dead WeakReference on non-unloading state triggers ONE generation bump
            //    (no synchronous scan on lookup, no refresh storm on repeated lookups), then recovers WeakHits on safe pump!
            byte[] lossBytes = BuildPersistedAssemblyBytes("G1WeakLossMod", false);
            AssemblyLoadContext alcLossAlive = new AssemblyLoadContext("G1LossAliveAlc", true);
            try {
                List<Assembly> lossFeed = new List<Assembly>();
                bool lossSafe = false;
                int lossScans = 0;
                HarmonyModuleCacheEngine lossEngine = new HarmonyModuleCacheEngine(
                    delegate() {
                        lossScans++;
                        return lossFeed.ToArray();
                    },
                    delegate(Assembly asm) { return AssemblyLoadContext.GetLoadContext(asm); },
                    delegate() { return lossSafe; },
                    delegate() { return false; }
                );
                lossEngine.MarkInstalled();

                // Inject a snapshot containing a collectible WeakEntry whose target has been GC-collected,
                // while AlcState.UnloadingObserved == false (simulating wrapper loss without ALC unload event).
                WeakReference tempAsmWr;
                string tempMvid;
                int tempTok;
                WeakReference tempAlcWr = CreateCollectiblePayloadNoInlining(
                    lossBytes, "G1WeakLossMod.SampleTarget", "G1LossDeadTargetAlc", null, null,
                    out tempAsmWr, out tempMvid, out tempTok
                );
                Guid deadGuid = Guid.Parse(tempMvid);
                HarmonyAlcState fakeAliveState = new HarmonyAlcState();
                fakeAliveState.SubscriptionSucceeded = true;
                fakeAliveState.UnloadingObserved = false;
                Dictionary<Guid, HarmonyWeakModuleEntry> weakMap = new Dictionary<Guid, HarmonyWeakModuleEntry>();
                weakMap[deadGuid] = CreateDeadWeakEntryNoInlining(tempAlcWr, fakeAliveState);
                UnloadFromWeakRefNoInlining(tempAlcWr);
                Assert(WaitForBoundedReclaim(tempAlcWr, tempAsmWr, 25), "Dead target helper ALC reclaimed");

                long genAtInject = lossEngine.CurrentGeneration;
                lossEngine.InjectSnapshotForTest(new HarmonyModuleSnapshot(
                    genAtInject,
                    new Dictionary<Guid, Module>(),
                    weakMap,
                    new HashSet<Guid>(),
                    new HashSet<Guid>(),
                    new HashSet<Guid>()
                ));

                // First lookup sees dead target -> FbWeakTargetLost == 1, bumps generation ONCE (no sync scan!)
                Module lossModOut;
                Assert(!lossEngine.TryGetUniqueModule(tempMvid, out lossModOut) && lossScans == 0,
                    "Dead weak target falls back without synchronous scan");
                Assert(lossEngine.CurrentGeneration == genAtInject + 1 && lossEngine.GetStats(true).FbWeakTargetLost == 1,
                    "Dead weak target bumps generation once");

                // Second lookup immediately sees stale generation -> FbStaleOrNotReady, no second bump / storm
                Assert(!lossEngine.TryGetUniqueModule(tempMvid, out lossModOut) && lossEngine.CurrentGeneration == genAtInject + 1,
                    "Subsequent lookup does not storm generation bumps");

                // Now populate live assembly in feed; unsafe context defers, safe context rebuilds ONCE and recovers WeakHits!
                Assembly liveAfterLoss = alcLossAlive.LoadFromStream(new MemoryStream(lossBytes));
                string liveLossMvid = liveAfterLoss.ManifestModule.ModuleVersionId.ToString();
                lossFeed.Add(liveAfterLoss);

                Assert(!lossEngine.TryRebuildIfSafeAndNeeded(false, true) && lossScans == 0, "Unsafe context still defers refresh rebuild");
                lossSafe = true;
                Assert(lossEngine.TryRebuildIfSafeAndNeeded(false, true) && lossScans == 1, "Safe point runs single coalesced refresh rebuild");
                Assert(lossEngine.TryGetUniqueModule(liveLossMvid, out lossModOut) &&
                       object.ReferenceEquals(lossModOut, liveAfterLoss.ManifestModule) &&
                       lossEngine.GetStats(true).WeakHits == 1,
                    "Weak cache hits recover after coalesced safe refresh");
            } finally {
                try { alcLossAlive.Unload(); } catch {}
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static HarmonyWeakModuleEntry CreateDeadWeakEntryNoInlining(WeakReference alcWr, HarmonyAlcState state) {
            AssemblyLoadContext alc = alcWr.Target as AssemblyLoadContext;
            foreach (Assembly a in alc.Assemblies) {
                return new HarmonyWeakModuleEntry(a.ManifestModule, state);
            }
            throw new InvalidOperationException("Missing module in temp ALC");
        }

        private static bool AlwaysFalsePatchChecker(MethodBase m) { return false; }

        private static List<AbstractModel> _g3PostfixAppended;

        private static void G3DummyIteratePostfix(ref IEnumerable<AbstractModel> __result) {
            if (_g3PostfixAppended != null && _g3PostfixAppended.Count > 0) {
                __result = ConcatModelsForTest(__result, _g3PostfixAppended);
            }
        }

        private static void G3DummySideGetterPrefix() { }

        private static IEnumerable<AbstractModel> ConcatModelsForTest(
            IEnumerable<AbstractModel> first,
            IEnumerable<AbstractModel> second
        ) {
            if (first != null) {
                foreach (AbstractModel m in first) yield return m;
            }
            if (second != null) {
                foreach (AbstractModel m in second) yield return m;
            }
        }

        private static object CreateUninitialized(Type t) {
            return System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t);
        }

        private static void SetBackingField(object target, string propName, object value) {
            Type t = target.GetType();
            while (t != null) {
                FieldInfo fi = t.GetField("<" + propName + ">k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                if (fi != null) {
                    fi.SetValue(target, value);
                    return;
                }
                t = t.BaseType;
            }
            throw new InvalidOperationException("Backing field not found: " + propName);
        }

        private static void SetPrivateField(object target, string fieldName, object value) {
            Type t = target.GetType();
            while (t != null) {
                FieldInfo fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (fi != null) {
                    fi.SetValue(target, value);
                    return;
                }
                t = t.BaseType;
            }
            throw new InvalidOperationException("Field not found: " + fieldName);
        }

        private static Player CreateTestPlayer(ulong netId, bool activeForHooks) {
            Type playerType = typeof(MegaCrit.Sts2.Core.Entities.Players.Player);
            ConstructorInfo[] ctors = playerType.GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            ConstructorInfo ctor = null;
            for (int i = 0; i < ctors.Length; i++) {
                if (ctors[i].GetParameters().Length >= 10) {
                    ctor = ctors[i];
                    break;
                }
            }
            Assert(ctor != null, "Player private constructor found");
            ParameterInfo[] ps = ctor.GetParameters();
            object[] args = new object[ps.Length];
            args[0] = null; // CharacterModel
            args[1] = netId;
            args[2] = 80;
            args[3] = 80;
            args[4] = 3;
            args[5] = 99;
            args[6] = 3;
            args[7] = 0;
            args[8] = Activator.CreateInstance(typeof(MegaCrit.Sts2.Core.Runs.RelicGrabBag));
            args[9] = (MegaCrit.Sts2.Core.Unlocks.UnlockState)CreateUninitialized(typeof(MegaCrit.Sts2.Core.Unlocks.UnlockState));
            Player p = (Player)ctor.Invoke(args);
            if (!activeForHooks) {
                p.DeactivateHooks();
            }
            return p;
        }

        private static void InvokeAttachCreature(CombatState state, Creature c) {
            MethodInfo attach = typeof(CombatState).GetMethod("AttachCreature", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert(attach != null, "CombatState.AttachCreature resolved");
            attach.Invoke(state, new object[] { c });
        }

        private static Creature CreateTestMonsterCreature(CombatState state, CombatSide side) {
            MonsterModel monster = (MonsterModel)CreateUninitialized(typeof(MegaCrit.Sts2.Core.Models.Monsters.TestSubject));
            SetBackingField(monster, "IsMutable", true);
            Creature c = new Creature(monster, side, null);
            InvokeAttachCreature(state, c);
            state.AddCreature(c);
            return c;
        }

        private static void AddTestPower(Creature c) {
            PowerModel pw = (PowerModel)CreateUninitialized(typeof(MegaCrit.Sts2.Core.Models.Powers.StrengthPower));
            SetBackingField(pw, "IsMutable", true);
            SetPrivateField(pw, "_owner", c);
            FieldInfo fPowers = typeof(Creature).GetField("_powers", BindingFlags.Instance | BindingFlags.NonPublic);
            List<PowerModel> list = (List<PowerModel>)fPowers.GetValue(c);
            list.Add(pw);
        }

        private static void AddTestRelic(Player p) {
            Type relicType = typeof(MegaCrit.Sts2.Core.Models.RelicModel);
            Type concreteRelic = null;
            Type[] all = typeof(CombatState).Assembly.GetTypes();
            for (int i = 0; i < all.Length; i++) {
                if (!all[i].IsAbstract && relicType.IsAssignableFrom(all[i]) && all[i].Name == "BurningBlood") {
                    concreteRelic = all[i];
                    break;
                }
            }
            Assert(concreteRelic != null, "BurningBlood relic type resolved");
            RelicModel relic = (RelicModel)CreateUninitialized(concreteRelic);
            SetBackingField(relic, "IsMutable", true);
            p.AddRelicInternal(relic);
        }

        private static Creature AttachPlayerCreature(CombatState state, Player player, CombatSide side) {
            Creature c = new Creature(player, 50, 50);
            SetBackingField(c, "Side", side);
            InvokeAttachCreature(state, c);
            state.AddCreature(c);
            return c;
        }

        private static List<AbstractModel> CollectListeners(CombatState state) {
            List<AbstractModel> items = new List<AbstractModel>();
            foreach (AbstractModel m in state.IterateHookListeners()) {
                items.Add(m);
            }
            return items;
        }

        private static void AssertSequenceReferenceEqual(IList<AbstractModel> expected, IList<AbstractModel> actual, string msg) {
            Assert(expected.Count == actual.Count, msg + " (count " + expected.Count + " vs " + actual.Count + ")");
            for (int i = 0; i < expected.Count; i++) {
                Assert(object.ReferenceEquals(expected[i], actual[i]), msg + " (mismatch at index " + i + ")");
            }
        }

        // Install a second Harmony owner on the actual game iterator. Check the
        // factory and its Dispose hook as well as the resulting listener sequence.
        private static class ForeignListenerPool {
            private const string Owner = "Sts2PerfCompatFix.VerifyLogic.G3.ForeignPool";
            private static readonly Dictionary<object, List<AbstractModel>> Loans = new Dictionary<object, List<AbstractModel>>();
            private static int _rented, _returned;

            private static List<AbstractModel> Rent(int capacity, object iterator) {
                var list = new List<AbstractModel>(capacity);
                Loans.Add(iterator, list);
                _rented++;
                return list;
            }

            private static void Release(object __instance) {
                List<AbstractModel> list;
                if (!Loans.TryGetValue(__instance, out list)) return;
                Loans.Remove(__instance);
                list.Clear();
                _returned++;
            }

            private static IEnumerable<CodeInstruction> ReplaceConstructor(IEnumerable<CodeInstruction> instructions) {
                var code = new List<CodeInstruction>(instructions);
                var ctor = typeof(List<AbstractModel>).GetConstructor(new[] { typeof(int) });
                int index = code.FindIndex(x => x.opcode == OpCodes.Newobj && object.Equals(x.operand, ctor));
                if (index < 0) throw new InvalidOperationException("Missing listener constructor");
                code[index].opcode = OpCodes.Ldarg_0;
                code[index].operand = null;
                code.Insert(index + 1, new CodeInstruction(OpCodes.Call, typeof(ForeignListenerPool).GetMethod(
                    "Rent", BindingFlags.Static | BindingFlags.NonPublic)));
                return code;
            }

            private static IEnumerable<CodeInstruction> UnrecognizedLayout(IEnumerable<CodeInstruction> instructions) {
                var code = new List<CodeInstruction>(instructions);
                var ctor = typeof(List<AbstractModel>).GetConstructor(new[] { typeof(int) });
                int index = code.FindIndex(x => x.opcode == OpCodes.Newobj && object.Equals(x.operand, ctor));
                code.Insert(index, new CodeInstruction(OpCodes.Nop));
                return code;
            }

            internal static void Check(MethodInfo moveNext, CombatState solo, CombatState multi,
                List<AbstractModel> expectedSolo, List<AbstractModel> expectedMulti) {
                var pool = new Harmony(Owner);
                const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
                var dispose = moveNext.DeclaringType.GetInterfaceMap(typeof(IDisposable)).TargetMethods[0];
                _rented = _returned = 0;
                try {
                    var unknown = new HarmonyMethod(typeof(ForeignListenerPool).GetMethod("UnrecognizedLayout", flags));
                    unknown.priority = Priority.First;
                    pool.Patch(moveNext, null, null, unknown, null);
                    Assert(!CombatStateHookCapacityAdapter.GetStatsSnapshot().Installed && !ListenerSnapshotPool.Enabled,
                        "Unrecognized replacement keeps the game implementation");
                    AssertSequenceReferenceEqual(expectedSolo, CollectListeners(solo), "Unrecognized layout parity");
                    pool.UnpatchAll(Owner);
                    var restored = CombatStateHookCapacityAdapter.GetStatsSnapshot();
                    Assert(restored.Installed && restored.FailureReason == null, "Removal restores capacity status");

                    var factory = new HarmonyMethod(typeof(ForeignListenerPool).GetMethod("ReplaceConstructor", flags));
                    factory.priority = Priority.First;
                    pool.Patch(dispose, null, new HarmonyMethod(typeof(ForeignListenerPool).GetMethod("Release", flags)), null, null);
                    pool.Patch(moveNext, null, null, factory, null);
                    var active = CombatStateHookCapacityAdapter.GetStatsSnapshot();
                    Assert(active.Installed && active.TranspilerApplyCount > restored.TranspilerApplyCount &&
                        !ListenerSnapshotPool.Enabled, "Capacity stays active without taking ownership of foreign lists");
                    var actual = new List<AbstractModel>();
                    using (var outer = solo.IterateHookListeners().GetEnumerator()) {
                        Assert(outer.MoveNext() && Loans.Count == 1, "Outer list checked out");
                        actual.Add(outer.Current);
                        using (var inner = multi.IterateHookListeners().GetEnumerator()) {
                            Assert(inner.MoveNext() && Loans.Count == 2, "Nested listener loans are independent");
                        }
                        Assert(Loans.Count == 1 && _returned == 1, "Early disposal returns only the inner list");
                        AssertSequenceReferenceEqual(expectedMulti, CollectListeners(multi), "External pool nested parity");
                        while (outer.MoveNext()) actual.Add(outer.Current);
                    }
                    AssertSequenceReferenceEqual(expectedSolo, actual, "External pool resumed parity");
                    Assert(Loans.Count == 0 && _rented == 3 && _returned == 3, "Foreign owner reclaimed each list once");
                } finally {
                    pool.UnpatchAll(Owner);
                    Loans.Clear();
                }
            }
        }

        private static List<AbstractModel> CapacityFactory(int n, object iterator) { return new List<AbstractModel>(n); }
        private static object WrongCapacityFactory(int n, object iterator) { return null; }
        private static List<AbstractModel> SimpleCapacityFactory(int n) { return new List<AbstractModel>(n); }
        private static List<AbstractModel> WrongCapacityType(long n, object iterator) { return null; }
        private static List<AbstractModel> WrongOwnerType(int n, string iterator) { return null; }
        private static List<AbstractModel> GenericCapacityFactory<T>(int n, object iterator) { return null; }

        private static void TestG3CombatHookCapacity() {
            // 1. Dynamic state-machine resolution (no hardcoded d__74)
            MethodInfo moveNext;
            string smName;
            string smErr;
            Assert(CombatStateHookCapacityAdapter.TryResolveIterateHookListenersMoveNext(out moveNext, out smName, out smErr),
                "Resolve IterateHookListeners MoveNext dynamically: " + smErr);
            Assert(moveNext != null && !string.IsNullOrEmpty(smName) && moveNext.Name == "MoveNext",
                "Resolved state machine MoveNext");

            // 2. IL rewrite fail-closed checks on real MoveNext + malformed patterns
            PropertyInfo csPlayersProp = typeof(CombatState).GetProperty("Players", BindingFlags.Instance | BindingFlags.Public);
            PropertyInfo icsPlayersProp = typeof(ICombatState).GetProperty("Players", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo csPlayersGetter = csPlayersProp.GetGetMethod(true);
            MethodInfo icsPlayersGetter = icsPlayersProp.GetGetMethod(true);
            ConstructorInfo listCtor = typeof(List<AbstractModel>).GetConstructor(new Type[] { typeof(int) });
            MethodInfo countHelper = typeof(CombatStateHookCapacityBridge).GetMethod("CountPlayersZeroAlloc", BindingFlags.Public | BindingFlags.Static);
            MethodInfo roCountGetter = typeof(IReadOnlyCollection<Player>).GetProperty("Count").GetGetMethod(true);

            ILGenerator dummyIl = new DynamicMethod("g3_il_tmp", typeof(void), Type.EmptyTypes).GetILGenerator();
            List<CodeInstruction> realIns = PatchProcessor.GetOriginalInstructions(moveNext, dummyIl);
            List<CodeInstruction> rewritten;
            string failReason;
            Assert(CombatStateHookCapacityAdapter.TryRewriteCapacityExpression(
                realIns, csPlayersGetter, icsPlayersGetter, listCtor, countHelper, out rewritten, out failReason),
                "Real MoveNext IL rewrites cleanly: " + failReason);
            Assert(rewritten.Count == realIns.Count - 1, "Single Players.Count pair replaced by CountPlayersZeroAlloc");

            // List capacity consumers are independent of the allocation strategy.
            foreach (string name in new string[] { "CapacityFactory", "SimpleCapacityFactory", "WrongCapacityFactory",
                "WrongCapacityType", "WrongOwnerType", "GenericCapacityFactory", "Branched", "BranchToOwner", "Truncated" }) {
                var instructions = new List<CodeInstruction>(realIns);
                int index = instructions.FindIndex(c => c.opcode == OpCodes.Newobj && object.Equals(c.operand, listCtor));
                Assert(index >= 0, "Find verified list constructor");
                instructions.RemoveAt(index);
                if (name != "SimpleCapacityFactory") instructions.Insert(index++, new CodeInstruction(OpCodes.Ldarg_0));
                string key = name == "Branched" || name == "BranchToOwner" || name == "Truncated" ? "CapacityFactory" : name;
                MethodInfo factory = MethodBase.GetCurrentMethod().DeclaringType.GetMethod(key, BindingFlags.Static | BindingFlags.NonPublic);
                var call = new CodeInstruction(OpCodes.Call, factory);
                if (name == "Branched") call.labels.Add(new Label());
                if (name == "BranchToOwner") instructions[index - 1].labels.Add(new Label());
                if (name != "Truncated") instructions.Insert(index, call);
                else instructions.RemoveRange(index, instructions.Count - index);
                bool ok = CombatStateHookCapacityAdapter.TryRewriteCapacityExpression(
                    instructions, csPlayersGetter, icsPlayersGetter, listCtor, countHelper, out rewritten, out failReason);
                bool expected = name == "SimpleCapacityFactory" || name == "CapacityFactory";
                Assert(ok == expected, "Unexpected capacity match for " + name);
                if (ok) Assert(rewritten.Count == instructions.Count - 1 && rewritten[index - 1].Calls(factory) &&
                    (name == "SimpleCapacityFactory" || rewritten[index - 2].opcode == OpCodes.Ldarg_0),
                    "Preserve external owner and list factory");
            }

            // Missing pattern fails closed
            List<CodeInstruction> noMatch = new List<CodeInstruction>();
            for (int i = 0; i < 10; i++) noMatch.Add(new CodeInstruction(OpCodes.Nop));
            Assert(!CombatStateHookCapacityAdapter.TryRewriteCapacityExpression(
                noMatch, csPlayersGetter, icsPlayersGetter, listCtor, countHelper, out rewritten, out failReason) &&
                failReason == "CapacityPatternNotFound",
                "Missing capacity pattern fails closed");

            // Multiple matches fail closed
            List<CodeInstruction> dupMatch = new List<CodeInstruction>();
            for (int rep = 0; rep < 2; rep++) {
                dupMatch.Add(new CodeInstruction(OpCodes.Ldloc_2));
                dupMatch.Add(new CodeInstruction(OpCodes.Call, csPlayersGetter));
                dupMatch.Add(new CodeInstruction(OpCodes.Callvirt, roCountGetter));
                dupMatch.Add(new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)50));
                dupMatch.Add(new CodeInstruction(OpCodes.Mul));
                dupMatch.Add(new CodeInstruction(OpCodes.Newobj, listCtor));
            }
            Assert(!CombatStateHookCapacityAdapter.TryRewriteCapacityExpression(
                dupMatch, csPlayersGetter, icsPlayersGetter, listCtor, countHelper, out rewritten, out failReason) &&
                failReason == "MultipleCapacityPatternMatches(2)",
                "Multiple capacity patterns fail closed");

            // Branch label on target getter instruction fails closed
            List<CodeInstruction> labeledMatch = new List<CodeInstruction>();
            labeledMatch.Add(new CodeInstruction(OpCodes.Nop));
            labeledMatch.Add(new CodeInstruction(OpCodes.Ldloc_2));
            CodeInstruction labeledCall = new CodeInstruction(OpCodes.Call, csPlayersGetter);
            labeledCall.labels.Add(new Label());
            labeledMatch.Add(labeledCall);
            labeledMatch.Add(new CodeInstruction(OpCodes.Callvirt, roCountGetter));
            labeledMatch.Add(new CodeInstruction(OpCodes.Ldc_I4_S, (sbyte)50));
            labeledMatch.Add(new CodeInstruction(OpCodes.Mul));
            labeledMatch.Add(new CodeInstruction(OpCodes.Newobj, listCtor));
            labeledMatch.Add(new CodeInstruction(OpCodes.Ret));
            Assert(!CombatStateHookCapacityAdapter.TryRewriteCapacityExpression(
                labeledMatch, csPlayersGetter, icsPlayersGetter, listCtor, countHelper, out rewritten, out failReason) &&
                failReason == "TargetInstructionsHaveLabelsOrBlocks",
                "Branch label on replaced instruction fails closed");

            // 3. Conservative side-effect check skips when Players / PlayerCreatures / Creatures / Allies / Enemies has external patches
            string sideReason;
            Assert(CombatStateHookCapacityAdapter.DetectSideEffectPatches(delegate(MethodBase m) {
                return m != null && m.Name == "get_PlayerCreatures";
            }, out sideReason) && sideReason == "ExternalPatchOn:CombatState.PlayerCreatures",
                "Side-effect check detects external getter patches conservatively");

            // Synthetic Patches metadata fixture covering InnerPrefixes and InnerPostfixes detection logic
            MethodInfo dummyPrefixMi = typeof(Program).GetMethod("G3DummySideGetterPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            Patch synthPatch = new Patch(dummyPrefixMi, 0, "synth.owner", 400, null, null, false);
            Assert(!CombatStateHookCapacityAdapter.HasAnyPatchInInfo(new Patches(null, null, null, null, null, null)),
                "Empty Patches metadata returns false");
            Assert(CombatStateHookCapacityAdapter.HasAnyPatchInInfo(new Patches(null, null, null, null, new Patch[] { synthPatch }, null)),
                "HasAnyPatchInInfo detects InnerPrefixes metadata");
            Assert(CombatStateHookCapacityAdapter.HasAnyPatchInInfo(new Patches(null, null, null, null, null, new Patch[] { synthPatch })),
                "HasAnyPatchInInfo detects InnerPostfixes metadata");

            // 4. Real sts2.dll + real 0Harmony end-to-end equivalence & allocation verification
            // Build scenarios covering: Empty(0), Solo+Summon+Powers(>50 growth), MultiPlayer(inactive+active+summon), EnemyPlayer+DuplicatePlayer
            CombatState emptyState = new CombatState();

            CombatState soloState = new CombatState();
            Player p1 = CreateTestPlayer(1UL, true);
            AttachPlayerCreature(soloState, p1, CombatSide.Player);
            AddTestRelic(p1);
            // Add >55 powers so List<AbstractModel>(50) actually grows beyond initial capacity!
            Creature soloSummon = CreateTestMonsterCreature(soloState, CombatSide.Player);
            for (int i = 0; i < 60; i++) AddTestPower(soloSummon);
            Creature soloEnemy = CreateTestMonsterCreature(soloState, CombatSide.Enemy);
            AddTestPower(soloEnemy);

            CombatState multiState = new CombatState();
            Player mp1 = CreateTestPlayer(10UL, true);
            Player mp2 = CreateTestPlayer(20UL, false); // IsActiveForHooks = false, still counted in Players.Count!
            Player mp3 = CreateTestPlayer(30UL, true);
            AttachPlayerCreature(multiState, mp1, CombatSide.Player);
            AttachPlayerCreature(multiState, mp2, CombatSide.Player);
            AttachPlayerCreature(multiState, mp3, CombatSide.Player);
            AddTestRelic(mp1);
            AddTestRelic(mp3);
            CreateTestMonsterCreature(multiState, CombatSide.Player);
            CreateTestMonsterCreature(multiState, CombatSide.Enemy);
            CreateTestMonsterCreature(multiState, CombatSide.Enemy);

            CombatState edgeState = new CombatState();
            Player ep1 = CreateTestPlayer(99UL, true);
            AttachPlayerCreature(edgeState, ep1, CombatSide.Player);
            AttachPlayerCreature(edgeState, ep1, CombatSide.Player); // duplicate Player ref on Allies
            AttachPlayerCreature(edgeState, ep1, CombatSide.Enemy);  // IsPlayer creature on Enemies side

            Assert(CombatStateHookCapacityBridge.CountPlayersZeroAlloc(emptyState) == emptyState.Players.Count, "Pre-patch count empty");
            Assert(CombatStateHookCapacityBridge.CountPlayersZeroAlloc(soloState) == soloState.Players.Count, "Pre-patch count solo");
            Assert(CombatStateHookCapacityBridge.CountPlayersZeroAlloc(multiState) == multiState.Players.Count, "Pre-patch count multi");
            Assert(CombatStateHookCapacityBridge.CountPlayersZeroAlloc(edgeState) == edgeState.Players.Count &&
                   edgeState.Players.Count == 3, "Pre-patch count preserves duplicates and Enemies-side players");

            // Verify zero allocation on CountPlayersZeroAlloc itself (after warmup)
            int warmCnt = CombatStateHookCapacityBridge.CountPlayersZeroAlloc(multiState);
            long bStart = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) {
                warmCnt += CombatStateHookCapacityBridge.CountPlayersZeroAlloc(multiState);
            }
            long bZero = GC.GetAllocatedBytesForCurrentThread() - bStart;
            Assert(warmCnt > 0 && bZero == 0L, "CountPlayersZeroAlloc allocates 0 bytes (actual=" + bZero + ")");

            // Attach an external Postfix on CombatState.IterateHookListeners (RitsuLib compatibility scenario)
            Harmony extHarmony = new Harmony("Sts2PerfCompatFix.VerifyLogic.G3.ExtPostfix");
            Harmony capHarmony = new Harmony("Sts2PerfCompatFix.VerifyLogic.G3");
            MethodInfo iterOuter = typeof(CombatState).GetMethod("IterateHookListeners", Type.EmptyTypes);
            MethodInfo dummyPostfix = typeof(Program).GetMethod("G3DummyIteratePostfix", BindingFlags.NonPublic | BindingFlags.Static);
            PowerModel extraModel = (PowerModel)CreateUninitialized(typeof(MegaCrit.Sts2.Core.Models.Powers.StrengthPower));
            _g3PostfixAppended = new List<AbstractModel> { extraModel };
            extHarmony.Patch(iterOuter, null, new HarmonyMethod(dummyPostfix), null, null);

            bool oldCapFlag = CompatConfig.EnableCombatHookCapacity;
            try {
                // Capture BEFORE outputs
                List<AbstractModel> baseEmpty = CollectListeners(emptyState);
                List<AbstractModel> baseSolo = CollectListeners(soloState);
                List<AbstractModel> baseMulti = CollectListeners(multiState);
                List<AbstractModel> baseEdge = CollectListeners(edgeState);

                // Warm up & measure BEFORE allocations (200 iterations of IterateHookListeners full consumption)
                for (int i = 0; i < 10; i++) {
                    foreach (AbstractModel m in multiState.IterateHookListeners()) { }
                }
                long beforeAlloc0 = GC.GetAllocatedBytesForCurrentThread();
                int beforeCountSum = 0;
                for (int i = 0; i < 200; i++) {
                    foreach (AbstractModel m in multiState.IterateHookListeners()) { beforeCountSum++; }
                }
                long beforeAllocBytes = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc0;

                // Side-effect guard refusal test through TryInstall (mocked Players + real Harmony Allies & Enemies getters)
                CompatConfig.ApplyExternalValues("G3SideTest", true, true, true, true, true, false, false, true, false, false, false, false, false, false);
                CombatStateHookCapacityAdapter.ResetForTest();
                PatchRegistry skipReg = new PatchRegistry(capHarmony);
                List<string> skipWarns = new List<string>();
                CombatStateHookCapacityAdapter.TryInstall(
                    skipReg,
                    delegate(MethodBase mb) { return mb != null && mb.Name == "get_Players"; },
                    delegate(string s) { },
                    delegate(string s) { skipWarns.Add(s); }
                );
                Assert(!CombatStateHookCapacityAdapter.GetStatsSnapshot().Installed && skipWarns.Count == 1,
                    "TryInstall skips conservatively when Players getter is patched externally");

                Harmony sideHarmony = new Harmony("Sts2PerfCompatFix.VerifyLogic.G3.SideGetters");
                MethodInfo alliesGetter = typeof(CombatState).GetProperty("Allies").GetGetMethod(true);
                MethodInfo enemiesGetter = typeof(CombatState).GetProperty("Enemies").GetGetMethod(true);
                MethodInfo sidePrefixMi = typeof(Program).GetMethod("G3DummySideGetterPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                try {
                    sideHarmony.Patch(alliesGetter, new HarmonyMethod(sidePrefixMi), null, null, null);
                    string alliesSideReason;
                    Assert(CombatStateHookCapacityAdapter.DetectSideEffectPatches(CombatStateHookCapacityAdapter.HasAnyHarmonyPatch, out alliesSideReason) &&
                           alliesSideReason == "ExternalPatchOn:CombatState.Allies",
                        "Real Harmony prefix on CombatState.Allies detected");
                    CombatStateHookCapacityAdapter.ResetForTest();
                    List<string> alliesWarns = new List<string>();
                    CombatStateHookCapacityAdapter.TryInstall(new PatchRegistry(capHarmony), null, delegate(string s) { }, delegate(string s) { alliesWarns.Add(s); });
                    Assert(!CombatStateHookCapacityAdapter.GetStatsSnapshot().Installed && alliesWarns.Count == 1,
                        "TryInstall skips conservatively when CombatState.Allies has real Harmony prefix");
                    sideHarmony.UnpatchAll("Sts2PerfCompatFix.VerifyLogic.G3.SideGetters");

                    sideHarmony.Patch(enemiesGetter, new HarmonyMethod(sidePrefixMi), null, null, null);
                    string enemiesSideReason;
                    Assert(CombatStateHookCapacityAdapter.DetectSideEffectPatches(CombatStateHookCapacityAdapter.HasAnyHarmonyPatch, out enemiesSideReason) &&
                           enemiesSideReason == "ExternalPatchOn:CombatState.Enemies",
                        "Real Harmony prefix on CombatState.Enemies detected");
                    CombatStateHookCapacityAdapter.ResetForTest();
                    List<string> enemiesWarns = new List<string>();
                    CombatStateHookCapacityAdapter.TryInstall(new PatchRegistry(capHarmony), null, delegate(string s) { }, delegate(string s) { enemiesWarns.Add(s); });
                    Assert(!CombatStateHookCapacityAdapter.GetStatsSnapshot().Installed && enemiesWarns.Count == 1,
                        "TryInstall skips conservatively when CombatState.Enemies has real Harmony prefix");
                } finally {
                    sideHarmony.UnpatchAll("Sts2PerfCompatFix.VerifyLogic.G3.SideGetters");
                }

                // Now install G3 cleanly via real PatchRegistry + 0Harmony using real HasAnyHarmonyPatch
                CombatStateHookCapacityAdapter.ResetForTest();
                PatchRegistry reg = new PatchRegistry(capHarmony);
                List<string> infos = new List<string>();
                List<string> warns = new List<string>();
                CombatStateHookCapacityAdapter.TryInstall(
                    reg,
                    null,
                    delegate(string s) { infos.Add(s); },
                    delegate(string s) { warns.Add(s); }
                );

                CombatHookCapacityStats st = CombatStateHookCapacityAdapter.GetStatsSnapshot();
                Assert(st.Installed && st.TranspilerApplyCount == 1 && warns.Count == 0 && infos.Count == 1,
                    "G3 installs cleanly via real 0Harmony (status=" + st.StatusTag + ", apply=" + st.TranspilerApplyCount + ")");

                // Verify all 5 getters remain completely free of active Harmony patches
                Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(csPlayersGetter) &&
                       !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(typeof(CombatState).GetProperty("Creatures").GetGetMethod(true)) &&
                       !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(typeof(CombatState).GetProperty("PlayerCreatures").GetGetMethod(true)) &&
                       !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(alliesGetter) &&
                       !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(enemiesGetter),
                    "Players/PlayerCreatures/Creatures/Allies/Enemies getters remain free of active patches");

                // Compare AFTER outputs & ordering + external Postfix output item-for-item
                List<AbstractModel> afterEmpty = CollectListeners(emptyState);
                List<AbstractModel> afterSolo = CollectListeners(soloState);
                List<AbstractModel> afterMulti = CollectListeners(multiState);
                List<AbstractModel> afterEdge = CollectListeners(edgeState);

                AssertSequenceReferenceEqual(baseEmpty, afterEmpty, "G3 Empty parity");
                AssertSequenceReferenceEqual(baseSolo, afterSolo, "G3 Solo+Growth(>50)+Summon parity");
                AssertSequenceReferenceEqual(baseMulti, afterMulti, "G3 Multiplayer(active/inactive/summon) parity");
                AssertSequenceReferenceEqual(baseEdge, afterEdge, "G3 Duplicate+EnemySidePlayer parity");
                Assert(afterSolo.Contains(soloSummon.Monster) && afterSolo.Contains(soloEnemy.Monster) &&
                       afterSolo.Contains(extraModel), "Contains and external Postfix item preserved");

                if (ListenerSnapshotPool.Enabled) {
                    int oldHits = ListenerSnapshotPool.Hits;
                    var interleaved = new List<AbstractModel>();
                    using (var paused = soloState.IterateHookListeners().GetEnumerator()) {
                        Assert(paused.MoveNext(), "Outer snapshot is live");
                        interleaved.Add(paused.Current);
                        AssertSequenceReferenceEqual(baseMulti, CollectListeners(multiState), "Nested snapshot independent");
                        using (var abandoned = edgeState.IterateHookListeners().GetEnumerator()) {
                            Assert(abandoned.MoveNext(), "Partial enumeration");
                        }
                        AssertSequenceReferenceEqual(baseEdge, CollectListeners(edgeState), "Abandoned iterator isolated");
                        while (paused.MoveNext()) interleaved.Add(paused.Current);
                    }
                    AssertSequenceReferenceEqual(baseSolo, interleaved, "Suspended snapshot remains valid across nested iterations");
                    Assert(ListenerSnapshotPool.Hits > oldHits, "Full enumerations recycle their listener snapshot");
                    var unsafeCode = new List<CodeInstruction>(realIns);
                    unsafeCode.Add(new CodeInstruction(OpCodes.Nop));
                    Assert(!ListenerSnapshotPool.TryApply(unsafeCode, moveNext, rewritten),
                        "Changed iterator lifetime cannot borrow pooled snapshots");
                    List<AbstractModel> checkedOut = ListenerSnapshotPool.Rent(1);
                    var foreignList = new List<AbstractModel> { extraModel };
                    var foreign = foreignList.GetEnumerator();
                    Assert(ListenerSnapshotPool.Advance(ref foreign) && !ListenerSnapshotPool.Advance(ref foreign) &&
                        foreignList.Count == 1 && object.ReferenceEquals(foreignList[0], extraModel),
                        "Never clear a caller-owned list");
                    var large = ListenerSnapshotPool.Rent(1);
                    large.Capacity = 800;
                    var oversized = large.GetEnumerator();
                    Assert(!ListenerSnapshotPool.Advance(ref oversized) &&
                        !object.ReferenceEquals(ListenerSnapshotPool.Rent(1), large), "Discard oversized buffers");
                    checkedOut.Add(extraModel);
                    var exhausted = checkedOut.GetEnumerator();
                    Assert(ListenerSnapshotPool.Advance(ref exhausted) && !ListenerSnapshotPool.Advance(ref exhausted) &&
                        checkedOut.Count == 0 && object.ReferenceEquals(ListenerSnapshotPool.Rent(1), checkedOut),
                        "Return only an exhausted, owned snapshot and release its model references");
                    Console.WriteLine("[INFO] ListenerSnapshotPool interleaved, abandoned and external ownership checks passed.");
                }

                // Measure AFTER allocations on same 200 iterations of multiState.IterateHookListeners()
                for (int i = 0; i < 10; i++) {
                    foreach (AbstractModel m in multiState.IterateHookListeners()) { }
                }
                long afterAlloc0 = GC.GetAllocatedBytesForCurrentThread();
                int afterCountSum = 0;
                for (int i = 0; i < 200; i++) {
                    foreach (AbstractModel m in multiState.IterateHookListeners()) { afterCountSum++; }
                }
                long afterAllocBytes = GC.GetAllocatedBytesForCurrentThread() - afterAlloc0;

                Assert(afterCountSum == beforeCountSum, "Exact yielded count matches across 200 iterations");
                Assert(afterAllocBytes < beforeAllocBytes,
                    "G3 reduces per-call managed allocations (before=" + beforeAllocBytes + "B, after=" + afterAllocBytes + "B)");
                ForeignListenerPool.Check(moveNext, soloState, multiState, baseSolo, baseMulti);
            } finally {
                _g3PostfixAppended = null;
                extHarmony.UnpatchAll("Sts2PerfCompatFix.VerifyLogic.G3.ExtPostfix");
                capHarmony.UnpatchAll("Sts2PerfCompatFix.VerifyLogic.G3");
                CombatStateHookCapacityAdapter.ResetForTest();
                CompatConfig.ApplyExternalValues("Restore", true, true, true, true, true, false, false, oldCapFlag, false, false, false, false, false, false);
                CompatConfig.ResetDefaults();
            }
        }

        private sealed class G4MockSink : ISpirePokerLogSink {
            private readonly System.Text.StringBuilder _buf = new System.Text.StringBuilder();
            private readonly List<string> _writeChunks = new List<string>();
            private readonly ManualResetEventSlim _firstWriteEntered;
            private readonly ManualResetEventSlim _allowProceed;
            private readonly int _throwOnWriteCallNumber;
            private int _writeCalls;
            public int FlushCalls;
            public int DisposedCount;
            public bool DisposeOrderValid = true;

            public G4MockSink(
                ManualResetEventSlim firstWriteEntered,
                ManualResetEventSlim allowProceed,
                int throwOnWriteCallNumber
            ) {
                _firstWriteEntered = firstWriteEntered;
                _allowProceed = allowProceed;
                _throwOnWriteCallNumber = throwOnWriteCallNumber;
            }

            public string CapturedText {
                get { lock (_buf) { return _buf.ToString(); } }
            }

            public List<string> CapturedChunks {
                get { lock (_buf) { return new List<string>(_writeChunks); } }
            }

            public void WriteRaw(string text) {
                if (DisposedCount > 0) DisposeOrderValid = false;
                int n = Interlocked.Increment(ref _writeCalls);
                if (n == 1 && _firstWriteEntered != null) {
                    _firstWriteEntered.Set();
                }
                if (_allowProceed != null) {
                    _allowProceed.Wait(5000);
                }
                if (_throwOnWriteCallNumber > 0 && n == _throwOnWriteCallNumber) {
                    throw new IOException("injected mock disk failure #" + n);
                }
                lock (_buf) {
                    _writeChunks.Add(text);
                    _buf.Append(text);
                }
            }

            public void Flush() {
                if (DisposedCount > 0) DisposeOrderValid = false;
                FlushCalls++;
            }

            public void Dispose() {
                Interlocked.Increment(ref DisposedCount);
            }
        }

        private sealed class G4MockFs : ISpirePokerLogFs {
            public readonly Func<string, ISpirePokerLogSink> OpenFunc;
            public int EnsureDirCount;
            public string LastRotatedSrc;
            public string LastRotatedDst;
            public long FakeLength = -1L;

            public G4MockFs(Func<string, ISpirePokerLogSink> openFunc) {
                OpenFunc = openFunc;
            }

            public void EnsureDirectory(string dirPath) { EnsureDirCount++; }
            public long TryGetFileLength(string filePath) { return FakeLength; }
            public void TryRotateMoveOverwrite(string srcPath, string dstPath) {
                LastRotatedSrc = srcPath;
                LastRotatedDst = dstPath;
            }
            public ISpirePokerLogSink OpenAppendUtf8NoBom(string filePath) {
                return OpenFunc(filePath);
            }
        }

        private sealed class G4FaultInjectedRealFs : ISpirePokerLogFs {
            private readonly int _failOnWriteCall;
            private G4WrappedRealSink _lastSink;

            public G4FaultInjectedRealFs(int failOnWriteCall) {
                _failOnWriteCall = failOnWriteCall;
            }

            public bool IsLastSinkDisposed {
                get { return _lastSink != null && _lastSink.Disposed; }
            }

            public void EnsureDirectory(string dirPath) { Directory.CreateDirectory(dirPath); }
            public long TryGetFileLength(string filePath) { return DefaultSpirePokerLogFs.Instance.TryGetFileLength(filePath); }
            public void TryRotateMoveOverwrite(string srcPath, string dstPath) { DefaultSpirePokerLogFs.Instance.TryRotateMoveOverwrite(srcPath, dstPath); }
            public ISpirePokerLogSink OpenAppendUtf8NoBom(string filePath) {
                _lastSink = new G4WrappedRealSink(new DefaultSpirePokerLogSink(filePath), _failOnWriteCall);
                return _lastSink;
            }

            private sealed class G4WrappedRealSink : ISpirePokerLogSink {
                private readonly ISpirePokerLogSink _inner;
                private readonly int _failOnWriteCall;
                private int _writes;
                public volatile bool Disposed;

                public G4WrappedRealSink(ISpirePokerLogSink inner, int failOnWriteCall) {
                    _inner = inner;
                    _failOnWriteCall = failOnWriteCall;
                }

                public void WriteRaw(string text) {
                    int n = Interlocked.Increment(ref _writes);
                    if (_failOnWriteCall > 0 && n >= _failOnWriteCall) {
                        throw new IOException("simulated fault on write #" + n);
                    }
                    _inner.WriteRaw(text);
                }

                public void Flush() { _inner.Flush(); }
                public void Dispose() {
                    try { _inner.Dispose(); } finally { Disposed = true; }
                }
            }
        }

        private static void TestG4SpirePokerAsyncLog() {
            string tmpDir = Path.Combine(Path.GetTempPath(), "sts2_g4_test_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try {
                // 1. Format, UTF-8 without BOM, '\n' newline, exact caller enqueue-time HH:mm:ss timestamp
                string logPath1 = Path.Combine(tmpDir, "SpirePoker.log");
                DateTime fakeNow = new DateTime(2026, 11, 17, 10, 0, 1);
                ManualResetEventSlim allowProceed1 = new ManualResetEventSlim(false);
                ManualResetEventSlim firstEntered1 = new ManualResetEventSlim(false);
                G4MockSink mockSink1 = new G4MockSink(firstEntered1, allowProceed1, 0);
                G4MockFs mockFs1 = new G4MockFs(delegate(string p) { return mockSink1; });

                SpirePokerBoundedAsyncWriter w1 = new SpirePokerBoundedAsyncWriter(
                    logPath1,
                    SpirePokerBoundedAsyncWriter.VanillaRotateBytes,
                    64 * 1024,
                    256,
                    4096,
                    16,
                    16 * 1024,
                    15,
                    mockFs1,
                    delegate { return fakeNow; },
                    null,
                    null,
                    null
                );
                // First line triggers worker open/write and blocks on allowProceed1; advance fakeNow BEFORE flush completes
                Assert(w1.Submit("line-1") == AsyncLogSubmitResult.Enqueued, "Enqueue line-1");
                Assert(firstEntered1.Wait(2000), "Worker entered sink");
                fakeNow = new DateTime(2026, 11, 17, 10, 5, 30);
                Assert(w1.Submit("line-2") == AsyncLogSubmitResult.Enqueued, "Enqueue line-2 while batch delayed");
                Assert(w1.Submit(null) == AsyncLogSubmitResult.Enqueued, "Null line handled identically to vanilla interpolation");
                fakeNow = new DateTime(2026, 11, 17, 10, 9, 59); // Clock jumps again before flush!
                allowProceed1.Set();
                w1.Shutdown(2000);
                Assert(mockSink1.CapturedText == "10:00:01 line-1\n10:05:30 line-2\n10:05:30 \n",
                    "Enqueue timestamps, exact order, and '\\n' endings preserved (actual=" + mockSink1.CapturedText.Replace("\n", "\\n") + ")");

                // 2. Real disk file: UTF-8 without BOM + first-time rotation > threshold to .1 (never rotates twice mid-session)
                Assert(SpirePokerBoundedAsyncWriter.VanillaRotateBytes == 8388608L, "Vanilla rotate constant matches 8388608");
                string logPath2 = Path.Combine(tmpDir, "SpirePoker-client42.log");
                string rotPath2 = logPath2 + ".1";
                File.WriteAllText(logPath2, new string('X', 200), new System.Text.UTF8Encoding(false));
                File.WriteAllText(rotPath2, "stale-backup", new System.Text.UTF8Encoding(false));
                bool extRotatedFlag = false;
                SpirePokerBoundedAsyncWriter w2 = new SpirePokerBoundedAsyncWriter(
                    logPath2,
                    100L, // low threshold for test verification of >rotateBytes & single-rotation rule
                    64 * 1024,
                    256,
                    4096,
                    8,
                    16 * 1024,
                    15,
                    DefaultSpirePokerLogFs.Instance,
                    delegate { return new DateTime(2026, 11, 17, 11, 22, 33); },
                    delegate { return extRotatedFlag; },
                    delegate(bool b) { extRotatedFlag = b; },
                    null
                );
                Assert(w2.Submit("after-rotate-1") == AsyncLogSubmitResult.Enqueued, "Submit after-rotate-1");
                Assert(w2.Submit(new string('Y', 180)) == AsyncLogSubmitResult.Enqueued, "Submit exceeding rotate threshold again mid-session");
                Assert(w2.Submit("still-same-file") == AsyncLogSubmitResult.Enqueued, "Submit after second threshold pass");
                w2.Shutdown(2000);

                SpirePokerAsyncLogStats st2 = new SpirePokerAsyncLogStats();
                w2.FillStats(ref st2);
                Assert(st2.RotationsPerformed == 1 && extRotatedFlag, "Single startup rotation only and synced vanilla rotated flag");
                Assert(File.Exists(rotPath2) && File.ReadAllText(rotPath2).Length == 200, "Stale .1 overwritten with old >threshold log");
                byte[] diskBytes = File.ReadAllBytes(logPath2);
                Assert(!(diskBytes.Length >= 3 && diskBytes[0] == 0xEF && diskBytes[1] == 0xBB && diskBytes[2] == 0xBF),
                    "Output file must be UTF-8 without BOM");
                string diskText = System.Text.Encoding.UTF8.GetString(diskBytes);
                Assert(diskText.IndexOf("\r\n", StringComparison.Ordinal) < 0, "Exact '\\n' endings (no CRLF injected)");
                Assert(diskText.StartsWith("11:22:33 after-rotate-1\n", StringComparison.Ordinal) &&
                       diskText.EndsWith("11:22:33 still-same-file\n", StringComparison.Ordinal),
                    "All writes remained in primary file after first-time rotation");

                // When vanilla _rotated is already true, worker must NOT rotate even if file > rotateBytes
                bool alreadyRotated = true;
                SpirePokerBoundedAsyncWriter w2SkipRot = new SpirePokerBoundedAsyncWriter(
                    logPath2,
                    10L,
                    64 * 1024,
                    256,
                    4096,
                    8,
                    16 * 1024,
                    15,
                    DefaultSpirePokerLogFs.Instance,
                    delegate { return new DateTime(2026, 11, 17, 11, 22, 34); },
                    delegate { return alreadyRotated; },
                    delegate(bool b) { alreadyRotated = b; },
                    null
                );
                w2SkipRot.Submit("no-second-rot");
                w2SkipRot.Shutdown(2000);
                SpirePokerAsyncLogStats st2b = new SpirePokerAsyncLogStats();
                w2SkipRot.FillStats(ref st2b);
                Assert(st2b.RotationsPerformed == 0, "Existing vanilla rotated state skips rotation");

                // 3. Single-entry cap, batch cap, and bounded byte queue overflow drop policy
                ManualResetEventSlim firstEntered3 = new ManualResetEventSlim(false);
                ManualResetEventSlim allowProceed3 = new ManualResetEventSlim(false);
                G4MockSink mockSink3 = new G4MockSink(firstEntered3, allowProceed3, 0);
                SpirePokerBoundedAsyncWriter w3 = new SpirePokerBoundedAsyncWriter(
                    Path.Combine(tmpDir, "bounds.log"),
                    8388608L,
                    300,  // tight 300B queue cap
                    100,
                    90,   // tight 90B single-entry cap
                    2,    // max 2 entries per batch
                    120,  // max 120B per batch
                    15,
                    new G4MockFs(delegate { return mockSink3; }),
                    delegate { return new DateTime(2026, 11, 17, 12, 0, 0); },
                    null,
                    null,
                    null
                );
                // Oversized single entry clamped cleanly to <= 90B UTF-8
                Assert(w3.Submit(new string('\u6D4B', 40)) == AsyncLogSubmitResult.Enqueued, "Oversized UTF-8 entry clamped cleanly");
                Assert(firstEntered3.Wait(2000), "Worker blocked on first write");
                int acceptedInBurst = 0;
                int droppedInBurst = 0;
                for (int i = 0; i < 20; i++) {
                    AsyncLogSubmitResult r = w3.Submit("msg-" + i.ToString("D2") + "-payload-1234567890");
                    if (r == AsyncLogSubmitResult.Enqueued) acceptedInBurst++;
                    else if (r == AsyncLogSubmitResult.DroppedQueueFull) droppedInBurst++;
                }
                Assert(acceptedInBurst > 0 && droppedInBurst > 0,
                    "Queue byte bound drops newest without blocking (acc=" + acceptedInBurst + ", drop=" + droppedInBurst + ")");
                allowProceed3.Set();
                w3.Shutdown(2000);
                SpirePokerAsyncLogStats st3 = new SpirePokerAsyncLogStats();
                w3.FillStats(ref st3);
                Assert(st3.TruncatedCount == 1 && st3.DroppedQueueFullCount == droppedInBurst && st3.BatchesFlushed >= 2,
                    "Single-entry truncation, drop count, and batch bounds verified");
                Assert(mockSink3.CapturedChunks[0].IndexOf("...[truncated]\n", StringComparison.Ordinal) >= 0 &&
                       System.Text.Encoding.UTF8.GetByteCount(mockSink3.CapturedChunks[0]) <= 90,
                    "Truncated UTF-8 entry strictly within single-entry byte cap");

                // 4. Fault fallback & timeout shutdown (no concurrent file handle, no double write, bounded wait)
                ManualResetEventSlim hungEntered = new ManualResetEventSlim(false);
                ManualResetEventSlim releaseHung = new ManualResetEventSlim(false);
                G4MockSink hungSink = new G4MockSink(hungEntered, releaseHung, 0);
                SpirePokerBoundedAsyncWriter wHung = new SpirePokerBoundedAsyncWriter(
                    Path.Combine(tmpDir, "hung.log"),
                    8388608L,
                    16 * 1024,
                    64,
                    4096,
                    8,
                    8192,
                    5,
                    new G4MockFs(delegate { return hungSink; }),
                    delegate { return new DateTime(2026, 11, 17, 13, 0, 0); },
                    null,
                    null,
                    null
                );
                wHung.Submit("hang-1");
                Assert(hungEntered.Wait(2000), "Hung worker entered write");
                wHung.Submit("hang-tail-2");
                wHung.Shutdown(25);
                SpirePokerAsyncLogStats stHung = new SpirePokerAsyncLogStats();
                wHung.FillStats(ref stHung);
                Assert(stHung.FlushTimedOut && stHung.UnflushedOnShutdownCount >= 1,
                    "Bounded shutdown timeout reported accurately without hanging caller");
                // Submitting while worker is still blocked must NOT fall back to concurrent direct write
                Assert(wHung.Submit("during-hung-shutdown") == AsyncLogSubmitResult.DroppedShutdownOrTimeout,
                    "Timed-out worker prevents concurrent direct fallback write");
                releaseHung.Set();
                Assert(wHung.WaitForWorkerExitBounded(2000), "Hung worker exits once released");

                // 4b. Single in-flight item with empty queue (queue empty while worker blocked inside WriteRaw/Flush)
                ManualResetEventSlim singleHungEntered = new ManualResetEventSlim(false);
                ManualResetEventSlim releaseSingleHung = new ManualResetEventSlim(false);
                G4MockSink singleHungSink = new G4MockSink(singleHungEntered, releaseSingleHung, 0);
                SpirePokerBoundedAsyncWriter wSingleHung = new SpirePokerBoundedAsyncWriter(
                    Path.Combine(tmpDir, "hung_single.log"),
                    8388608L,
                    16 * 1024,
                    64,
                    4096,
                    8,
                    8192,
                    5,
                    new G4MockFs(delegate { return singleHungSink; }),
                    delegate { return new DateTime(2026, 11, 17, 13, 1, 0); },
                    null,
                    null,
                    null
                );
                wSingleHung.Submit("hang-only-in-flight");
                Assert(singleHungEntered.Wait(2000), "Single hung worker entered sink");
                wSingleHung.Shutdown(25);
                SpirePokerAsyncLogStats stSingleHung = new SpirePokerAsyncLogStats();
                wSingleHung.FillStats(ref stSingleHung);
                Assert(stSingleHung.FlushTimedOut && stSingleHung.EnqueuedCount == 1L &&
                       stSingleHung.WrittenCount == 0L && stSingleHung.UnflushedOnShutdownCount == 1L,
                    "Timeout shutdown includes in-flight uncommitted batch item when queue is empty (unflush=" + stSingleHung.UnflushedOnShutdownCount + ")");
                releaseSingleHung.Set();
                Assert(wSingleHung.WaitForWorkerExitBounded(2000), "Single hung worker exits once released");

                // 4c. Metadata binding strictly rejects missing/invalid Dir, FileName, RotateBytes, or _rotated
                string mPath;
                long mRot;
                Func<bool> mGet;
                Action<bool> mSet;
                Assert(!SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(typeof(G4MetaMissingRotated), out mPath, out mRot, out mGet, out mSet),
                    "Metadata binding rejects missing _rotated");
                Assert(!SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(typeof(G4MetaReadonlyRotated), out mPath, out mRot, out mGet, out mSet),
                    "Metadata binding rejects readonly _rotated");
                Assert(!SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(typeof(G4MetaMissingRotateBytes), out mPath, out mRot, out mGet, out mSet),
                    "Metadata binding rejects missing RotateBytes");
                Assert(!SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(typeof(G4MetaWrongTypeRotateBytes), out mPath, out mRot, out mGet, out mSet),
                    "Metadata binding rejects non-long RotateBytes");
                Assert(!SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(typeof(G4MetaZeroRotateBytes), out mPath, out mRot, out mGet, out mSet),
                    "Metadata binding rejects non-positive RotateBytes");
                Assert(!SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(typeof(G4MetaMissingDir), out mPath, out mRot, out mGet, out mSet),
                    "Metadata binding rejects missing/empty Dir");

                // 5. Real SpirePoker.dll metadata check (when Workshop assembly exists locally) + Real 0Harmony Prefix & Fault Fallback
                string realSpirePokerDll = ResolveWorkshopModDll("G4.SpirePoker", @"3820170031\SpirePoker.dll");
                if (!string.IsNullOrEmpty(realSpirePokerDll)) {
                    TestLoadContext spAlc = new TestLoadContext("VerifyG4RealSpirePoker");
                    try {
                        Assembly spAsm = spAlc.LoadFromAssemblyPath(realSpirePokerDll);
                        Type realLogType = spAsm.GetType("SpirePoker.Game.Log", false);
                        Assert(realLogType != null, "Real SpirePoker.Game.Log found in Workshop DLL");
                        string rp;
                        long rr;
                        Func<bool> rg;
                        Action<bool> rs;
                        Assert(SpirePokerAsyncLogAdapter.TryBindVanillaTargetMetadata(realLogType, out rp, out rr, out rg, out rs),
                            "Metadata binding succeeds against real SpirePoker.Game.Log");
                        Assert(rr == 8388608L && rp.IndexOf("SpirePoker", StringComparison.OrdinalIgnoreCase) >= 0 && rg != null && rs != null,
                            "Real SpirePoker.Game.Log path/RotateBytes/_rotated bound cleanly");
                        MethodInfo realWrite = realLogType.GetMethod("Write", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(string) }, null);
                        string morphReason = null;
                        Assert(realWrite != null && SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(realWrite, realLogType, null, out morphReason),
                            "Real SpirePoker.Game.Log.Write(string) IL morphology guard passes: " + (morphReason ?? "ok"));

                        List<CodeInstruction> realInsns = PatchProcessor.GetOriginalInstructions(realWrite);
                        List<CodeInstruction> mutated = new List<CodeInstruction>(realInsns.Count);
                        for (int i = 0; i < realInsns.Count; i++) {
                            CodeInstruction c = realInsns[i].Clone();
                            c.labels = new List<Label>(realInsns[i].labels);
                            c.blocks = new List<ExceptionBlock>(realInsns[i].blocks);
                            mutated.Add(c);
                        }
                        int flippedOverwrite = 0;
                        for (int i = 1; i < mutated.Count; i++) {
                            MethodBase mb = mutated[i].operand as MethodBase;
                            if (mb != null && mb.DeclaringType == typeof(File) && mb.Name == "Move" && mutated[i - 1].opcode == OpCodes.Ldc_I4_1) {
                                mutated[i - 1].opcode = OpCodes.Ldc_I4_0;
                                flippedOverwrite++;
                            }
                        }
                        string mutReason = null;
                        Assert(flippedOverwrite == 1 &&
                               !SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(
                                   realWrite,
                                   realLogType,
                                   delegate { return mutated; },
                                   out mutReason) &&
                               mutReason != null && mutReason.StartsWith("IlFingerprintMismatch:", StringComparison.Ordinal),
                            "Real SpirePoker.Game.Log.Write(string) rejects in-memory File.Move overwrite=false mutation: " + (mutReason ?? "none"));
                    } finally {
                        try { spAlc.Unload(); } catch {}
                    }
                }

                // Real 0Harmony Prefix + fault-fallback end-to-end against SpirePoker.Game.Log mirror class
                string realHarmonyPath = Path.Combine(tmpDir, "SpirePoker-client7.log");
                global::SpirePoker.Game.Log.ResetForTest(tmpDir, "SpirePoker-client7.log");
                Harmony g4Harmony = new Harmony("Sts2PerfCompatFix.VerifyLogic.G4");
                bool oldSpLogFlag = CompatConfig.EnableSpirePokerAsyncLog;
                try {
                    CompatConfig.ApplyExternalValues("G4Test", true, true, true, true, true, false, false, false, true, false, false, false, false, false, false);
                    SpirePokerAsyncLogAdapter.ResetForTest();
                    PatchRegistry g4Reg = new PatchRegistry(g4Harmony);
                    G4FaultInjectedRealFs faultFs = new G4FaultInjectedRealFs(3); // 1st & 2nd WriteRaw succeed, 3rd throws IOException
                    List<string> infos = new List<string>();
                    List<string> warns = new List<string>();
                    SpirePokerAsyncLogAdapter.TryInstall(
                        typeof(global::SpirePoker.Game.Log).Assembly,
                        g4Reg,
                        faultFs,
                        delegate(string s) { infos.Add(s); },
                        delegate(string s) { warns.Add(s); },
                        null,
                        null,
                        true
                    );
                    Assert(SpirePokerAsyncLogAdapter.GetStatsSnapshot().Installed && infos.Count == 1,
                        "G4 Harmony Prefix installed cleanly on Log.Write(string)");

                    global::SpirePoker.Game.Log.Write("async-ok-1");
                    // Wait until batch 1 flushes cleanly
                    long waitDeadline = Environment.TickCount64 + 2000L;
                    while (Environment.TickCount64 < waitDeadline && SpirePokerAsyncLogAdapter.GetStatsSnapshot().WrittenCount < 1L) {
                        Thread.Sleep(10);
                    }
                    global::SpirePoker.Game.Log.Write("async-ok-2");
                    waitDeadline = Environment.TickCount64 + 2000L;
                    while (Environment.TickCount64 < waitDeadline && SpirePokerAsyncLogAdapter.GetStatsSnapshot().WrittenCount < 2L) {
                        Thread.Sleep(10);
                    }

                    // 3rd WriteRaw throws IOException -> worker closes handle & marks Faulted
                    global::SpirePoker.Game.Log.Write("triggers-fault-3");
                    waitDeadline = Environment.TickCount64 + 2000L;
                    while (Environment.TickCount64 < waitDeadline && !faultFs.IsLastSinkDisposed) {
                        Thread.Sleep(10);
                    }
                    Assert(faultFs.IsLastSinkDisposed, "Worker closed sink before handoff on write fault");

                    // Next write triggers fallback AFTER worker exited cleanly: no double write, goes to vanilla sync Write!
                    global::SpirePoker.Game.Log.Write("sync-fallback-4");
                    SpirePokerAsyncLogStats g4St = SpirePokerAsyncLogAdapter.GetStatsSnapshot();
                    Assert(g4St.FallbackCalls == 1 && global::SpirePoker.Game.Log.VanillaWriteCalls == 1 && warns.Count == 1,
                        "Fault hands back once cleanly to vanilla Log.Write without double-write (fb=" + g4St.FallbackCalls + ", vanilla=" + global::SpirePoker.Game.Log.VanillaWriteCalls + ")");

                    string finalLogText = File.ReadAllText(realHarmonyPath, System.Text.Encoding.UTF8);
                    Assert(finalLogText.IndexOf("async-ok-1\n", StringComparison.Ordinal) >= 0 &&
                           finalLogText.IndexOf("async-ok-2\n", StringComparison.Ordinal) >= 0 &&
                           finalLogText.IndexOf("sync-fallback-4\n", StringComparison.Ordinal) > finalLogText.IndexOf("async-ok-2\n", StringComparison.Ordinal),
                        "File preserves ordered async writes followed cleanly by vanilla fallback write");

                    // 6. Mid-run toggling EnableSpirePokerAsyncLog OFF keeps session ownership with active writer
                    //    (RestartRequired semantics -> no FileShare conflict / no silent loss with vanilla Log.Write).
                    g4Harmony.UnpatchAll("Sts2PerfCompatFix.VerifyLogic.G4");
                    SpirePokerAsyncLogAdapter.ResetForTest();
                    string toggleLogPath = Path.Combine(tmpDir, "SpirePoker-toggle.log");
                    global::SpirePoker.Game.Log.ResetForTest(tmpDir, "SpirePoker-toggle.log");
                    CompatConfig.ApplyExternalValues("G4ToggleTest", true, true, true, true, true, false, false, false, true, false, false, false, false, false, false);
                    PatchRegistry g4ToggleReg = new PatchRegistry(g4Harmony);
                    SpirePokerAsyncLogAdapter.TryInstall(typeof(global::SpirePoker.Game.Log).Assembly, g4ToggleReg, null, delegate { }, delegate { }, null, null, true);
                    Assert(SpirePokerAsyncLogAdapter.GetStatsSnapshot().Installed, "G4 toggle test installed");

                    global::SpirePoker.Game.Log.Write("before-toggle-off");
                    // Simulate live BaseLib config UI toggle OFF mid-session
                    CompatConfig.ApplyExternalValues("G4ToggleOffLive", true, true, true, true, true, false, false, false, false, false, false, false, false, false, false);
                    Assert(!CompatConfig.EnableSpirePokerAsyncLog && SpirePokerAsyncLogAdapter.HasActiveSessionWriter,
                        "Live toggle turns config OFF while active session writer retains ownership");
                    SpirePokerAsyncLogStats midToggleSt = SpirePokerAsyncLogAdapter.GetStatsSnapshot();
                    Assert(midToggleSt.StatusTag.IndexOf("OffPendingRestart", StringComparison.Ordinal) >= 0,
                        "Stats tag reports active writer with OffPendingRestart: " + midToggleSt.StatusTag);

                    global::SpirePoker.Game.Log.Write("after-toggle-off");
                    SpirePokerAsyncLogAdapter.Shutdown("TestToggle");
                    SpirePokerAsyncLogStats endToggleSt = SpirePokerAsyncLogAdapter.GetStatsSnapshot();
                    Assert(global::SpirePoker.Game.Log.VanillaWriteCalls == 0 &&
                           endToggleSt.EnqueuedCount == 2L &&
                           endToggleSt.WrittenCount == 2L &&
                           endToggleSt.UnflushedOnShutdownCount == 0L,
                        "Active writer retains sole ownership until shutdown without file-sharing errors or drops");
                    string toggleText = File.ReadAllText(toggleLogPath, System.Text.Encoding.UTF8);
                    int idx1 = toggleText.IndexOf("before-toggle-off\n", StringComparison.Ordinal);
                    int idx2 = toggleText.IndexOf("after-toggle-off\n", StringComparison.Ordinal);
                    Assert(idx1 >= 0 && idx2 > idx1, "Mid-run toggle OFF preserves exact ordered writes cleanly");
                } finally {
                    g4Harmony.UnpatchAll("Sts2PerfCompatFix.VerifyLogic.G4");
                    SpirePokerAsyncLogAdapter.ResetForTest();
                    CompatConfig.ApplyExternalValues("RestoreG4", true, true, true, true, true, false, false, false, oldSpLogFlag, false, false, false, false, false, false);
                    CompatConfig.ResetDefaults();
                }
            } finally {
                try { Directory.Delete(tmpDir, true); } catch {}
            }
        }

        private static class G4MetaMissingRotated {
            public const long RotateBytes = 8388608L;
            public static string Dir { get { return "x"; } }
            public static string FileName { get { return "a.log"; } }
        }

        private static class G4MetaReadonlyRotated {
            public const long RotateBytes = 8388608L;
            public static readonly bool _rotated = false;
            public static string Dir { get { return "x"; } }
            public static string FileName { get { return "a.log"; } }
        }

        private static class G4MetaMissingRotateBytes {
            public static bool _rotated = false;
            public static string Dir { get { return "x"; } }
            public static string FileName { get { return "a.log"; } }
        }

        private static class G4MetaWrongTypeRotateBytes {
            public const int RotateBytes = 8388608;
            public static bool _rotated = false;
            public static string Dir { get { return "x"; } }
            public static string FileName { get { return "a.log"; } }
        }

        private static class G4MetaZeroRotateBytes {
            public const long RotateBytes = 0L;
            public static bool _rotated = false;
            public static string Dir { get { return "x"; } }
            public static string FileName { get { return "a.log"; } }
        }

        private static class G4MetaMissingDir {
            public const long RotateBytes = 8388608L;
            public static bool _rotated = false;
            public static string Dir { get { return ""; } }
            public static string FileName { get { return "a.log"; } }
        }

        private static CombatState CreateEmptyG5CombatState() {
            return new CombatState();
        }

        private static CombatState BuildComplexG5CombatState(
            out Player p1,
            out Player p2Inactive,
            out Player p3EnemySide,
            out Creature p1DupCreature
        ) {
            CombatState state = CreateEmptyG5CombatState();
            p1 = CreateTestPlayer(11UL, true);
            p2Inactive = CreateTestPlayer(22UL, false);
            p3EnemySide = CreateTestPlayer(33UL, true);

            Creature c1 = AttachPlayerCreature(state, p1, CombatSide.Player);
            Creature c2 = AttachPlayerCreature(state, p2Inactive, CombatSide.Player);
            Creature mAlly = CreateTestMonsterCreature(state, CombatSide.Player);
            p1DupCreature = AttachPlayerCreature(state, p1, CombatSide.Player);
            Creature c3 = AttachPlayerCreature(state, p3EnemySide, CombatSide.Enemy);
            Creature mEnemy = CreateTestMonsterCreature(state, CombatSide.Enemy);

            AddTestPower(c1);
            AddTestPower(c2);
            AddTestPower(mAlly);
            AddTestPower(c3);
            AddTestPower(mEnemy);
            AddTestRelic(p1);
            AddTestRelic(p2Inactive);
            AddTestRelic(p3EnemySide);
            return state;
        }

        private static void AssertPlayerListEqual(IReadOnlyList<Player> expected, IReadOnlyList<Player> actual, string msg) {
            Assert(expected.Count == actual.Count, msg + " (count " + expected.Count + " vs " + actual.Count + ")");
            for (int i = 0; i < expected.Count; i++) {
                Assert(object.ReferenceEquals(expected[i], actual[i]), msg + " (mismatch at " + i + ")");
            }
        }

        private static void AssertModelTypeSequenceEqual(IList<AbstractModel> expected, IList<AbstractModel> actual, string msg) {
            Assert(expected.Count == actual.Count, msg + " (count " + expected.Count + " vs " + actual.Count + ")");
            for (int i = 0; i < expected.Count; i++) {
                Type et = expected[i] != null ? expected[i].GetType() : null;
                Type at = actual[i] != null ? actual[i].GetType() : null;
                Assert(et == at, msg + " (type mismatch at " + i + ": " + et + " vs " + at + ")");
            }
        }

        private static int RunDirectPlayersMidEnumerationMutation() {
            Player p1, p2, p3;
            Creature p1Dup;
            CombatState state = BuildComplexG5CombatState(out p1, out p2, out p3, out p1Dup);
            int seenCount = 0;
            foreach (Player p in state.Players) {
                seenCount++;
                if (seenCount == 1) {
                    Player p4 = CreateTestPlayer(55UL, true);
                    AttachPlayerCreature(state, p4, CombatSide.Player);
                }
            }
            Assert(seenCount == 4, "Snapshot enumerates initial 4 players safely even when Allies mutated mid-loop (seen=" + seenCount + ")");
            Assert(state.Players.Count == 5, "Subsequent CombatState.Players immediately sees newly added 5th player");
            return seenCount;
        }

        private static List<AbstractModel> RunMidEnumerationMutationScenario(bool addNewAllyPlayer, bool removeEnemyPlayer) {
            Player p1, p2, p3;
            Creature p1Dup;
            CombatState state = BuildComplexG5CombatState(out p1, out p2, out p3, out p1Dup);
            List<AbstractModel> seen = new List<AbstractModel>();
            int step = 0;
            foreach (AbstractModel m in state.IterateHookListeners()) {
                seen.Add(m);
                step++;
                if (step == 1) {
                    if (addNewAllyPlayer) {
                        Player p4 = CreateTestPlayer(44UL, true);
                        AddTestRelic(p4);
                        AttachPlayerCreature(state, p4, CombatSide.Player);
                    }
                    if (removeEnemyPlayer) {
                        List<Creature> enemiesList = new List<Creature>(state.Enemies);
                        for (int i = enemiesList.Count - 1; i >= 0; i--) {
                            if (enemiesList[i].IsPlayer && object.ReferenceEquals(enemiesList[i].Player, p3)) {
                                state.RemoveCreature(enemiesList[i], false);
                            }
                        }
                    }
                }
            }
            return seen;
        }

        private static long MeasurePlayersCallsBytes(CombatState state, int iterations) {
            // Warmup once
            for (int i = 0; i < 4; i++) {
                IReadOnlyList<Player> w = state.Players;
                if (w.Count < 0) throw new InvalidOperationException();
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            long sink = 0;
            for (int i = 0; i < iterations; i++) {
                IReadOnlyList<Player> list = state.Players;
                sink += list.Count;
            }
            long after = GC.GetAllocatedBytesForCurrentThread();
            if (sink < 0) throw new InvalidOperationException();
            return after - before;
        }

        private static long MeasureHookSubscribersCombinedBytes(CombatState state, int iterations) {
            // Warmup once
            for (int i = 0; i < 2; i++) {
                foreach (AbstractModel m in state.IterateHookListeners()) {
                    if (m != null && state.Players.Count < 0) throw new InvalidOperationException();
                }
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            long sink = 0;
            for (int i = 0; i < iterations; i++) {
                foreach (AbstractModel m in state.IterateHookListeners()) {
                    if (m != null) {
                        sink += state.Players.Count;
                    }
                }
            }
            long after = GC.GetAllocatedBytesForCurrentThread();
            if (sink < 0) throw new InvalidOperationException();
            return after - before;
        }

        private static List<string> _g5TraceEvents;
        private static int _g5ScenarioMode; // 0=trace-only, 1=gensokyo, 2=mutate-player-and-ally, 3=replace-enemy, 4=throw-on-second, 5=postfix-flip
        private static CombatState _g5TraceCombatState;
        private static Creature _g5FirstCreature;
        private static Player _g5OverridePlayer;
        private static Creature _g5ExtraEnemyCreature;
        private static Dictionary<Creature, string> _g5CreatureTags;
        private static int _g5IsPlayerCallCount;
        private static int _g5PlayerCallCount;

        private static string TagOf(Creature c) {
            if (c == null) return "null";
            string t;
            if (_g5CreatureTags != null && _g5CreatureTags.TryGetValue(c, out t)) return t;
            return "c";
        }

        private static bool G5TraceIsPlayerPrefix(Creature __instance, ref bool __result) {
            if (_g5TraceEvents == null) return true;
            _g5IsPlayerCallCount++;
            _g5TraceEvents.Add("IsPlayerEnter:" + TagOf(__instance));

            if (_g5ScenarioMode == 1) {
                if (__instance.Monster != null) {
                    _g5TraceEvents.Add("GensokyoMonsterFalse:" + TagOf(__instance));
                    __result = false;
                    return false;
                }
                return true;
            }
            if (_g5ScenarioMode == 2 && _g5IsPlayerCallCount == 2) {
                SetBackingField(_g5FirstCreature, "Player", _g5OverridePlayer);
                if (_g5ExtraEnemyCreature != null) {
                    _g5TraceCombatState.AddCreature(_g5ExtraEnemyCreature);
                }
                _g5TraceEvents.Add("MutatedFirstPlayerAndCombat");
            } else if (_g5ScenarioMode == 3 && _g5IsPlayerCallCount == 1) {
                List<Creature> enemies = (List<Creature>)_g5TraceCombatState.Enemies;
                if (enemies.Count > 0 && _g5ExtraEnemyCreature != null) {
                    enemies[0] = _g5ExtraEnemyCreature;
                    _g5TraceEvents.Add("ReplacedEnemy0");
                }
            } else if (_g5ScenarioMode == 4 && _g5IsPlayerCallCount == 2) {
                _g5TraceEvents.Add("ThrowOnIsPlayer2");
                throw new InvalidOperationException("SyntheticIsPlayerBoom");
            }
            return true;
        }

        private static void G5TraceIsPlayerPostfix(Creature __instance, ref bool __result) {
            if (_g5TraceEvents == null) return;
            if (_g5ScenarioMode == 5 && object.ReferenceEquals(__instance, _g5FirstCreature)) {
                __result = false;
                _g5TraceEvents.Add("IsPlayerPostfixForceFalse:" + TagOf(__instance));
                return;
            }
            _g5TraceEvents.Add("IsPlayerExit:" + TagOf(__instance) + "=" + __result);
        }

        private static bool G5TracePlayerPrefix(Creature __instance) {
            if (_g5TraceEvents == null) return true;
            _g5PlayerCallCount++;
            _g5TraceEvents.Add("PlayerGet:" + TagOf(__instance));
            return true;
        }

        private static void G5TracePlayerPostfix(Creature __instance, ref Player __result) {
            if (_g5TraceEvents == null) return;
            if (_g5ScenarioMode == 5 && __result != null && _g5OverridePlayer != null) {
                __result = _g5OverridePlayer;
                _g5TraceEvents.Add("PlayerPostfixSwapped:" + TagOf(__instance));
            }
        }

        private static void G5BypassedLambdaPrefix() { }

        private static void AssertStringSequenceEqual(IList<string> expected, IList<string> actual, string msg) {
            Assert(expected.Count == actual.Count, msg + " (trace count " + expected.Count + " vs " + actual.Count + ")");
            for (int i = 0; i < expected.Count; i++) {
                Assert(expected[i] == actual[i], msg + " (trace mismatch at " + i + ": " + expected[i] + " vs " + actual[i] + ")");
            }
        }

        private static List<string> RunG5SideEffectScenario(
            int mode,
            Player[] sharedPlayers,
            out IReadOnlyList<Player> playersOut,
            out Exception thrownOut,
            out int isPlayerCallsOut,
            out int playerCallsOut
        ) {
            _g5TraceEvents = new List<string>();
            _g5ScenarioMode = mode;
            _g5IsPlayerCallCount = 0;
            _g5PlayerCallCount = 0;
            _g5CreatureTags = new Dictionary<Creature, string>();
            playersOut = null;
            thrownOut = null;

            CombatState st = CreateEmptyG5CombatState();
            _g5TraceCombatState = st;

            Player p1 = sharedPlayers[0];
            Player p2 = sharedPlayers[1];
            Player p3 = sharedPlayers[2];
            Player pExtra = sharedPlayers[3];
            _g5OverridePlayer = p3;

            Creature cAlly1 = AttachPlayerCreature(st, p1, CombatSide.Player);
            _g5FirstCreature = cAlly1;
            _g5CreatureTags[cAlly1] = "Ally1";

            Creature cHybridMonsterPlayer = null;
            if (mode == 1) {
                MonsterModel monster = (MonsterModel)CreateUninitialized(typeof(MegaCrit.Sts2.Core.Models.Monsters.TestSubject));
                SetBackingField(monster, "IsMutable", true);
                cHybridMonsterPlayer = new Creature(monster, CombatSide.Player, null);
                SetBackingField(cHybridMonsterPlayer, "Player", p2);
                InvokeAttachCreature(st, cHybridMonsterPlayer);
                st.AddCreature(cHybridMonsterPlayer);
                _g5CreatureTags[cHybridMonsterPlayer] = "HybridMonsterPlayer";
            }

            Creature cEnemyPlayer = AttachPlayerCreature(st, p2, CombatSide.Enemy);
            _g5CreatureTags[cEnemyPlayer] = "EnemyPlayer";

            Creature cExtra = new Creature(pExtra, 40, 40);
            SetBackingField(cExtra, "Side", mode == 3 ? CombatSide.Enemy : CombatSide.Player);
            _g5ExtraEnemyCreature = cExtra;
            _g5CreatureTags[cExtra] = "ExtraP";

            try {
                playersOut = st.Players;
            } catch (Exception ex) {
                thrownOut = ex;
            }

            isPlayerCallsOut = _g5IsPlayerCallCount;
            playerCallsOut = _g5PlayerCallCount;
            List<string> trace = _g5TraceEvents;
            _g5TraceEvents = null;
            _g5TraceCombatState = null;
            _g5FirstCreature = null;
            _g5OverridePlayer = null;
            _g5ExtraEnemyCreature = null;
            _g5CreatureTags = null;
            return trace;
        }

        private static void TestG5CombatPlayersSnapshot() {
            MethodInfo csPlayersGetter = typeof(CombatState).GetProperty("Players", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            MethodInfo csCreaturesGetter = typeof(CombatState).GetProperty("Creatures", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            MethodInfo crIsPlayerGetter = typeof(Creature).GetProperty("IsPlayer", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            MethodInfo crPlayerGetter = typeof(Creature).GetProperty("Player", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            Assert(csPlayersGetter != null && csCreaturesGetter != null && crIsPlayerGetter != null && crPlayerGetter != null,
                "Resolved CombatState and Creature getters");

            // 1. Master/Config OFF does not install and exposes disabled reason
            CompatConfig.ApplyBeta5UiValues("TestG5Disabled", true, true, true, false, true, true, true, true, true, true, true, false, false, false, false, false, false, false, false, false, false);
            CombatStatePlayersSnapshotAdapter.ResetForTests();
            Harmony hDisabled = new Harmony("Sts2PerfCompatFix.Test.G5.Disabled");
            PatchRegistry regDisabled = new PatchRegistry(hDisabled);
            CombatStatePlayersSnapshotAdapter.TryInstall(regDisabled, null, null, delegate(string s) { }, delegate(string w) { });
            CombatPlayersSnapshotStats disabledStats = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
            Assert(!disabledStats.Installed && disabledStats.StatusTag == "Disabled(MasterOff)",
                "G5 stays unpatched with Disabled(MasterOff) when Combat&Input master is OFF");
            hDisabled.UnpatchAll("Sts2PerfCompatFix.Test.G5.Disabled");

            // 2. Conservative external-patch rejection across bypassed/retained-field getters & bypassed lambdas
            string[] expectedTargets = new string[] {
                "CombatState.Players",
                "CombatState.PlayerCreatures",
                "CombatState.Creatures",
                "CombatState.Allies",
                "CombatState.Enemies",
                "ICombatState.Players",
                "ICombatState.Allies",
                "ICombatState.Enemies"
            };
            CompatConfig.ApplyExternalValues("TestG5", true, true, true, true, true, false, false, false, false, true, false, false, false, false, false, false);
            for (int i = 0; i < expectedTargets.Length; i++) {
                string blocked = expectedTargets[i];
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                string hId = "Sts2PerfCompatFix.Test.G5.Blocked." + i;
                Harmony hBlocked = new Harmony(hId);
                PatchRegistry regBlocked = new PatchRegistry(hBlocked);
                List<string> warns = new List<string>();
                CombatStatePlayersSnapshotAdapter.TryInstall(
                    regBlocked,
                    delegate(MethodBase mb) {
                        return mb != null && mb.DeclaringType != null && (mb.DeclaringType.Name + "." + mb.Name.Replace("get_", "")) == blocked;
                    },
                    null,
                    delegate(string s) { },
                    delegate(string w) { warns.Add(w); }
                );
                CombatPlayersSnapshotStats bs = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
                Assert(!bs.Installed && bs.FailureReason == "ExternalPatch:" + blocked && warns.Count == 1,
                    "External patch on " + blocked + " must skip conservatively (got " + bs.FailureReason + ")");
                hBlocked.UnpatchAll(hId);
            }

            // 2b. Real 0Harmony patch on bypassed compiler-generated lambdas (<get_Players>b__* / <get_PlayerCreatures>b__*) must reject
            MethodInfo unusedPlayersGetter;
            MethodInfo playersLambda;
            MethodInfo playerCreaturesLambda;
            string morphCheckErr;
            Assert(CombatStatePlayersSnapshotAdapter.VerifyAllVanillaMorphologies(null, out unusedPlayersGetter, out playersLambda, out playerCreaturesLambda, out morphCheckErr),
                "VerifyAllVanillaMorphologies extracts both bypassed lambdas: " + morphCheckErr);
            Assert(playersLambda != null && playerCreaturesLambda != null, "Extracted bypassed lambdas");
            MethodInfo[] lambdaTargets = new MethodInfo[] { playersLambda, playerCreaturesLambda };
            string[] lambdaReasons = new string[] { "ExternalPatch:CombatState.Players.Lambda", "ExternalPatch:CombatState.PlayerCreatures.Lambda" };
            for (int i = 0; i < lambdaTargets.Length; i++) {
                Harmony hLambdaExt = new Harmony("Sts2PerfCompatFix.Test.G5.LambdaExt." + i);
                Harmony hLambdaSkip = new Harmony("Sts2PerfCompatFix.Test.G5.LambdaSkip." + i);
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                try {
                    MethodInfo lp = typeof(Program).GetMethod("G5BypassedLambdaPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                    hLambdaExt.Patch(lambdaTargets[i], new HarmonyMethod(lp), null, null, null);
                    PatchRegistry regLambda = new PatchRegistry(hLambdaSkip);
                    CombatStatePlayersSnapshotAdapter.TryInstall(regLambda, null, null, delegate(string s) { }, delegate(string w) { });
                    CombatPlayersSnapshotStats lstats = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
                    Assert(!lstats.Installed && lstats.FailureReason == lambdaReasons[i],
                        "Bypassed lambda patch must reject cleanly (" + lambdaReasons[i] + " vs " + lstats.FailureReason + ")");
                } finally {
                    hLambdaExt.UnpatchAll("Sts2PerfCompatFix.Test.G5.LambdaExt." + i);
                    hLambdaSkip.UnpatchAll("Sts2PerfCompatFix.Test.G5.LambdaSkip." + i);
                }
            }

            // 3. Synthetic IL morphology mismatch rejects cleanly and leaves getter unpatched
            CombatStatePlayersSnapshotAdapter.ResetForTests();
            Harmony hMorph = new Harmony("Sts2PerfCompatFix.Test.G5.MorphMismatch");
            PatchRegistry regMorphMismatch = new PatchRegistry(hMorph);
            CombatStatePlayersSnapshotAdapter.TryInstall(
                regMorphMismatch,
                AlwaysFalsePatchChecker,
                delegate(MethodBase mb) {
                    if (mb == csPlayersGetter) {
                        List<CodeInstruction> bad = new List<CodeInstruction>();
                        bad.Add(new CodeInstruction(OpCodes.Ldnull));
                        bad.Add(new CodeInstruction(OpCodes.Ret));
                        return bad;
                    }
                    return PatchProcessor.GetOriginalInstructions(mb);
                },
                delegate(string s) { },
                delegate(string w) { }
            );
            CombatPlayersSnapshotStats ms = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
            Assert(!ms.Installed && ms.StatusTag.StartsWith("Unsupported("),
                "IL morphology mismatch must reject conservatively: " + ms.StatusTag);
            Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(csPlayersGetter),
                "CombatState.Players must remain unpatched on morphology mismatch");
            hMorph.UnpatchAll("Sts2PerfCompatFix.Test.G5.MorphMismatch");

            // 4. Real 0Harmony external patch on CombatState.Creatures triggers real pre-check skip
            Harmony extHarmony = new Harmony("Sts2PerfCompatFix.Test.G5.ExternalMod");
            Harmony hRealSkip = new Harmony("Sts2PerfCompatFix.Test.G5.RealSkip");
            CombatStatePlayersSnapshotAdapter.ResetForTests();
            PatchRegistry regRealSkip = new PatchRegistry(hRealSkip);
            try {
                MethodInfo prefixMethod = typeof(Program).GetMethod("G3DummySideGetterPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                extHarmony.Patch(csCreaturesGetter, new HarmonyMethod(prefixMethod), null, null, null);
                CombatStatePlayersSnapshotAdapter.TryInstall(regRealSkip, null, null, delegate(string s) { }, delegate(string w) { });
                CombatPlayersSnapshotStats rs = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
                Assert(!rs.Installed && rs.FailureReason == "ExternalPatch:CombatState.Creatures",
                    "Real Harmony prefix on CombatState.Creatures must skip G5 cleanly: " + rs.FailureReason);
            } finally {
                extHarmony.UnpatchAll("Sts2PerfCompatFix.Test.G5.ExternalMod");
                hRealSkip.UnpatchAll("Sts2PerfCompatFix.Test.G5.RealSkip");
            }
            Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(csPlayersGetter),
                "CombatState.Players still unpatched after external skip cleanup");

            // 5. Capture REAL vanilla baseline (Players, IterateHookListeners, mutations, NullRef, allocations)
            CombatState emptyState = CreateEmptyG5CombatState();
            IReadOnlyList<Player> vanillaEmptyPlayers = emptyState.Players;
            Assert(vanillaEmptyPlayers.Count == 0, "Vanilla empty combat Players.Count == 0");

            Player vp1, vp2Inactive, vp3Enemy;
            Creature vp1Dup;
            CombatState complexState = BuildComplexG5CombatState(out vp1, out vp2Inactive, out vp3Enemy, out vp1Dup);
            IReadOnlyList<Player> vanillaComplexPlayers = complexState.Players;
            Assert(vanillaComplexPlayers.Count == 4, "Vanilla complex Players count == 4 (P1, P2 inactive, P1 dup, P3 enemy)");
            List<AbstractModel> vanillaComplexListeners = CollectListeners(complexState);

            List<AbstractModel> vanillaMutateAdd = RunMidEnumerationMutationScenario(true, false);
            List<AbstractModel> vanillaMutateRemove = RunMidEnumerationMutationScenario(false, true);
            int vanillaDirectMut = RunDirectPlayersMidEnumerationMutation();
            Assert(vanillaDirectMut == 4, "Vanilla direct Players mid-enumeration mutation count == 4");

            // Null element in _allies or _enemies throws NullReferenceException in vanilla
            CombatState nullAllyState = CreateEmptyG5CombatState();
            ((List<Creature>)nullAllyState.Allies).Add(null);
            bool vanillaNullAllyThrew = false;
            try { IReadOnlyList<Player> unused = nullAllyState.Players; } catch (NullReferenceException) { vanillaNullAllyThrew = true; }
            Assert(vanillaNullAllyThrew, "Vanilla throws NullReferenceException for null creature in _allies");

            CombatState nullEnemyState = CreateEmptyG5CombatState();
            ((List<Creature>)nullEnemyState.Enemies).Add(null);
            bool vanillaNullEnemyThrew = false;
            try { IReadOnlyList<Player> unused = nullEnemyState.Players; } catch (NullReferenceException) { vanillaNullEnemyThrew = true; }
            Assert(vanillaNullEnemyThrew, "Vanilla throws NullReferenceException for null creature in _enemies");

            long vanillaPlayersBytes = MeasurePlayersCallsBytes(complexState, 400);
            long vanillaCombinedBytes = MeasureHookSubscribersCombinedBytes(complexState, 150);

            // 6. Install G5 via REAL 0Harmony with G3 OFF (independent verification!)
            CompatConfig.ApplyExternalValues("TestG5Active", true, true, true, true, true, false, false, false, false, true, false, false, false, false, false, false);
            Assert(CompatConfig.EnableCombatPlayersSnapshot && !CompatConfig.EnableCombatHookCapacity,
                "G5 active independently while G3 disabled");
            Harmony hActive = new Harmony("Sts2PerfCompatFix.Test.G5.Active");
            CombatStatePlayersSnapshotAdapter.ResetForTests();
            PatchRegistry regActive = new PatchRegistry(hActive);
            try {
                CombatStatePlayersSnapshotAdapter.TryInstall(regActive, null, null, delegate(string s) { }, delegate(string w) { });
                CombatPlayersSnapshotStats activeStats = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
                Assert(activeStats.Installed && activeStats.StatusTag == "Active(Patched)" && activeStats.TranspilerApplyCount == 1,
                    "G5 must install cleanly on real sts2 CombatState.get_Players: " + activeStats.StatusTag);
                Assert(CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(csPlayersGetter),
                    "Harmony reports active patch on CombatState.get_Players");

                // 6a. Exact parity checks
                IReadOnlyList<Player> patchedEmpty = emptyState.Players;
                Assert(patchedEmpty.Count == 0, "Patched empty combat Players.Count == 0");

                IReadOnlyList<Player> patchedComplex1 = complexState.Players;
                IReadOnlyList<Player> patchedComplex2 = complexState.Players;
                Assert(!object.ReferenceEquals(patchedComplex1, patchedComplex2),
                    "Every call returns a distinct fresh List<Player> instance");
                AssertPlayerListEqual(vanillaComplexPlayers, patchedComplex1,
                    "Patched CombatState.Players preserves order, inactive players, duplicates, and enemy-side players");

                // 6b. Snapshot isolation: mutating returned List<Player> does not pollute next call or _allies/_enemies
                List<Player> mutable1 = (List<Player>)patchedComplex1;
                mutable1.Clear();
                AssertPlayerListEqual(vanillaComplexPlayers, complexState.Players,
                    "Mutating returned Players list must not affect subsequent CombatState.Players calls");

                // 6c. Full IterateHookListeners equivalence
                List<AbstractModel> patchedComplexListeners = CollectListeners(complexState);
                AssertSequenceReferenceEqual(vanillaComplexListeners, patchedComplexListeners,
                    "CombatState.IterateHookListeners matches vanilla identically with G5 enabled");

                // 6d. Mid-enumeration mutations match vanilla identically (both IterateHookListeners and direct Players foreach)
                List<AbstractModel> patchedMutateAdd = RunMidEnumerationMutationScenario(true, false);
                List<AbstractModel> patchedMutateRemove = RunMidEnumerationMutationScenario(false, true);
                AssertModelTypeSequenceEqual(vanillaMutateAdd, patchedMutateAdd,
                    "Mid-enumeration Ally add matches vanilla listener sequence");
                AssertModelTypeSequenceEqual(vanillaMutateRemove, patchedMutateRemove,
                    "Mid-enumeration Enemy remove matches vanilla listener sequence");
                int patchedDirectMut = RunDirectPlayersMidEnumerationMutation();
                Assert(patchedDirectMut == vanillaDirectMut, "Patched direct Players mid-enumeration mutation count matches vanilla");

                // 6e. Null element throws NullReferenceException identically to vanilla
                bool patchedNullAllyThrew = false;
                try { IReadOnlyList<Player> unused = nullAllyState.Players; } catch (NullReferenceException) { patchedNullAllyThrew = true; }
                Assert(patchedNullAllyThrew, "Patched CombatState.Players throws NullReferenceException for null creature in _allies");

                bool patchedNullEnemyThrew = false;
                try { IReadOnlyList<Player> unused = nullEnemyState.Players; } catch (NullReferenceException) { patchedNullEnemyThrew = true; }
                Assert(patchedNullEnemyThrew, "Patched CombatState.Players throws NullReferenceException for null creature in _enemies");

                // 6f. Allocation reduction verification
                long patchedPlayersBytes = MeasurePlayersCallsBytes(complexState, 400);
                long patchedCombinedBytes = MeasureHookSubscribersCombinedBytes(complexState, 150);
                Console.WriteLine("  [G5 Alloc] 400x Players: vanilla=" + vanillaPlayersBytes + " B vs snapshot=" + patchedPlayersBytes
                    + " B | 150x Iterate+Players: vanilla=" + vanillaCombinedBytes + " B vs snapshot=" + patchedCombinedBytes + " B");
                Assert(patchedPlayersBytes < vanillaPlayersBytes,
                    "Patched CombatState.Players must allocate less than vanilla (" + patchedPlayersBytes + " vs " + vanillaPlayersBytes + ")");
                Assert(patchedCombinedBytes < vanillaCombinedBytes,
                    "Patched combined loop must allocate less than vanilla (" + patchedCombinedBytes + " vs " + vanillaCombinedBytes + ")");
            } finally {
                hActive.UnpatchAll("Sts2PerfCompatFix.Test.G5.Active");
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }

            // 7. Vanilla restored cleanly after UnpatchAll
            AssertPlayerListEqual(vanillaComplexPlayers, complexState.Players, "Vanilla CombatState.Players works cleanly after UnpatchAll");
            AssertSequenceReferenceEqual(vanillaComplexListeners, CollectListeners(complexState), "Vanilla IterateHookListeners intact after UnpatchAll");

            // 8. Retained Creature.IsPlayer & Creature.Player external Harmony Prefix/Postfix coexistence & phased order verification (Plan C)
            // Execute in a fresh child process before sts2.dll lambdas/getters are Tier-1 JIT-inlined so both vanilla & G5 execute real Creature hooks cleanly.
            string selfDll = typeof(Program).Assembly.Location;
            System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo();
            psi.FileName = "dotnet";
            psi.Arguments = "\"" + selfDll + "\" \"" + (_managedDir ?? "") + "\" \"" + (_baseLibDir ?? "") + "\" --verify-g5-ext";
            psi.UseShellExecute = false;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (System.Diagnostics.Process child = System.Diagnostics.Process.Start(psi)) {
                string childOut = child.StandardOutput.ReadToEnd();
                string childErr = child.StandardError.ReadToEnd();
                child.WaitForExit();
                Assert(child.ExitCode == 0,
                    "G5 retained Creature external-patch equivalence subprocess failed (exit=" + child.ExitCode + "): " + childOut + " | " + childErr);
                if (!string.IsNullOrEmpty(childOut)) {
                    Console.WriteLine("  " + childOut.Trim());
                }
            }
        }

        private static void RunG5RetainedCreatureExtEquivalenceTest() {
            MethodInfo crIsPlayerGetter = typeof(Creature).GetProperty("IsPlayer", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            MethodInfo crPlayerGetter = typeof(Creature).GetProperty("Player", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            Assert(crIsPlayerGetter != null && crPlayerGetter != null, "Resolved Creature.IsPlayer and Creature.Player getters");

            Player[] sharedSidePlayers = new Player[] {
                CreateTestPlayer(101UL, true),
                CreateTestPlayer(202UL, true),
                CreateTestPlayer(303UL, true),
                CreateTestPlayer(404UL, true)
            };
            Harmony hExtCreature = new Harmony("Sts2PerfCompatFix.Test.G5.RetainedCreatureExt");
            Harmony hActiveWithExt = new Harmony("Sts2PerfCompatFix.Test.G5.ActiveWithExt");
            try {
                MethodInfo mIsPlayerPre = typeof(Program).GetMethod("G5TraceIsPlayerPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mIsPlayerPost = typeof(Program).GetMethod("G5TraceIsPlayerPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mPlayerPre = typeof(Program).GetMethod("G5TracePlayerPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mPlayerPost = typeof(Program).GetMethod("G5TracePlayerPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                hExtCreature.Patch(crIsPlayerGetter, new HarmonyMethod(mIsPlayerPre), new HarmonyMethod(mIsPlayerPost), null, null);
                hExtCreature.Patch(crPlayerGetter, new HarmonyMethod(mPlayerPre), new HarmonyMethod(mPlayerPost), null, null);

                int[] modes = new int[] { 1, 2, 3, 4, 5 };
                IReadOnlyList<Player>[] vanPlayers = new IReadOnlyList<Player>[modes.Length];
                Exception[] vanExceptions = new Exception[modes.Length];
                int[] vanIsPlayerCalls = new int[modes.Length];
                int[] vanPlayerCalls = new int[modes.Length];
                List<string>[] vanTraces = new List<string>[modes.Length];
                for (int i = 0; i < modes.Length; i++) {
                    vanTraces[i] = RunG5SideEffectScenario(modes[i], sharedSidePlayers, out vanPlayers[i], out vanExceptions[i], out vanIsPlayerCalls[i], out vanPlayerCalls[i]);
                    Assert(vanIsPlayerCalls[i] > 0, "Fresh subprocess vanilla trace actually executed Creature.IsPlayer hooks in mode " + modes[i]);
                }

                // Install G5 WITH Creature.IsPlayer & Creature.Player actively patched via real 0Harmony
                CompatConfig.ApplyExternalValues("TestG5WithCreatureExt", true, true, true, true, true, false, false, false, false, true, false, false, false, false, false, false);
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                PatchRegistry regWithExt = new PatchRegistry(hActiveWithExt);
                CombatStatePlayersSnapshotAdapter.TryInstall(regWithExt, null, null, delegate(string s) { }, delegate(string w) { });
                CombatPlayersSnapshotStats extStats = CombatStatePlayersSnapshotAdapter.GetStatsSnapshot();
                Assert(extStats.Installed && extStats.StatusTag == "Active(Patched+ExtCreature)" && extStats.TranspilerApplyCount == 1,
                    "Plan C must install cleanly when Creature.IsPlayer/Player have external patches: " + extStats.StatusTag);

                for (int i = 0; i < modes.Length; i++) {
                    IReadOnlyList<Player> patPlayers;
                    Exception patException;
                    int patIsPlayerCalls;
                    int patPlayerCalls;
                    List<string> patTrace = RunG5SideEffectScenario(modes[i], sharedSidePlayers, out patPlayers, out patException, out patIsPlayerCalls, out patPlayerCalls);

                    Assert(patIsPlayerCalls == vanIsPlayerCalls[i] && patPlayerCalls == vanPlayerCalls[i],
                        "Scenario " + modes[i] + " call counts match vanilla (IsPlayer " + patIsPlayerCalls + " vs " + vanIsPlayerCalls[i]
                        + ", Player " + patPlayerCalls + " vs " + vanPlayerCalls[i] + ")");
                    AssertStringSequenceEqual(vanTraces[i], patTrace, "Scenario " + modes[i] + " exact call/event trace matches vanilla");

                    if (vanExceptions[i] != null) {
                        Assert(patException != null && patException.GetType() == vanExceptions[i].GetType(),
                            "Scenario " + modes[i] + " exception matches vanilla");
                    } else {
                        Assert(patException == null, "Scenario " + modes[i] + " unexpectedly threw: " + patException);
                        AssertPlayerListEqual(vanPlayers[i], patPlayers, "Scenario " + modes[i] + " returned Players references and order match vanilla");
                    }
                }
                Console.WriteLine("[G5 RetainedExt] 5/5 real-Harmony Creature.IsPlayer/Player Prefix/Postfix scenarios matched vanilla (traces, counts, refs)");
            } finally {
                hActiveWithExt.UnpatchAll("Sts2PerfCompatFix.Test.G5.ActiveWithExt");
                hExtCreature.UnpatchAll("Sts2PerfCompatFix.Test.G5.RetainedCreatureExt");
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private class SimNode {
            public string Name;
            public readonly List<SimNode> Children = new List<SimNode>();
            public readonly List<SimNode> InternalChildren = new List<SimNode>();

            public SimNode(string name) {
                Name = name;
            }

            public SimNode AddChild(SimNode child, bool isInternal) {
                if (isInternal) InternalChildren.Add(child);
                else Children.Add(child);
                return child;
            }

            public SimNode GetNodeOrNull(string path) {
                if (path == null) return null;
                if (path.Length == 0 || path == ".") return this;
                string[] parts = path.Split('/');
                SimNode cur = this;
                for (int i = 0; i < parts.Length; i++) {
                    string seg = parts[i];
                    if (seg.Length == 0 || seg == ".") continue;
                    SimNode next = null;
                    for (int j = 0; j < cur.Children.Count; j++) {
                        if (string.Equals(cur.Children[j].Name, seg, StringComparison.Ordinal)) {
                            next = cur.Children[j];
                            break;
                        }
                    }
                    if (next == null) {
                        for (int j = 0; j < cur.InternalChildren.Count; j++) {
                            if (string.Equals(cur.InternalChildren[j].Name, seg, StringComparison.Ordinal)) {
                                next = cur.InternalChildren[j];
                                break;
                            }
                        }
                    }
                    if (next == null) return null;
                    cur = next;
                }
                return cur;
            }

            public List<SimNode> GetChildren(bool includeInternal) {
                if (!includeInternal) return new List<SimNode>(Children);
                List<SimNode> all = new List<SimNode>(Children.Count + InternalChildren.Count);
                all.AddRange(Children);
                all.AddRange(InternalChildren);
                return all;
            }

            public int GetChildCount(bool includeInternal) {
                return includeInternal ? (Children.Count + InternalChildren.Count) : Children.Count;
            }

            public SimNode GetChild(int idx, bool includeInternal) {
                if (!includeInternal) return Children[idx];
                if (idx < Children.Count) return Children[idx];
                return InternalChildren[idx - Children.Count];
            }
        }

        private class SimControl : SimNode {
            public SimControl(string name) : base(name) { }
        }

        private static SimNode SimVanillaFindNodeByName(SimNode root, string name, int depth, ref int visitCount) {
            if (depth < 0) return null;
            visitCount++;
            if (string.Equals(root.Name, name, StringComparison.OrdinalIgnoreCase)) {
                return root;
            }
            List<SimNode> children = root.GetChildren(false);
            for (int i = 0; i < children.Count; i++) {
                SimNode found = SimVanillaFindNodeByName(children[i], name, depth - 1, ref visitCount);
                if (found != null) return found;
            }
            return null;
        }

        private static SimNode SimIndexedFindNodeByName(SimNode root, string name, int depth, ref int visitCount) {
            if (depth < 0) return null;
            visitCount++;
            if (string.Equals(root.Name, name, StringComparison.OrdinalIgnoreCase)) {
                return root;
            }
            if (depth == 0) return null;
            int count = root.GetChildCount(false);
            for (int i = 0; i < count; i++) {
                SimNode found = SimIndexedFindNodeByName(root.GetChild(i, false), name, depth - 1, ref visitCount);
                if (found != null) return found;
            }
            return null;
        }

        private static SimControl SimFindControlNode(SimNode root, string pathOrName, bool useSlashSkip, bool useIndexed, out int dfsVisits) {
            dfsVisits = 0;
            SimControl direct = root.GetNodeOrNull(pathOrName) as SimControl;
            if (direct != null) return direct;
            if (useSlashSkip && RegentFontLookupBridge.ShouldSkipNamedFallbackOnMiss(pathOrName)) {
                return null;
            }
            SimNode found = useIndexed
                ? SimIndexedFindNodeByName(root, pathOrName, 8, ref dfsVisits)
                : SimVanillaFindNodeByName(root, pathOrName, 8, ref dfsVisits);
            return found as SimControl;
        }

        private static void G6DummyExternalPrefix() { }

        private static void TestG6RegentFontLookup() {
            string regentDll = RequireWorkshopSample("G6.RegentFont", @"3747626664\RegentCardsAnimeRework.dll");

            Assembly regentAsm = Assembly.LoadFrom(regentDll);
            Type applierType = regentAsm.GetType("regentCardsAnimeRework.FontRuntimeApplier", false);
            Assert(applierType != null, "Resolved regentCardsAnimeRework.FontRuntimeApplier");
            MethodInfo mFindControl = applierType.GetMethod("FindControlNode", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(Godot.Node), typeof(string) }, null);
            MethodInfo mFindByName = applierType.GetMethod("FindNodeByName", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(Godot.Node), typeof(string), typeof(int) }, null);
            Assert(mFindControl != null && mFindByName != null, "Resolved FindControlNode & FindNodeByName");

            // 1. Default ON is reflected in CompatConfig defaults; explicit OFF does not install
            CompatConfig.ResetDefaults();
            Assert(CompatConfig.EnableRegentFontLookup && CompatConfig.EnableCombatHookCapacity,
                "G6 and G3 default to enabled after promotion");
            int tmpApplied;
            int tmpIgnored;
            CompatConfig.ApplyConfigLines(new string[] { "EnableRegentFontLookup=false" }, out tmpApplied, out tmpIgnored);
            RegentFontLookupAdapter.ResetForTests();
            Harmony hDis = new Harmony("Sts2PerfCompatFix.Test.G6.Disabled");
            RegentFontLookupAdapter.TryInstall(regentAsm, new PatchRegistry(hDis));
            RegentFontLookupStats disStats = RegentFontLookupAdapter.GetStatsSnapshot();
            Assert(!disStats.Installed && disStats.StatusTag == "NotInstalled", "G6 stays NotInstalled when EnableRegentFontLookup is false");
            hDis.UnpatchAll("Sts2PerfCompatFix.Test.G6.Disabled");

            // 2. Conservative external patch rejection across all 7 Regent + Godot targets
            string[] blockedTargets = new string[] {
                "FontRuntimeApplier.FindControlNode",
                "FontRuntimeApplier.FindNodeByName",
                "Godot.Node.GetNodeOrNull",
                "Godot.Node.get_Name",
                "Godot.Node.GetChildren",
                "Godot.Node.GetChildCount",
                "Godot.Node.GetChild"
            };
            CompatConfig.ApplyExternalValues("TestG6", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
            for (int i = 0; i < blockedTargets.Length; i++) {
                string blocked = blockedTargets[i];
                string[] parts = blocked.Split('.');
                string expectedType = parts[parts.Length - 2];
                string expectedMethod = parts[parts.Length - 1];
                string reason;
                Assert(RegentFontLookupAdapter.DetectExternalPatches(
                    mFindControl,
                    mFindByName,
                    true,
                    delegate(MethodBase mb) {
                        return mb != null && mb.DeclaringType != null && mb.DeclaringType.Name == expectedType && mb.Name == expectedMethod;
                    },
                    out reason
                ) && reason == "ExternalPatch:" + blocked, "DetectExternalPatches catches " + blocked + " (got " + reason + ")");
            }

            // 2b. Real 0Harmony external Prefix on Godot.Node.GetChildren skips TryInstall cleanly
            Harmony hExtGodot = new Harmony("Sts2PerfCompatFix.Test.G6.ExtGodot");
            Harmony hSkipReg = new Harmony("Sts2PerfCompatFix.Test.G6.SkipReg");
            RegentFontLookupAdapter.ResetForTests();
            try {
                MethodInfo getChildren = typeof(Godot.Node).GetMethod("GetChildren", BindingFlags.Instance | BindingFlags.Public, null, new Type[] { typeof(bool) }, null);
                MethodInfo dummyPre = typeof(Program).GetMethod("G6DummyExternalPrefix", BindingFlags.NonPublic | BindingFlags.Static);
                hExtGodot.Patch(getChildren, new HarmonyMethod(dummyPre), null, null, null);
                RegentFontLookupAdapter.TryInstall(regentAsm, new PatchRegistry(hSkipReg), null, null, delegate(string s) { }, delegate(string w) { });
                RegentFontLookupStats skipStats = RegentFontLookupAdapter.GetStatsSnapshot();
                Assert(!skipStats.Installed && skipStats.FailureReason == "ExternalPatch:Godot.Node.GetChildren",
                    "Real Harmony prefix on Godot.Node.GetChildren skips G6 cleanly: " + skipStats.FailureReason);
            } finally {
                hExtGodot.UnpatchAll("Sts2PerfCompatFix.Test.G6.ExtGodot");
                hSkipReg.UnpatchAll("Sts2PerfCompatFix.Test.G6.SkipReg");
            }

            // 3. Synthetic IL morphology mismatch on FindControlNode and FindNodeByName rejects cleanly and keeps targets unpatched
            Harmony hMorph = new Harmony("Sts2PerfCompatFix.Test.G6.Morph");
            RegentFontLookupAdapter.ResetForTests();
            RegentFontLookupAdapter.TryInstall(
                regentAsm,
                new PatchRegistry(hMorph),
                AlwaysFalsePatchChecker,
                delegate(MethodBase mb) {
                    if (mb == mFindControl) {
                        return new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Ret) };
                    }
                    return PatchProcessor.GetOriginalInstructions(mb);
                },
                delegate(string s) { },
                delegate(string w) { }
            );
            RegentFontLookupStats morphStats1 = RegentFontLookupAdapter.GetStatsSnapshot();
            Assert(!morphStats1.Installed && morphStats1.StatusTag.StartsWith("Unsupported(") && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl),
                "FindControlNode IL mismatch rejects cleanly: " + morphStats1.StatusTag);
            hMorph.UnpatchAll("Sts2PerfCompatFix.Test.G6.Morph");

            // 3b. Partial failure transactional rollback: FindControlNode IL passes precheck, FindNodeByName morph check fails -> neither is patched
            Harmony hMorph2 = new Harmony("Sts2PerfCompatFix.Test.G6.Morph2");
            RegentFontLookupAdapter.ResetForTests();
            RegentFontLookupAdapter.TryInstall(
                regentAsm,
                new PatchRegistry(hMorph2),
                AlwaysFalsePatchChecker,
                delegate(MethodBase mb) {
                    if (mb == mFindByName) {
                        return new List<CodeInstruction> { new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Ret) };
                    }
                    return PatchProcessor.GetOriginalInstructions(mb);
                },
                delegate(string s) { },
                delegate(string w) { }
            );
            RegentFontLookupStats morphStats2 = RegentFontLookupAdapter.GetStatsSnapshot();
            Assert(!morphStats2.Installed && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl) && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindByName),
                "FindNodeByName IL mismatch leaves both methods unpatched");
            hMorph2.UnpatchAll("Sts2PerfCompatFix.Test.G6.Morph2");

            // 3c. Semantic mutations preserving exact 63-instruction count (depth decrement 1->2, Clt->Cgt, stripped ExceptionBlocks) must reject cleanly
            Harmony hMorphSem = new Harmony("Sts2PerfCompatFix.Test.G6.MorphSem");
            string[] g6SemModes = new string[] { "dec2", "cmp", "noeh" };
            for (int sm = 0; sm < g6SemModes.Length; sm++) {
                string mode = g6SemModes[sm];
                RegentFontLookupAdapter.ResetForTests();
                RegentFontLookupAdapter.TryInstall(
                    regentAsm,
                    new PatchRegistry(hMorphSem),
                    AlwaysFalsePatchChecker,
                    delegate(MethodBase mb) {
                        List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                        if (mb != mFindByName) return orig;
                        List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                        for (int k = 0; k < orig.Count; k++) cloned.Add(new CodeInstruction(orig[k]));
                        if (mode == "dec2") {
                            int idxDec = cloned.FindIndex(delegate(CodeInstruction x) { return x.opcode == OpCodes.Ldc_I4_1; });
                            Assert(idxDec >= 0 && cloned[idxDec + 1].opcode == OpCodes.Sub, "Located depth decrement");
                            cloned[idxDec].opcode = OpCodes.Ldc_I4_2;
                        } else if (mode == "cmp") {
                            Assert(cloned[3].opcode == OpCodes.Clt, "Located depth < 0 Clt");
                            cloned[3].opcode = OpCodes.Cgt;
                        } else {
                            for (int k = 0; k < cloned.Count; k++) cloned[k].blocks.Clear();
                        }
                        return cloned;
                    },
                    delegate(string s) { },
                    delegate(string w) { }
                );
                RegentFontLookupStats semStats = RegentFontLookupAdapter.GetStatsSnapshot();
                Assert(!semStats.Installed && semStats.StatusTag.StartsWith("Unsupported(")
                    && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl)
                    && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindByName),
                    "FindNodeByName semantic mutation '" + mode + "' must reject cleanly: " + semStats.StatusTag);
            }
            hMorphSem.UnpatchAll("Sts2PerfCompatFix.Test.G6.MorphSem");

            // 4. Real 0Harmony installation on real RegentCardsAnimeRework.dll in SlashOnly vs SlashAndChildIndex + UnpatchAll
            string oldModeEnv = Environment.GetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE");
            try {
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE", "SlashOnly");
                CompatConfig.ApplyExternalValues("TestG6SlashOnly", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
                Harmony hSlashOnly = new Harmony("Sts2PerfCompatFix.Test.G6.SlashOnly");
                RegentFontLookupAdapter.ResetForTests();
                RegentFontLookupAdapter.TryInstall(regentAsm, new PatchRegistry(hSlashOnly), null, null, delegate(string s) { }, delegate(string w) { });
                RegentFontLookupStats soStats = RegentFontLookupAdapter.GetStatsSnapshot();
                Assert(soStats.Installed && soStats.StatusTag == "Active(SlashOnly)" && soStats.TranspilerApplyCount == 1
                    && CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl)
                    && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindByName),
                    "SlashOnly mode patches ONLY FindControlNode (count=1): " + soStats.StatusTag);
                hSlashOnly.UnpatchAll("Sts2PerfCompatFix.Test.G6.SlashOnly");
                Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl), "FindControlNode unpatched cleanly");

                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE", "SlashAndChildIndex");
                CompatConfig.ApplyExternalValues("TestG6Both", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
                Harmony hBoth = new Harmony("Sts2PerfCompatFix.Test.G6.Both");
                RegentFontLookupAdapter.ResetForTests();
                RegentFontLookupAdapter.TryInstall(regentAsm, new PatchRegistry(hBoth), null, null, delegate(string s) { }, delegate(string w) { });
                RegentFontLookupStats bothStats = RegentFontLookupAdapter.GetStatsSnapshot();
                Assert(bothStats.Installed && bothStats.StatusTag == "Active(SlashAndChildIndex)" && bothStats.TranspilerApplyCount == 2
                    && CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl)
                    && CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindByName),
                    "SlashAndChildIndex mode patches BOTH FindControlNode and FindNodeByName cleanly: " + bothStats.StatusTag);
                hBoth.UnpatchAll("Sts2PerfCompatFix.Test.G6.Both");
                Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindControl) && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(mFindByName),
                    "Both Regent methods restored cleanly after UnpatchAll");
            } finally {
                Environment.SetEnvironmentVariable("STS2_REGENT_FONT_LOOKUP_MODE", oldModeEnv);
                RegentFontLookupAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }

            // 5. Managed-tree equivalence model covering all edge cases (NOTE: managed model, not native Godot C++ nodes)
            SimControl root = new SimControl("CardRoot");
            SimNode container = root.AddChild(new SimNode("Container"), false);
            SimControl titleNested = (SimControl)container.AddChild(new SimControl("TitleLabel"), false);
            SimNode nonControlMatch = root.AddChild(new SimNode("ArtNode"), false);
            SimControl dupBranch1 = (SimControl)root.AddChild(new SimControl("DupLabel"), false);
            SimControl dupBranch2 = (SimControl)container.AddChild(new SimControl("DupLabel"), false);
            SimControl nestedDupFirst = (SimControl)container.AddChild(new SimControl("NestedDup"), false);
            SimNode sibling2 = root.AddChild(new SimNode("Sibling2"), false);
            SimControl nestedDupSecond = (SimControl)sibling2.AddChild(new SimControl("NestedDup"), false);
            SimControl internalSecret = (SimControl)container.AddChild(new SimControl("InternalOnlyLabel"), true);

            // Build depth-8 and depth-9 chain
            SimNode chain = root;
            for (int d = 1; d <= 7; d++) {
                chain = chain.AddChild(new SimNode("D" + d), false);
            }
            SimControl depth8Ctrl = (SimControl)chain.AddChild(new SimControl("Depth8Label"), false);
            SimControl depth9Ctrl = (SimControl)depth8Ctrl.AddChild(new SimControl("Depth9Label"), false);

            // Separate tree where Enchantment/Label DOES exist via GetNodeOrNull path
            SimControl enchCard = new SimControl("EnchCard");
            SimNode enchNode = enchCard.AddChild(new SimNode("Enchantment"), false);
            SimControl enchLabel = (SimControl)enchNode.AddChild(new SimControl("Label"), false);
            SimNode enchNonCtrlCard = new SimNode("EnchNonCtrlCard");
            enchNonCtrlCard.AddChild(new SimNode("Enchantment"), false).AddChild(new SimNode("Label"), false);

            // Case matrix: (tree, query) -> assert exact ReferenceEquals across Vanilla, SlashOnly, SlashAndChildIndex
            SimNode[] queryTrees = new SimNode[] {
                root, root, root, root, root, root, root, root, root, root, root, enchCard, enchNonCtrlCard
            };
            string[] queryPaths = new string[] {
                "CardRoot",             // 0: root match
                "titlelabel",           // 1: OrdinalIgnoreCase case mismatch against direct GetNodeOrNull, hits via DFS
                "Container/TitleLabel", // 2: multi-segment path hit via GetNodeOrNull
                "Enchantment/Label",    // 3: multi-segment path miss -> Slash skip returns null without DFS
                "ArtNode",              // 4: GetNodeOrNull hits non-Control -> fallback DFS hits ArtNode -> isinst Control == null
                "DupLabel",             // 5: GetNodeOrNull direct child takes precedence over Container/DupLabel
                "NestedDup",            // 6: DFS preorder hits Container/NestedDup before Sibling2/NestedDup
                "Depth8Label",          // 7: exact depth 8 hits
                "Depth9Label",          // 8: depth 9 exceeds max depth -> null
                "InternalOnlyLabel",    // 9: internal children excluded by includeInternal=false -> null
                "",                     // 10: empty path hits root itself (GetNodeOrNull("") returns CardRoot control)
                "Enchantment/Label",    // 11: valid Enchantment/Label MUST STILL HIT via GetNodeOrNull despite containing '/'
                "Enchantment/Label"     // 12: path hits non-Control node inside Enchantment -> returns null identically
            };

            for (int i = 0; i < queryPaths.Length; i++) {
                int vVisits, sVisits, bVisits;
                SimControl rVanilla = SimFindControlNode(queryTrees[i], queryPaths[i], false, false, out vVisits);
                SimControl rSlashOnly = SimFindControlNode(queryTrees[i], queryPaths[i], true, false, out sVisits);
                SimControl rBoth = SimFindControlNode(queryTrees[i], queryPaths[i], true, true, out bVisits);
                Assert(object.ReferenceEquals(rVanilla, rSlashOnly) && object.ReferenceEquals(rVanilla, rBoth),
                    "Managed tree parity failed at query[" + i + "]='" + queryPaths[i] + "'");
                if (queryTrees[i] == root && queryPaths[i] == "Enchantment/Label") {
                    Assert(vVisits > 10 && sVisits == 0 && bVisits == 0,
                        "Slash miss skips entire DFS (vanilla visits=" + vVisits + ", slash=" + sVisits + ")");
                }
                if (i == 5) Assert(object.ReferenceEquals(rVanilla, dupBranch1), "Direct child DupLabel wins via GetNodeOrNull");
                if (i == 6) Assert(object.ReferenceEquals(rVanilla, nestedDupFirst), "DFS preorder visits Container/NestedDup first");
                if (i == 7) Assert(object.ReferenceEquals(rVanilla, depth8Ctrl), "Depth 8 reaches Depth8Label");
                if (i == 8) Assert(rVanilla == null, "Depth 9 rejected safely");
                if (i == 9) Assert(rVanilla == null, "Internal child excluded safely");
                if (i == 11) Assert(object.ReferenceEquals(rVanilla, enchLabel), "Valid Enchantment/Label path with '/' still resolves");
                if (i == 12) Assert(rVanilla == null, "Non-Control target at Enchantment/Label returns null");
            }

            // Null root exception parity
            bool vanNullThrew = false;
            try { int c = 0; SimVanillaFindNodeByName(null, "X", 8, ref c); } catch (NullReferenceException) { vanNullThrew = true; }
            bool idxNullThrew = false;
            try { int c = 0; SimIndexedFindNodeByName(null, "X", 8, ref c); } catch (NullReferenceException) { idxNullThrew = true; }
            Assert(vanNullThrew && idxNullThrew, "Null root throws NullReferenceException for depth >= 0");
            int negVisits = 0;
            Assert(SimVanillaFindNodeByName(null, "X", -1, ref negVisits) == null && SimIndexedFindNodeByName(null, "X", -1, ref negVisits) == null,
                "Negative depth returns null before touching root");
        }

        public static void DummyStringNamePrefix() {
        }

        private static unsafe IntPtr AllocUtf32GodotString(uint[] codePoints, long declaredSize, out IntPtr rawBlock) {
            int dataUnits = (codePoints != null && codePoints.Length > 0) ? codePoints.Length : 1;
            rawBlock = Marshal.AllocHGlobal(8 + dataUnits * 4);
            Marshal.WriteInt64(rawBlock, 0, declaredSize);
            IntPtr dataPtr = (IntPtr)(rawBlock.ToInt64() + 8);
            uint* p = (uint*)dataPtr;
            if (codePoints != null) {
                for (int i = 0; i < codePoints.Length; i++) {
                    p[i] = codePoints[i];
                }
            } else {
                p[0] = 0;
            }
            return dataPtr;
        }

        private static uint[] ToUtf32WithNull(string text) {
            if (string.IsNullOrEmpty(text)) {
                return new uint[] { 0 };
            }
            byte[] bytes = System.Text.Encoding.UTF32.GetBytes(text);
            int codeUnits = bytes.Length / 4;
            uint[] res = new uint[codeUnits + 1];
            for (int i = 0; i < codeUnits; i++) {
                res[i] = BitConverter.ToUInt32(bytes, i * 4);
            }
            res[codeUnits] = 0;
            return res;
        }

        private delegate void SetGodotStringPtrDelegate(ref Godot.NativeInterop.godot_string gs, IntPtr ptr);

        private static SetGodotStringPtrDelegate BuildSetGodotStringPtr(FieldInfo ptrField) {
            DynamicMethod dm = new DynamicMethod(
                "SetGodotStringPtr",
                typeof(void),
                new Type[] { typeof(Godot.NativeInterop.godot_string).MakeByRefType(), typeof(IntPtr) },
                typeof(Godot.NativeInterop.godot_string).Module,
                true
            );
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, ptrField);
            il.Emit(OpCodes.Ret);
            return (SetGodotStringPtrDelegate)dm.CreateDelegate(typeof(SetGodotStringPtrDelegate));
        }

        private static string RunVanillaWithExceptionTag(Godot.NativeInterop.godot_string gs, out string exType) {
            try {
                exType = null;
                return Godot.NativeInterop.Marshaling.ConvertStringToManaged(gs);
            } catch (Exception ex) {
                exType = ex.GetType().FullName;
                return null;
            }
        }

        private static string RunFastWithExceptionTag(ref Godot.NativeInterop.godot_string gs, out string exType) {
            try {
                exType = null;
                return GodotStringNameAsciiBridge.ConvertStringToManagedAsciiFast(ref gs);
            } catch (Exception ex) {
                exType = ex.GetType().FullName;
                return null;
            }
        }

        private static unsafe void TestG7GodotStringNameAsciiFastPath() {
            // Note: Managed tests below allocate real Godot.NativeInterop.godot_string unmanaged headers/UTF-32 buffers
            // to test Marshaling.ConvertStringToManaged parity without launching the Godot C++ runtime.
            // Native StringName.ToString() P/Invoke acquisition and finally->Dispose() must still be verified in-game.
            MethodInfo toStringTarget = typeof(Godot.StringName).GetMethod(
                "ToString",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null
            );
            MethodInfo isEmptyMethod = typeof(Godot.StringName).GetMethod(
                "get_IsEmpty",
                BindingFlags.Public | BindingFlags.Instance
            );
            MethodInfo convertMethod = typeof(Godot.NativeInterop.Marshaling).GetMethod(
                "ConvertStringToManaged",
                BindingFlags.Public | BindingFlags.Static
            );
            PropertyInfo bufferProp = typeof(Godot.NativeInterop.godot_string).GetProperty("Buffer", BindingFlags.Public | BindingFlags.Instance);
            PropertyInfo sizeProp = typeof(Godot.NativeInterop.godot_string).GetProperty("Size", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo bufferGetter = bufferProp != null ? bufferProp.GetGetMethod(true) : null;
            MethodInfo sizeGetter = sizeProp != null ? sizeProp.GetGetMethod(true) : null;
            MethodInfo disposeMethod = typeof(Godot.NativeInterop.godot_string).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance);
            FieldInfo ptrField = typeof(Godot.NativeInterop.godot_string).GetField("_ptr", BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo replacementConverter = typeof(GodotStringNameAsciiBridge).GetMethod("ConvertStringToManagedAsciiFast", BindingFlags.Public | BindingFlags.Static);

            Assert(toStringTarget != null && isEmptyMethod != null && convertMethod != null && bufferGetter != null && sizeGetter != null && disposeMethod != null && ptrField != null && replacementConverter != null,
                "GodotSharp StringName/godot_string/Marshaling metadata resolved");
            SetGodotStringPtrDelegate setGsPtr = BuildSetGodotStringPtr(ptrField);

            // 1) Explicit OFF stays NotInstalled (while ResetDefaults defaults EnableGodotStringNameAsciiFastPath to true)
            CompatConfig.ResetDefaults();
            Assert(CompatConfig.EnableGodotStringNameAsciiFastPath, "ResetDefaults enables StringName ASCII fast-path by default");
            int expOffApplied, expOffIgnored;
            CompatConfig.ApplyConfigLines(new string[] { "EnableGodotStringNameAsciiFastPath=false" }, out expOffApplied, out expOffIgnored);
            Assert(expOffApplied == 1 && expOffIgnored == 0 && !CompatConfig.EnableGodotStringNameAsciiFastPath,
                "Explicit OFF disables StringName ASCII fast-path");
            GodotStringNameAsciiAdapter.ResetForTests();
            Harmony hOff = new Harmony("Sts2PerfCompatFix.Test.G7.Off");
            try {
                PatchRegistry regOff = new PatchRegistry(hOff);
                GodotStringNameAsciiAdapter.TryInstall(regOff);
                Assert(!GodotStringNameAsciiAdapter.GetStatsSnapshot().Installed, "Explicit OFF keeps StringName ASCII fast-path NotInstalled");
                Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(toStringTarget), "Explicit OFF leaves StringName.ToString unpatched");
            } finally {
                hOff.UnpatchAll("Sts2PerfCompatFix.Test.G7.Off");
            }

            // 2) Real GodotSharp IL morphology succeeds and detects mismatches cleanly
            string okMorphReason;
            Assert(GodotStringNameAsciiAdapter.VerifyGodotStringMorphologies(toStringTarget, convertMethod, null, out okMorphReason),
                "Real GodotSharp StringName.ToString + ConvertStringToManaged morphology passes: " + okMorphReason);

            Func<MethodBase, List<CodeInstruction>> badToStringIl = delegate(MethodBase mb) {
                if (mb == toStringTarget) {
                    List<CodeInstruction> fake = new List<CodeInstruction>();
                    fake.Add(new CodeInstruction(OpCodes.Ldstr, "broken"));
                    fake.Add(new CodeInstruction(OpCodes.Ret));
                    return fake;
                }
                return PatchProcessor.GetOriginalInstructions(mb);
            };
            string badToStringReason;
            Assert(!GodotStringNameAsciiAdapter.VerifyGodotStringMorphologies(toStringTarget, convertMethod, badToStringIl, out badToStringReason),
                "Mismatched StringName.ToString IL must fail morphology check");

            Func<MethodBase, List<CodeInstruction>> badConvIl = delegate(MethodBase mb) {
                if (mb == convertMethod) {
                    List<CodeInstruction> fake = new List<CodeInstruction>();
                    fake.Add(new CodeInstruction(OpCodes.Ldstr, "changed"));
                    fake.Add(new CodeInstruction(OpCodes.Ret));
                    return fake;
                }
                return PatchProcessor.GetOriginalInstructions(mb);
            };
            string badConvReason;
            Assert(!GodotStringNameAsciiAdapter.VerifyGodotStringMorphologies(toStringTarget, convertMethod, badConvIl, out badConvReason),
                "Mismatched Marshaling.ConvertStringToManaged IL must fail morphology check");

            // 2b. Semantic mutations preserving exact instruction counts (flipped size==0 branch, stripped ExceptionBlocks from ToString)
            Func<MethodBase, List<CodeInstruction>> flippedConvBranchIl = delegate(MethodBase mb) {
                List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                if (mb != convertMethod) return orig;
                List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                for (int k = 0; k < orig.Count; k++) cloned.Add(new CodeInstruction(orig[k]));
                int brIdx = cloned.FindIndex(delegate(CodeInstruction x) { return x.opcode == OpCodes.Brtrue_S || x.opcode == OpCodes.Brtrue; });
                Assert(brIdx >= 0, "Located size==0 Brtrue branch");
                cloned[brIdx].opcode = cloned[brIdx].opcode == OpCodes.Brtrue_S ? OpCodes.Brfalse_S : OpCodes.Brfalse;
                return cloned;
            };
            string flippedConvReason;
            Assert(!GodotStringNameAsciiAdapter.VerifyGodotStringMorphologies(toStringTarget, convertMethod, flippedConvBranchIl, out flippedConvReason),
                "Flipped size==0 branch in ConvertStringToManaged (same length) must fail morphology check");

            Func<MethodBase, List<CodeInstruction>> strippedToStringEhIl = delegate(MethodBase mb) {
                List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                if (mb != toStringTarget) return orig;
                List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                for (int k = 0; k < orig.Count; k++) {
                    CodeInstruction copy = new CodeInstruction(orig[k]);
                    copy.blocks.Clear();
                    cloned.Add(copy);
                }
                return cloned;
            };
            string strippedEhReason;
            Assert(!GodotStringNameAsciiAdapter.VerifyGodotStringMorphologies(toStringTarget, convertMethod, strippedToStringEhIl, out strippedEhReason)
                && strippedEhReason != null && strippedEhReason.IndexOf("ExceptionRegion", StringComparison.Ordinal) >= 0,
                "Stripped ExceptionBlocks in StringName.ToString (same length) must fail morphology check: " + strippedEhReason);

            try {
                int applied, ignored;
                CompatConfig.ApplyConfigLines(new string[] { "EnableGodotStringNameAsciiFastPath=true" }, out applied, out ignored);
                Assert(applied == 1 && ignored == 0, "EnableGodotStringNameAsciiFastPath cfg applied");

                // 3) Synthetic external conflict guard checks across all 6 targets
                MethodInfo[] conflictTargets = new MethodInfo[] {
                    toStringTarget, isEmptyMethod, convertMethod, bufferGetter, sizeGetter, disposeMethod
                };
                for (int ci = 0; ci < conflictTargets.Length; ci++) {
                    MethodInfo blockedTarget = conflictTargets[ci];
                    GodotStringNameAsciiAdapter.ResetForTests();
                    Harmony hExt = new Harmony("Sts2PerfCompatFix.Test.G7.Ext." + ci);
                    try {
                        PatchRegistry regExt = new PatchRegistry(hExt);
                        GodotStringNameAsciiAdapter.TryInstall(
                            regExt,
                            delegate(MethodBase m) { return m == blockedTarget; },
                            null,
                            delegate(string s) { },
                            delegate(string s) { }
                        );
                        GodotStringNameAsciiStats extStats = GodotStringNameAsciiAdapter.GetStatsSnapshot();
                        Assert(!extStats.Installed && extStats.StatusTag.StartsWith("Skipped(", StringComparison.Ordinal),
                            "External patch on " + blockedTarget.Name + " skips safely: " + extStats.StatusTag);
                    } finally {
                        hExt.UnpatchAll("Sts2PerfCompatFix.Test.G7.Ext." + ci);
                    }
                }

                // 4) Real Harmony prefix conflict check
                Harmony conflictHarmony = new Harmony("Sts2PerfCompatFix.Test.G7.RealExt");
                Harmony hRealExtSkip = new Harmony("Sts2PerfCompatFix.Test.G7.RealExtSkip");
                try {
                    MethodInfo prefixMethod = typeof(Program).GetMethod("DummyStringNamePrefix", BindingFlags.Public | BindingFlags.Static);
                    conflictHarmony.Patch(toStringTarget, new HarmonyMethod(prefixMethod), null, null, null);
                    GodotStringNameAsciiAdapter.ResetForTests();
                    PatchRegistry regRealExt = new PatchRegistry(hRealExtSkip);
                    GodotStringNameAsciiAdapter.TryInstall(regRealExt, null, null, delegate(string s) { }, delegate(string w) { });
                    GodotStringNameAsciiStats realExtStats = GodotStringNameAsciiAdapter.GetStatsSnapshot();
                    Assert(!realExtStats.Installed && realExtStats.StatusTag.StartsWith("Skipped(", StringComparison.Ordinal),
                        "Real Harmony prefix on StringName.ToString skips safely: " + realExtStats.StatusTag);
                } finally {
                    conflictHarmony.UnpatchAll("Sts2PerfCompatFix.Test.G7.RealExt");
                    hRealExtSkip.UnpatchAll("Sts2PerfCompatFix.Test.G7.RealExtSkip");
                }

                // 5) Real Harmony transpiler install onto Godot.StringName.ToString and verify rewritten IL
                GodotStringNameAsciiAdapter.ResetForTests();
                Harmony hRealOn = new Harmony("Sts2PerfCompatFix.Test.G7.RealOn");
                PatchRegistry regOn = new PatchRegistry(hRealOn);
                try {
                    GodotStringNameAsciiAdapter.TryInstall(regOn, null, null, delegate(string s) { }, delegate(string w) { });
                    GodotStringNameAsciiStats onStats = GodotStringNameAsciiAdapter.GetStatsSnapshot();
                    Assert(onStats.Installed && onStats.StatusTag == "Active(Patched)" && onStats.TranspilerApplyCount == 1,
                        "Real transpiler install succeeded: status=" + onStats.StatusTag + ", count=" + onStats.TranspilerApplyCount);
                    Assert(CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(toStringTarget),
                        "StringName.ToString carries our transpiler patch");

                    // Apply transpiler in-memory directly against original IL to confirm ONLY ConvertStringToManaged changes and Dispose remains untouched
                    MethodInfo transpilerMethod = typeof(GodotStringNameAsciiAdapter).GetMethod("StringNameToStringTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
                    List<CodeInstruction> origIl = PatchProcessor.GetOriginalInstructions(toStringTarget);
                    List<CodeInstruction> transpiledIl = new List<CodeInstruction>((IEnumerable<CodeInstruction>)transpilerMethod.Invoke(null, new object[] { origIl }));
                    Assert(transpiledIl.Count == origIl.Count, "Transpiled IL preserves exact instruction count (" + origIl.Count + ")");
                    int replacementCalls = 0;
                    int origConverterCalls = 0;
                    int disposeCalls = 0;
                    for (int ii = 0; ii < transpiledIl.Count; ii++) {
                        MethodInfo operandMethod = transpiledIl[ii].operand as MethodInfo;
                        if (operandMethod == replacementConverter) replacementCalls++;
                        if (operandMethod == convertMethod) origConverterCalls++;
                        if (operandMethod == disposeMethod) disposeCalls++;
                    }
                    Assert(replacementCalls == 1 && origConverterCalls == 0 && disposeCalls == 1,
                        "Transpiler swapped only ConvertStringToManaged while keeping Dispose intact (rep=" + replacementCalls + ", orig=" + origConverterCalls + ", disp=" + disposeCalls + ")");
                    Assert(IlGuardHelper.CountAllExceptionBlocks(transpiledIl) == 3
                        && IlGuardHelper.HasBlockType(transpiledIl[14], ExceptionBlockType.BeginExceptionBlock)
                        && IlGuardHelper.HasBlockType(transpiledIl[18], ExceptionBlockType.BeginFinallyBlock)
                        && IlGuardHelper.HasBlockType(transpiledIl[20], ExceptionBlockType.EndExceptionBlock)
                        && IlGuardHelper.IsCallTo(transpiledIl[19], OpCodes.Call, disposeMethod),
                        "Transpiled StringName.ToString preserves try/finally ExceptionBlocks around godot_string.Dispose");
                } finally {
                    hRealOn.UnpatchAll("Sts2PerfCompatFix.Test.G7.RealOn");
                    GodotStringNameAsciiAdapter.ResetForTests();
                }

                // 6) Real Marshaling.ConvertStringToManaged vs ConvertStringToManagedAsciiFast equivalence, edge cases & counters
                // Diagnostics OFF: zero counter mutations
                CompatConfig.ApplyConfigLines(new string[] { "EnableBasicDiagnostics=false" }, out applied, out ignored);
                GodotStringNameAsciiBridge.ResetCounters();
                IntPtr offRaw;
                IntPtr offPtr = AllocUtf32GodotString(ToUtf32WithNull("DescriptionLabel"), 17L, out offRaw);
                try {
                    Godot.NativeInterop.godot_string gsOff = default(Godot.NativeInterop.godot_string);
                    setGsPtr(ref gsOff, offPtr);
                    string sOff = GodotStringNameAsciiBridge.ConvertStringToManagedAsciiFast(ref gsOff);
                    Assert(sOff == "DescriptionLabel", "ASCII fast-path decodes DescriptionLabel with diagnostics OFF");
                    long tcOff, fhOff, fbOff;
                    GodotStringNameAsciiBridge.ReadCounters(out tcOff, out fhOff, out fbOff);
                    Assert(tcOff == 0 && fhOff == 0 && fbOff == 0, "Diagnostics OFF incurs zero counter updates");
                } finally {
                    Marshal.FreeHGlobal(offRaw);
                }

                // Diagnostics ON: verify parity matrix + hit/fallback accounting
                CompatConfig.ApplyConfigLines(new string[] { "EnableBasicDiagnostics=true" }, out applied, out ignored);
                GodotStringNameAsciiBridge.ResetCounters();

                // Edge: Buffer == IntPtr.Zero -> fallback ""
                {
                    Godot.NativeInterop.godot_string gsNull = default(Godot.NativeInterop.godot_string);
                    string vEx, fEx;
                    string vRes = RunVanillaWithExceptionTag(gsNull, out vEx);
                    string fRes = RunFastWithExceptionTag(ref gsNull, out fEx);
                    Assert(vEx == fEx && vRes == fRes && vRes == string.Empty, "Null _ptr returns empty identically via fallback");
                }

                // Edge: Non-zero _ptr with declared Size == 0 -> fallback ""
                {
                    IntPtr zeroRaw;
                    IntPtr zeroPtr = AllocUtf32GodotString(new uint[] { 0 }, 0L, out zeroRaw);
                    try {
                        Godot.NativeInterop.godot_string gsZero = default(Godot.NativeInterop.godot_string);
                        setGsPtr(ref gsZero, zeroPtr);
                        string vEx, fEx;
                        string vRes = RunVanillaWithExceptionTag(gsZero, out vEx);
                        string fRes = RunFastWithExceptionTag(ref gsZero, out fEx);
                        Assert(vEx == fEx && vRes == fRes && vRes == string.Empty, "Size==0 matches vanilla fallback");
                    } finally {
                        Marshal.FreeHGlobal(zeroRaw);
                    }
                }

                // Edge: Non-zero _ptr with declared Size == -1 -> identical exception parity
                {
                    IntPtr negRaw;
                    IntPtr negPtr = AllocUtf32GodotString(new uint[] { 0 }, -1L, out negRaw);
                    try {
                        Godot.NativeInterop.godot_string gsNeg = default(Godot.NativeInterop.godot_string);
                        setGsPtr(ref gsNeg, negPtr);
                        string vEx, fEx;
                        string vRes = RunVanillaWithExceptionTag(gsNeg, out vEx);
                        string fRes = RunFastWithExceptionTag(ref gsNeg, out fEx);
                        Assert(vEx == fEx && vRes == fRes, "Negative Size preserves identical exception/result (" + vEx + ")");
                    } finally {
                        Marshal.FreeHGlobal(negRaw);
                    }
                }

                long tcBeforeMatrix, fhBeforeMatrix, fbBeforeMatrix;
                GodotStringNameAsciiBridge.ReadCounters(out tcBeforeMatrix, out fhBeforeMatrix, out fbBeforeMatrix);
                long expectedFastDelta = 0;
                long expectedFallbackDelta = 0;

                string[] testStrings = new string[] {
                    "",                          // Size=1 -> fallback
                    "X",                         // ASCII len 1 -> fast hit
                    "NCard",                     // ASCII len 5 -> fast hit
                    "DescriptionLabel",          // ASCII len 16 -> fast hit
                    new string('A', 128),        // ASCII len 128 boundary -> fast hit
                    new string('B', 129),        // ASCII len 129 over limit -> fallback
                    "ab\0cd",                    // ASCII with embedded NUL -> fast hit
                    "\u661f\u754c\u795e\u5149",  // Non-ASCII CJK -> fallback
                    "Card_\u661f\u754c",         // Mixed ASCII + CJK -> fallback
                    "\ud83d\udd25",              // Surrogate pair U+1F525 -> fallback
                    new string('\u4e2d', 128)    // Non-ASCII len 128 -> fallback
                };
                bool[] expectFast = new bool[] {
                    false, true, true, true, true, false, true, false, false, false, false
                };

                for (int si = 0; si < testStrings.Length; si++) {
                    uint[] utf32 = ToUtf32WithNull(testStrings[si]);
                    long declaredSize = utf32.Length;
                    IntPtr strRaw;
                    IntPtr strPtr = AllocUtf32GodotString(utf32, declaredSize, out strRaw);
                    try {
                        Godot.NativeInterop.godot_string gs = default(Godot.NativeInterop.godot_string);
                        setGsPtr(ref gs, strPtr);
                        string vEx, fEx;
                        string vRes = RunVanillaWithExceptionTag(gs, out vEx);
                        string fRes = RunFastWithExceptionTag(ref gs, out fEx);
                        Assert(vEx == null && fEx == null, "Parity string case " + si + " succeeded without exception");
                        Assert(vRes == fRes, "Parity string case " + si + " matched Marshaling.ConvertStringToManaged (len=" + (vRes != null ? vRes.Length : -1) + ")");
                        if (expectFast[si]) expectedFastDelta++; else expectedFallbackDelta++;
                    } finally {
                        Marshal.FreeHGlobal(strRaw);
                    }
                }

                // Invalid UTF-32 code point cases (lone surrogate 0xD800 and out-of-range 0x110000) -> identical fallback parity
                uint[][] invalidSeqs = new uint[][] {
                    new uint[] { (uint)'a', 0xD800u, 0u },
                    new uint[] { (uint)'b', 0x110000u, 0u }
                };
                for (int ii = 0; ii < invalidSeqs.Length; ii++) {
                    IntPtr invRaw;
                    IntPtr invPtr = AllocUtf32GodotString(invalidSeqs[ii], invalidSeqs[ii].Length, out invRaw);
                    try {
                        Godot.NativeInterop.godot_string gsInv = default(Godot.NativeInterop.godot_string);
                        setGsPtr(ref gsInv, invPtr);
                        string vEx, fEx;
                        string vRes = RunVanillaWithExceptionTag(gsInv, out vEx);
                        string fRes = RunFastWithExceptionTag(ref gsInv, out fEx);
                        Assert(vEx == fEx && vRes == fRes, "Invalid UTF-32 case " + ii + " preserved exact vanilla behavior (ex=" + (vEx ?? "none") + ")");
                        expectedFallbackDelta++;
                    } finally {
                        Marshal.FreeHGlobal(invRaw);
                    }
                }

                long tcAfterMatrix, fhAfterMatrix, fbAfterMatrix;
                GodotStringNameAsciiBridge.ReadCounters(out tcAfterMatrix, out fhAfterMatrix, out fbAfterMatrix);
                Assert(
                    (fhAfterMatrix - fhBeforeMatrix) == expectedFastDelta &&
                    (fbAfterMatrix - fbBeforeMatrix) == expectedFallbackDelta &&
                    (tcAfterMatrix - tcBeforeMatrix) == (expectedFastDelta + expectedFallbackDelta),
                    "Counter accounting matched exact matrix (fast=" + (fhAfterMatrix - fhBeforeMatrix) + "/" + expectedFastDelta +
                    ", fb=" + (fbAfterMatrix - fbBeforeMatrix) + "/" + expectedFallbackDelta + ")"
                );

                // 7) Managed allocation comparison on 1000x DescriptionLabel
                IntPtr benchRaw;
                IntPtr benchPtr = AllocUtf32GodotString(ToUtf32WithNull("DescriptionLabel"), 17L, out benchRaw);
                try {
                    Godot.NativeInterop.godot_string gsBench = default(Godot.NativeInterop.godot_string);
                    setGsPtr(ref gsBench, benchPtr);
                    for (int w = 0; w < 64; w++) {
                        Godot.NativeInterop.Marshaling.ConvertStringToManaged(gsBench);
                        GodotStringNameAsciiBridge.ConvertStringToManagedAsciiFast(ref gsBench);
                    }

                    int benchSink = 0;
                    long vanBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int k = 0; k < 1000; k++) {
                        benchSink += Godot.NativeInterop.Marshaling.ConvertStringToManaged(gsBench).Length;
                    }
                    long vanBytes = GC.GetAllocatedBytesForCurrentThread() - vanBefore;

                    long fastBefore = GC.GetAllocatedBytesForCurrentThread();
                    for (int k = 0; k < 1000; k++) {
                        benchSink += GodotStringNameAsciiBridge.ConvertStringToManagedAsciiFast(ref gsBench).Length;
                    }
                    long fastBytes = GC.GetAllocatedBytesForCurrentThread() - fastBefore;

                    Assert(benchSink == 32000, "Benchmark length sanity check");
                    Assert(fastBytes < vanBytes, "ASCII fast-path reduces managed allocations vs Marshaling.ConvertStringToManaged (van=" + vanBytes + ", fast=" + fastBytes + ")");
                    Console.WriteLine("[INFO] G7_AllocationBenchmark_1000x_DescriptionLabel: vanillaBytes=" + vanBytes + " fastBytes=" + fastBytes + " savedBytes=" + (vanBytes - fastBytes));
                } finally {
                    Marshal.FreeHGlobal(benchRaw);
                }
            } finally {
                CompatConfig.ResetDefaults();
                GodotStringNameAsciiAdapter.ResetForTests();
            }
        }

        public static void DummyRichTextSinePrefix() {
        }

        private static MethodInfo ResolveTestVariantExplicitConversion(Type returnType) {
            MethodInfo[] methods = typeof(Godot.Variant).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (m.Name != "op_Explicit" || m.ReturnType != returnType) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(Godot.Variant)) {
                    return m;
                }
            }
            return null;
        }

        private static RichTextSineSelfTestResult CreatePassingRichTextSineSelfTestResult() {
            return new RichTextSineSelfTestResult {
                Passed = true,
                EmptyOutcome = RichTextSinePathOutcome.FastEmpty,
                ColorOutcome = RichTextSinePathOutcome.FastNonEmpty,
                HexVisOutcome = RichTextSinePathOutcome.FastNonEmpty,
                VisOnlyOutcome = RichTextSinePathOutcome.FastNonEmpty,
                NamedIntOutcome = RichTextSinePathOutcome.FastNonEmpty,
                FailureDetail = null
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MeasureTryCompleteDeferredInstall100k(
            PatchRegistry reg,
            bool useInternal,
            Func<bool> readyCheck,
            Func<RichTextSineSelfTestResult> selfTestRunner,
            Action<string> noopLog,
            out long pass1Bytes,
            out long pass2Bytes
        ) {
            const int warmIters = 2000;
            const int measureIters = 100000;
            for (int w = 0; w < warmIters; w++) {
                bool res = useInternal
                    ? RichTextSineAdapter.TryCompleteDeferredInstall(reg, readyCheck, null, null, selfTestRunner, noopLog, noopLog)
                    : RichTextSineAdapter.TryCompleteDeferredInstall(reg);
                if (res) Assert(false, "Allocation warmup returned unexpected true");
            }
            GC.GetAllocatedBytesForCurrentThread();
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measureIters; i++) {
                bool res = useInternal
                    ? RichTextSineAdapter.TryCompleteDeferredInstall(reg, readyCheck, null, null, selfTestRunner, noopLog, noopLog)
                    : RichTextSineAdapter.TryCompleteDeferredInstall(reg);
                if (res) Assert(false, "Allocation pass1 returned unexpected true");
            }
            pass1Bytes = GC.GetAllocatedBytesForCurrentThread() - b0;
            long b1 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measureIters; i++) {
                bool res = useInternal
                    ? RichTextSineAdapter.TryCompleteDeferredInstall(reg, readyCheck, null, null, selfTestRunner, noopLog, noopLog)
                    : RichTextSineAdapter.TryCompleteDeferredInstall(reg);
                if (res) Assert(false, "Allocation pass2 returned unexpected true");
            }
            pass2Bytes = GC.GetAllocatedBytesForCurrentThread() - b1;
        }

        private static void TestH1RichTextSineFastPath() {
            string oldEnv = Environment.GetEnvironmentVariable("STS2_RICHTEXT_SINE_FAST_PATH");
            int oldMainTid = Diagnostics.MainThreadId;
            Diagnostics.MainThreadId = Thread.CurrentThread.ManagedThreadId;

            MethodInfo sineTarget = typeof(MegaCrit.Sts2.Core.RichTextTags.RichTextSine).GetMethod(
                "_ProcessCustomFX",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                new Type[] { typeof(Godot.CharFXTransform) },
                null
            );
            MethodInfo shouldTransform = typeof(MegaCrit.Sts2.Core.RichTextTags.AbstractMegaRichTextEffect).GetMethod(
                "ShouldTransformText",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null
            );
            PropertyInfo envProp = typeof(Godot.CharFXTransform).GetProperty("Env", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getEnvMethod = envProp != null ? envProp.GetGetMethod(true) : null;
            MethodInfo getEnvironmentMethod = typeof(Godot.CharFXTransform).GetMethod(
                "GetEnvironment",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );
            PropertyInfo offsetProp = typeof(Godot.CharFXTransform).GetProperty("Offset", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setOffsetMethod = offsetProp != null ? offsetProp.GetSetMethod(true) : null;
            PropertyInfo colorProp = typeof(Godot.CharFXTransform).GetProperty("Color", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setColorMethod = colorProp != null ? colorProp.GetSetMethod(true) : null;
            PropertyInfo visProp = typeof(Godot.CharFXTransform).GetProperty("Visible", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setVisibleMethod = visProp != null ? visProp.GetSetMethod(true) : null;
            MethodInfo mathfSin = typeof(Godot.Mathf).GetMethod("Sin", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(float) }, null);
            FieldInfo colorKeyField = typeof(MegaCrit.Sts2.Core.RichTextTags.RichTextUtil).GetField("colorKey", BindingFlags.Public | BindingFlags.Static);
            FieldInfo visibleKeyField = typeof(MegaCrit.Sts2.Core.RichTextTags.RichTextUtil).GetField("visibleKey", BindingFlags.Public | BindingFlags.Static);
            MethodInfo dictTryGetValue = typeof(Godot.Collections.Dictionary).GetMethod(
                "TryGetValue",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(Godot.Variant), typeof(Godot.Variant).MakeByRefType() },
                null
            );
            MethodInfo dictContainsKey = typeof(Godot.Collections.Dictionary).GetMethod(
                "ContainsKey",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(Godot.Variant) },
                null
            );
            PropertyInfo dictItemProp = typeof(Godot.Collections.Dictionary).GetProperty("Item", BindingFlags.Public | BindingFlags.Instance, null, typeof(Godot.Variant), new Type[] { typeof(Godot.Variant) }, null);
            MethodInfo dictGetItem = dictItemProp != null ? dictItemProp.GetGetMethod(true) : null;
            MethodInfo variantToColor = ResolveTestVariantExplicitConversion(typeof(Godot.Color));
            MethodInfo variantToBool = ResolveTestVariantExplicitConversion(typeof(bool));
            MethodInfo bridgeMethod = typeof(RichTextSineEnvBridge).GetMethod("ApplyEnvColorAndVisibility", BindingFlags.Public | BindingFlags.Static);

            Assert(sineTarget != null && shouldTransform != null && getEnvMethod != null && getEnvironmentMethod != null
                && setOffsetMethod != null && setColorMethod != null && setVisibleMethod != null
                && mathfSin != null && colorKeyField != null && visibleKeyField != null
                && dictTryGetValue != null && dictContainsKey != null && dictGetItem != null
                && variantToColor != null && variantToBool != null && bridgeMethod != null,
                "RichTextSine and GodotSharp CharFXTransform metadata resolved");

            try {
                // 1) Defaults, ApplyExternalValues compatibility, env override, local cfg override, BuildEffectiveSummary
                Environment.SetEnvironmentVariable("STS2_RICHTEXT_SINE_FAST_PATH", null);
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableRichTextSineFastPath, "ResetDefaults keeps EnableRichTextSineFastPath default ON");

                // Legacy 19-arg overload chains safely with true
                CompatConfig.ApplyExternalValues(
                    "Legacy19", true, true, true, true, true,
                    false, true, true, false, false, true, true,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableRichTextSineFastPath, "Legacy 19-arg ApplyExternalValues keeps RichTextSineFastPath ON");

                // 20-arg overload disables it cleanly when false
                CompatConfig.ApplyExternalValues(
                    "New20Off", true, true, true, true, true,
                    false, true, true, false, false, true, true, false,
                    false, false, false, false, false, false
                );
                Assert(!CompatConfig.EnableRichTextSineFastPath, "20-arg ApplyExternalValues disables RichTextSineFastPath when false");

                CompatConfig.ResetDefaults();
                Environment.SetEnvironmentVariable("STS2_RICHTEXT_SINE_FAST_PATH", "1");
                CompatConfig.ApplyExternalValues(
                    "EnvCheck", true, true, true, true, true,
                    false, true, true, false, false, true, true, false,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableRichTextSineFastPath, "Env STS2_RICHTEXT_SINE_FAST_PATH=1 enables RichTextSineFastPath");

                int applied, ignored;
                CompatConfig.ApplyConfigLines(new string[] { "EnableRichTextSineFastPath=false" }, out applied, out ignored);
                Assert(applied == 1 && ignored == 0 && !CompatConfig.EnableRichTextSineFastPath,
                    "Local cfg EnableRichTextSineFastPath=false overrides env");

                // When OFF, ArmDeferredInstall + TryCompleteDeferredInstall stays NotInstalled and never calls readyCheck/selfTest
                RichTextSineAdapter.ResetForTests();
                Harmony hOff = new Harmony("Sts2PerfCompatFix.Test.H1.Off");
                try {
                    PatchRegistry regOff = new PatchRegistry(hOff);
                    RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                    bool ranOff = RichTextSineAdapter.TryCompleteDeferredInstall(
                        regOff,
                        delegate { Assert(false, "OFF must not invoke readyCheck"); return true; },
                        null,
                        null,
                        delegate { Assert(false, "OFF must not invoke nativeSelfTestRunner"); return CreatePassingRichTextSineSelfTestResult(); },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    Assert(!ranOff && !RichTextSineAdapter.GetStatsSnapshot().Installed && RichTextSineAdapter.GetStatsSnapshot().StatusTag == "NotInstalled",
                        "Default/OFF keeps RichTextSine fast-path NotInstalled");
                    Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget), "OFF leaves RichTextSine._ProcessCustomFX unpatched");
                } finally {
                    hOff.UnpatchAll("Sts2PerfCompatFix.Test.H1.Off");
                }

                // 2) Real sts2.dll IL morphology check and mutation rejection (including aborting deferred install before self-test)
                string okReason;
                Assert(RichTextSineAdapter.VerifyRichTextSineMorphology(null, out okReason),
                    "Real RichTextSine._ProcessCustomFX IL morphology passes: " + okReason);

                Func<MethodBase, List<CodeInstruction>> badTruncatedIl = delegate(MethodBase mb) {
                    List<CodeInstruction> fake = new List<CodeInstruction>();
                    fake.Add(new CodeInstruction(OpCodes.Ldc_I4_1));
                    fake.Add(new CodeInstruction(OpCodes.Ret));
                    return fake;
                };
                string truncReason;
                Assert(!RichTextSineAdapter.VerifyRichTextSineMorphology(badTruncatedIl, out truncReason),
                    "Truncated RichTextSine IL must fail morphology check");

                Func<MethodBase, List<CodeInstruction>> badFieldIl = delegate(MethodBase mb) {
                    List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                    List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                    for (int i = 0; i < orig.Count; i++) cloned.Add(new CodeInstruction(orig[i]));
                    cloned[41].operand = visibleKeyField;
                    return cloned;
                };
                string badFieldReason;
                Assert(!RichTextSineAdapter.VerifyRichTextSineMorphology(badFieldIl, out badFieldReason),
                    "Altered colorKey field in same-length IL must fail morphology check");

                Func<MethodBase, List<CodeInstruction>> flippedBranchIl = delegate(MethodBase mb) {
                    List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                    List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                    for (int i = 0; i < orig.Count; i++) cloned.Add(new CodeInstruction(orig[i]));
                    cloned[44].opcode = OpCodes.Brtrue_S;
                    return cloned;
                };
                string flippedReason;
                Assert(!RichTextSineAdapter.VerifyRichTextSineMorphology(flippedBranchIl, out flippedReason),
                    "Flipped TryGetValue branch in same-length IL must fail morphology check");

                Func<MethodBase, List<CodeInstruction>> injectedEhIl = delegate(MethodBase mb) {
                    List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                    List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                    for (int i = 0; i < orig.Count; i++) cloned.Add(new CodeInstruction(orig[i]));
                    cloned[40].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
                    return cloned;
                };
                string ehReason;
                Assert(!RichTextSineAdapter.VerifyRichTextSineMorphology(injectedEhIl, out ehReason),
                    "Injected ExceptionBlock in RichTextSine IL must fail morphology check");

                Func<MethodBase, List<CodeInstruction>> extraPrologueLabelIl = delegate(MethodBase mb) {
                    List<CodeInstruction> orig = PatchProcessor.GetOriginalInstructions(mb);
                    List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
                    for (int i = 0; i < orig.Count; i++) cloned.Add(new CodeInstruction(orig[i]));
                    cloned[6].labels.Add(new System.Reflection.Emit.Label());
                    return cloned;
                };
                string extraLabelReason;
                Assert(!RichTextSineAdapter.VerifyRichTextSineMorphology(extraPrologueLabelIl, out extraLabelReason),
                    "Unexpected label on stripped Env instruction must fail morphology check");

                // Enable fast path cleanly in config for install/conflict/self-test verification
                CompatConfig.ApplyConfigLines(new string[] { "EnableRichTextSineFastPath=true", "EnableBasicDiagnostics=false" }, out applied, out ignored);
                Assert(applied == 2 && ignored == 0 && CompatConfig.EnableRichTextSineFastPath && !CompatConfig.EnableBasicDiagnostics,
                    "Local cfg enables RichTextSineFastPath with BasicDiagnostics=false");
                Assert(CompatConfig.BuildEffectiveSummary("Vulkan").IndexOf("RichTextSineFastPath=True", StringComparison.Ordinal) >= 0,
                    "Effective summary reports RichTextSineFastPath=True");

                // Calling TryCompleteDeferredInstall before ArmDeferredInstall returns false without invoking readyCheck
                RichTextSineAdapter.ResetForTests();
                Harmony hUnarmed = new Harmony("Sts2PerfCompatFix.Test.H1.Unarmed");
                try {
                    bool unarmedDone = RichTextSineAdapter.TryCompleteDeferredInstall(
                        new PatchRegistry(hUnarmed),
                        delegate { Assert(false, "Unarmed must not invoke readyCheck"); return true; },
                        null,
                        null,
                        null,
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    Assert(!unarmedDone && !RichTextSineAdapter.GetStatsSnapshot().Installed, "Unarmed TryCompleteDeferredInstall does nothing");
                } finally {
                    hUnarmed.UnpatchAll("Sts2PerfCompatFix.Test.H1.Unarmed");
                }

                // Morphology failure aborts cleanly BEFORE nativeSelfTestRunner and leaves target unpatched
                RichTextSineAdapter.ResetForTests();
                Harmony hBadMorph = new Harmony("Sts2PerfCompatFix.Test.H1.BadMorph");
                try {
                    RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                    bool morphDone = RichTextSineAdapter.TryCompleteDeferredInstall(
                        new PatchRegistry(hBadMorph),
                        delegate { return true; },
                        AlwaysFalsePatchChecker,
                        badFieldIl,
                        delegate { Assert(false, "Morphology failure must abort before nativeSelfTestRunner"); return CreatePassingRichTextSineSelfTestResult(); },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    RichTextSineStats morphStats = RichTextSineAdapter.GetStatsSnapshot();
                    Assert(morphDone && !morphStats.Installed && morphStats.StatusTag.StartsWith("Unsupported(", StringComparison.Ordinal)
                        && morphStats.NativeSelfTestState == "NotRun" && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                        "Morphology mismatch aborts before native self-test: " + morphStats.StatusTag);
                } finally {
                    hBadMorph.UnpatchAll("Sts2PerfCompatFix.Test.H1.BadMorph");
                }

                // 3) Post-mod-init external Harmony patch avoidance across all 11 conflict targets + real Harmony prefixes
                MethodBase[] conflictTargets = new MethodBase[] {
                    sineTarget, shouldTransform, getEnvMethod, getEnvironmentMethod, setColorMethod, setVisibleMethod,
                    dictTryGetValue, dictContainsKey, dictGetItem, variantToColor, variantToBool
                };
                string[] conflictTargetNames = new string[] {
                    "RichTextSine._ProcessCustomFX",
                    "AbstractMegaRichTextEffect.ShouldTransformText",
                    "CharFXTransform.get_Env",
                    "CharFXTransform.GetEnvironment",
                    "CharFXTransform.set_Color",
                    "CharFXTransform.set_Visible",
                    "Godot.Collections.Dictionary.TryGetValue",
                    "Godot.Collections.Dictionary.ContainsKey",
                    "Godot.Collections.Dictionary.get_Item",
                    "Godot.Variant.op_Explicit(Color)",
                    "Godot.Variant.op_Explicit(bool)"
                };

                for (int ci = 0; ci < conflictTargets.Length; ci++) {
                    MethodBase blocked = conflictTargets[ci];
                    RichTextSineAdapter.ResetForTests();
                    Harmony hExt = new Harmony("Sts2PerfCompatFix.Test.H1.Ext." + ci);
                    try {
                        PatchRegistry regExt = new PatchRegistry(hExt);
                        RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                        bool extCompleted = RichTextSineAdapter.TryCompleteDeferredInstall(
                            regExt,
                            delegate { return true; },
                            delegate(MethodBase m) { return m == blocked; },
                            null,
                            delegate { Assert(false, "Conflict check must abort BEFORE nativeSelfTestRunner"); return CreatePassingRichTextSineSelfTestResult(); },
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        RichTextSineStats extStats = RichTextSineAdapter.GetStatsSnapshot();
                        Assert(extCompleted && !extStats.Installed
                            && extStats.StatusTag.StartsWith("Skipped(", StringComparison.Ordinal)
                            && extStats.FailureReason == "ExternalPatch:" + conflictTargetNames[ci]
                            && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                            "External patch on " + conflictTargetNames[ci] + " skips cleanly before self-test: " + extStats.StatusTag);

                        int postSkipReadyCalls = 0;
                        bool repeatAfterSkip = RichTextSineAdapter.TryCompleteDeferredInstall(
                            regExt,
                            delegate { postSkipReadyCalls++; return true; },
                            AlwaysFalsePatchChecker,
                            null,
                            null,
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        Assert(!repeatAfterSkip && postSkipReadyCalls == 0,
                            "After conflict skip, subsequent frames short-circuit without calling readyCheck");
                    } finally {
                        hExt.UnpatchAll("Sts2PerfCompatFix.Test.H1.Ext." + ci);
                    }
                }

                MethodBase[] realConflictMethods = new MethodBase[] {
                    sineTarget,
                    getEnvMethod,
                    dictTryGetValue,
                    dictContainsKey,
                    dictGetItem
                };
                string[] realConflictNames = new string[] {
                    "RichTextSine._ProcessCustomFX",
                    "CharFXTransform.get_Env",
                    "Godot.Collections.Dictionary.TryGetValue",
                    "Godot.Collections.Dictionary.ContainsKey",
                    "Godot.Collections.Dictionary.get_Item"
                };
                MethodInfo prefixMethod = typeof(Program).GetMethod("DummyRichTextSinePrefix", BindingFlags.Public | BindingFlags.Static);
                for (int ri = 0; ri < realConflictMethods.Length; ri++) {
                    MethodBase realBlocked = realConflictMethods[ri];
                    Harmony conflictHarmony = new Harmony("Sts2PerfCompatFix.Test.H1.RealExt." + ri);
                    Harmony hRealExtSkip = new Harmony("Sts2PerfCompatFix.Test.H1.RealExtSkip." + ri);
                    try {
                        conflictHarmony.Patch(realBlocked, new HarmonyMethod(prefixMethod), null, null, null);
                        RichTextSineAdapter.ResetForTests();
                        PatchRegistry regSkip = new PatchRegistry(hRealExtSkip);
                        RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                        bool realSkipped = RichTextSineAdapter.TryCompleteDeferredInstall(
                            regSkip,
                            delegate { return true; },
                            null,
                            null,
                            delegate { Assert(false, "Real conflict on " + realConflictNames[ri] + " must abort before self-test"); return CreatePassingRichTextSineSelfTestResult(); },
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        RichTextSineStats skipStats = RichTextSineAdapter.GetStatsSnapshot();
                        HarmonyLib.Patches sinePatches = Harmony.GetPatchInfo(sineTarget);
                        bool ownPatchAbsent = sinePatches == null
                            || (!sinePatches.Owners.Contains("Sts2PerfCompatFix.Test.H1.RealExtSkip." + ri)
                                && sinePatches.Transpilers.Count == 0);
                        bool otherTargetClean = realBlocked == sineTarget || !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget);
                        Assert(realSkipped && !skipStats.Installed
                            && skipStats.StatusTag.StartsWith("Skipped(", StringComparison.Ordinal)
                            && skipStats.FailureReason == "ExternalPatch:" + realConflictNames[ri]
                            && ownPatchAbsent
                            && otherTargetClean,
                            "Real Harmony prefix on " + realConflictNames[ri] + " skips cleanly: " + skipStats.StatusTag);
                    } finally {
                        conflictHarmony.UnpatchAll("Sts2PerfCompatFix.Test.H1.RealExt." + ri);
                        hRealExtSkip.UnpatchAll("Sts2PerfCompatFix.Test.H1.RealExtSkip." + ri);
                    }
                }

                // 4) Strict pre-install native self-test enforcement (even when BasicDiagnostics=false) + deferred gate + one-shot short-circuit
                // 4a: Self-test claims Passed=true, but one case took ManagedFallback -> MUST reject & NEVER install transpiler
                RichTextSineAdapter.ResetForTests();
                Harmony hSelfTestFallback = new Harmony("Sts2PerfCompatFix.Test.H1.SelfTestFallback");
                try {
                    PatchRegistry regFb = new PatchRegistry(hSelfTestFallback);
                    RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                    bool stFbDone = RichTextSineAdapter.TryCompleteDeferredInstall(
                        regFb,
                        delegate { return true; },
                        null,
                        null,
                        delegate {
                            RichTextSineSelfTestResult forged = CreatePassingRichTextSineSelfTestResult();
                            forged.ColorOutcome = RichTextSinePathOutcome.ManagedFallback;
                            return forged;
                        },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    RichTextSineStats stFbStats = RichTextSineAdapter.GetStatsSnapshot();
                    Assert(stFbDone && !stFbStats.Installed
                        && stFbStats.NativeSelfTestState.StartsWith("Failed(", StringComparison.Ordinal)
                        && RichTextSineEnvBridge.IsDegraded
                        && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                        "Self-test ManagedFallback with EnableBasicDiagnostics=false must reject BEFORE Harmony install: " + stFbStats.NativeSelfTestState);

                    int repeatReadyCalls = 0;
                    bool stFbRepeat = RichTextSineAdapter.TryCompleteDeferredInstall(
                        regFb,
                        delegate { repeatReadyCalls++; return true; },
                        null,
                        null,
                        delegate { return CreatePassingRichTextSineSelfTestResult(); },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    Assert(!stFbRepeat && repeatReadyCalls == 0,
                        "After self-test rejection, subsequent frames short-circuit without polling readyCheck");
                } finally {
                    hSelfTestFallback.UnpatchAll("Sts2PerfCompatFix.Test.H1.SelfTestFallback");
                }

                // 4b: Self-test returns Passed=false -> MUST reject & NEVER install transpiler
                RichTextSineAdapter.ResetForTests();
                Harmony hSelfTestParityFail = new Harmony("Sts2PerfCompatFix.Test.H1.SelfTestParityFail");
                try {
                    PatchRegistry regPf = new PatchRegistry(hSelfTestParityFail);
                    RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                    bool stPfDone = RichTextSineAdapter.TryCompleteDeferredInstall(
                        regPf,
                        delegate { return true; },
                        null,
                        null,
                        delegate {
                            RichTextSineSelfTestResult failed = CreatePassingRichTextSineSelfTestResult();
                            failed.Passed = false;
                            failed.FailureDetail = "SyntheticParityMismatch";
                            return failed;
                        },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    RichTextSineStats stPfStats = RichTextSineAdapter.GetStatsSnapshot();
                    Assert(stPfDone && !stPfStats.Installed
                        && stPfStats.NativeSelfTestState.StartsWith("Failed(", StringComparison.Ordinal)
                        && RichTextSineEnvBridge.IsDegraded
                        && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                        "Self-test parity failure rejects BEFORE Harmony install: " + stPfStats.NativeSelfTestState);
                } finally {
                    hSelfTestParityFail.UnpatchAll("Sts2PerfCompatFix.Test.H1.SelfTestParityFail");
                }

                // 4c: Deferred gate holds while readyCheck=false, runs self-test BEFORE install once readyCheck=true (with BasicDiagnostics=false),
                // installs real Harmony transpiler, then short-circuits readyCheck forever
                RichTextSineAdapter.ResetForTests();
                Harmony hRealOn = new Harmony("Sts2PerfCompatFix.Test.H1.RealOn");
                try {
                    PatchRegistry regOn = new PatchRegistry(hRealOn);
                    RichTextSineAdapter.ArmDeferredInstall(delegate(string s) { });
                    Assert(RichTextSineAdapter.GetStatsSnapshot().StatusTag == "PendingPostModInit",
                        "ArmDeferredInstall puts adapter in PendingPostModInit state");

                    bool readyNow = false;
                    int readyCheckCalls = 0;
                    int selfTestCalls = 0;
                    Func<bool> gatedReady = delegate { readyCheckCalls++; return readyNow; };
                    Func<RichTextSineSelfTestResult> verifiedPreInstallRunner = delegate {
                        selfTestCalls++;
                        Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                            "Self-test MUST execute BEFORE RichTextSine._ProcessCustomFX is Harmony-patched");
                        return CreatePassingRichTextSineSelfTestResult();
                    };

                    // Poll twice before mod init completes
                    Assert(!RichTextSineAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, verifiedPreInstallRunner, delegate(string s) { }, delegate(string w) { })
                        && !RichTextSineAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, verifiedPreInstallRunner, delegate(string s) { }, delegate(string w) { }),
                        "While post-mod-init readyCheck is false, TryCompleteDeferredInstall returns false");
                    Assert(readyCheckCalls == 2 && selfTestCalls == 0
                        && !RichTextSineAdapter.GetStatsSnapshot().Installed
                        && RichTextSineAdapter.GetStatsSnapshot().StatusTag == "PendingPostModInit"
                        && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                        "No self-test or Harmony patch occurs while mod init is still pending");

                    // Now mod init completes
                    readyNow = true;
                    bool installedNow = RichTextSineAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, verifiedPreInstallRunner, delegate(string s) { }, delegate(string w) { });
                    RichTextSineStats onStats = RichTextSineAdapter.GetStatsSnapshot();
                    Assert(installedNow && readyCheckCalls == 3 && selfTestCalls == 1
                        && onStats.Installed && onStats.StatusTag == "Active(Patched)"
                        && onStats.NativeSelfTestState == "Pass" && onStats.TranspilerApplyCount == 1,
                        "Real deferred RichTextSine install succeeded after passing self-test with diag=false: status=" + onStats.StatusTag + ", selfTest=" + onStats.NativeSelfTestState);
                    Assert(CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(sineTarget),
                        "RichTextSine._ProcessCustomFX carries our transpiler patch");

                    // Subsequent frame ticks short-circuit BEFORE readyCheck or Engine.GetMainLoop()
                    bool repeat1 = RichTextSineAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, verifiedPreInstallRunner, delegate(string s) { }, delegate(string w) { });
                    bool repeat2 = RichTextSineAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, verifiedPreInstallRunner, delegate(string s) { }, delegate(string w) { });
                    Assert(!repeat1 && !repeat2 && readyCheckCalls == 3 && selfTestCalls == 1,
                        "Completed adapter short-circuits subsequent frame calls with zero readyCheck calls (calls=" + readyCheckCalls + ")");

                    MethodInfo transpilerMethod = typeof(RichTextSineAdapter).GetMethod("RichTextSineTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
                    List<CodeInstruction> origIl = PatchProcessor.GetOriginalInstructions(sineTarget);
                    List<CodeInstruction> rewrittenIl = new List<CodeInstruction>((IEnumerable<CodeInstruction>)transpilerMethod.Invoke(null, new object[] { origIl }));
                    Assert(rewrittenIl.Count == 41, "Expected 41 rewritten IL instructions, got " + rewrittenIl.Count);

                    int getEnvCalls = 0;
                    int tryGetCalls = 0;
                    int containsKeyCalls = 0;
                    int getItemCalls = 0;
                    int bridgeCalls = 0;
                    int shouldTransformCalls = 0;
                    int sinCalls = 0;
                    int setOffsetCalls = 0;
                    for (int ri = 0; ri < rewrittenIl.Count; ri++) {
                        MethodInfo mi = rewrittenIl[ri].operand as MethodInfo;
                        if (mi == null) continue;
                        if (IlGuardHelper.MethodEquals(mi, getEnvMethod)) getEnvCalls++;
                        if (IlGuardHelper.MethodEquals(mi, dictTryGetValue)) tryGetCalls++;
                        if (IlGuardHelper.MethodEquals(mi, dictContainsKey)) containsKeyCalls++;
                        if (IlGuardHelper.MethodEquals(mi, dictGetItem)) getItemCalls++;
                        if (IlGuardHelper.MethodEquals(mi, bridgeMethod)) bridgeCalls++;
                        if (IlGuardHelper.MethodEquals(mi, shouldTransform)) shouldTransformCalls++;
                        if (IlGuardHelper.MethodEquals(mi, mathfSin)) sinCalls++;
                        if (IlGuardHelper.MethodEquals(mi, setOffsetMethod)) setOffsetCalls++;
                    }
                    Assert(getEnvCalls == 0 && tryGetCalls == 0 && containsKeyCalls == 0 && getItemCalls == 0,
                        "Transpiled IL removed all charFx.Env / Dictionary wrapper lookups");
                    Assert(bridgeCalls == 1 && shouldTransformCalls == 1 && sinCalls == 1 && setOffsetCalls == 1,
                        "Transpiled IL keeps wave math intact and emits single bridge call");
                    Assert(IlGuardHelper.IsBranchTo(rewrittenIl, 2, OpCodes.Brtrue_S, OpCodes.Brtrue, 5)
                        && rewrittenIl[5].opcode == OpCodes.Ldarg_1
                        && IlGuardHelper.IsCallTo(rewrittenIl[6], OpCodes.Callvirt, typeof(Godot.CharFXTransform).GetProperty("ElapsedTime", BindingFlags.Public | BindingFlags.Instance).GetGetMethod(true)),
                        "Brtrue target retargeted cleanly from charFx.Env prologue onto wave calculation entry");
                } finally {
                    hRealOn.UnpatchAll("Sts2PerfCompatFix.Test.H1.RealOn");
                    RichTextSineAdapter.ResetForTests();
                }

                // 5) Bridge semantic equivalence, outcome reporting, empty skip, degraded/off-thread fallback & counter gating
                CompatConfig.ApplyConfigLines(new string[] { "EnableBasicDiagnostics=false" }, out applied, out ignored);
                RichTextSineEnvBridge.ResetForTests();

                bool offColorCalled = false;
                bool offVisibleValue = false;
                int offProbeReads = 0;
                RichTextSinePathOutcome offOutcome = RichTextSineEnvBridge.ApplyEnvFromProvider(
                    0,
                    delegate { offProbeReads++; return false; },
                    delegate { return Godot.Colors.Black; },
                    delegate { offProbeReads++; return false; },
                    delegate { return false; },
                    delegate(Godot.Color c) { offColorCalled = true; },
                    delegate(bool v) { offVisibleValue = v; },
                    delegate { throw new Exception("Unexpected fallback when healthy"); }
                );
                Assert(offOutcome == RichTextSinePathOutcome.FastEmpty
                    && !offColorCalled && offVisibleValue && offProbeReads == 0,
                    "Empty env skips dictionary key probes, reports FastEmpty, and defaults Visible=true with diagnostics OFF");
                long tc0, emp0, non0, fb0;
                RichTextSineEnvBridge.ReadCounters(out tc0, out emp0, out non0, out fb0);
                Assert(tc0 == 0 && emp0 == 0 && non0 == 0 && fb0 == 0,
                    "Diagnostics OFF incurs zero RichTextSine bridge counter updates");

                // Enable BasicDiagnostics=true to verify exact counter accounting + all non-empty/fallback cases
                CompatConfig.ApplyConfigLines(new string[] { "EnableBasicDiagnostics=true" }, out applied, out ignored);
                RichTextSineEnvBridge.ResetForTests();

                // Case A: Empty dictionary
                int caseAProbes = 0;
                bool caseAVisible = false;
                bool caseAColorSet = false;
                RichTextSinePathOutcome caseAOut = RichTextSineEnvBridge.ApplyEnvFromProvider(
                    0,
                    delegate { caseAProbes++; return true; },
                    delegate { return Godot.Colors.Red; },
                    delegate { caseAProbes++; return true; },
                    delegate { return false; },
                    delegate(Godot.Color c) { caseAColorSet = true; },
                    delegate(bool v) { caseAVisible = v; },
                    delegate { throw new Exception("Unexpected fallback in Case A"); }
                );
                Assert(caseAOut == RichTextSinePathOutcome.FastEmpty && caseAProbes == 0 && !caseAColorSet && caseAVisible,
                    "Case A: count==0 skips lookups, sets Visible=true, returns FastEmpty");

                // Case B: Color present, visible absent -> color applied + Visible=true
                Godot.Color caseBColor = Godot.Colors.Black;
                bool caseBVisible = false;
                RichTextSinePathOutcome caseBOut = RichTextSineEnvBridge.ApplyEnvFromProvider(
                    1,
                    delegate { return true; },
                    delegate { return Godot.Colors.Red; },
                    delegate { return false; },
                    delegate { throw new Exception("Should not read visible when absent"); },
                    delegate(Godot.Color c) { caseBColor = c; },
                    delegate(bool v) { caseBVisible = v; },
                    delegate { throw new Exception("Unexpected fallback in Case B"); }
                );
                Assert(caseBOut == RichTextSinePathOutcome.FastNonEmpty && caseBColor == Godot.Colors.Red && caseBVisible,
                    "Case B: color applied, missing visible defaults true, returns FastNonEmpty");

                // Case C: Color present + visible=false
                Godot.Color caseCColor = Godot.Colors.Black;
                bool caseCVisible = true;
                RichTextSinePathOutcome caseCOut = RichTextSineEnvBridge.ApplyEnvFromProvider(
                    2,
                    delegate { return true; },
                    delegate { return Godot.Colors.Lime; },
                    delegate { return true; },
                    delegate { return false; },
                    delegate(Godot.Color c) { caseCColor = c; },
                    delegate(bool v) { caseCVisible = v; },
                    delegate { throw new Exception("Unexpected fallback in Case C"); }
                );
                Assert(caseCOut == RichTextSinePathOutcome.FastNonEmpty && caseCColor == Godot.Colors.Lime && !caseCVisible,
                    "Case C: color applied, explicit visible=false honored, returns FastNonEmpty");

                // Case D: Color absent + visible=true
                bool caseDColorSet = false;
                bool caseDVisible = false;
                RichTextSinePathOutcome caseDOut = RichTextSineEnvBridge.ApplyEnvFromProvider(
                    1,
                    delegate { return false; },
                    delegate { throw new Exception("Should not read color when absent"); },
                    delegate { return true; },
                    delegate { return true; },
                    delegate(Godot.Color c) { caseDColorSet = true; },
                    delegate(bool v) { caseDVisible = v; },
                    delegate { throw new Exception("Unexpected fallback in Case D"); }
                );
                Assert(caseDOut == RichTextSinePathOutcome.FastNonEmpty && !caseDColorSet && caseDVisible,
                    "Case D: missing color preserves original Color, honors visible=true, returns FastNonEmpty");

                // Case E: Degraded fallback invokes managedFallback and increments fallback counter
                RichTextSineEnvBridge.MarkDegraded("UnitTestDegrade");
                int fallbackInvoked = 0;
                RichTextSinePathOutcome caseEOut = RichTextSineEnvBridge.ApplyEnvFromProvider(
                    0,
                    delegate { throw new Exception("Degraded must skip fast path"); },
                    delegate { return Godot.Colors.Black; },
                    delegate { return false; },
                    delegate { return true; },
                    delegate(Godot.Color c) { },
                    delegate(bool v) { throw new Exception("Degraded must skip fast path"); },
                    delegate { fallbackInvoked++; }
                );
                Assert(caseEOut == RichTextSinePathOutcome.ManagedFallback && fallbackInvoked == 1,
                    "Case E: degraded state routes through managedFallback and returns ManagedFallback");
                long tcMid, empMid, nonMid, fbMid;
                RichTextSineEnvBridge.ReadCounters(out tcMid, out empMid, out nonMid, out fbMid);
                Assert(tcMid == 5 && empMid == 1 && nonMid == 3 && fbMid == 1,
                    "Exact counter accounting for Case A..E (tot=" + tcMid + ",emp=" + empMid + ",non=" + nonMid + ",fb=" + fbMid + ")");

                // Case F: Off-thread invocation falls back safely even when not degraded
                RichTextSineEnvBridge.ResetForTests();
                long tcBeforeOff, empBeforeOff, nonBeforeOff, fbBeforeOff;
                RichTextSineEnvBridge.ReadCounters(out tcBeforeOff, out empBeforeOff, out nonBeforeOff, out fbBeforeOff);
                int workerFallbackCount = 0;
                RichTextSinePathOutcome workerOut = RichTextSinePathOutcome.None;
                Exception workerEx = null;
                Thread bg = new Thread(delegate() {
                    try {
                        workerOut = RichTextSineEnvBridge.ApplyEnvFromProvider(
                            0,
                            delegate { throw new Exception("Worker thread must not hit fast path"); },
                            delegate { return Godot.Colors.Black; },
                            delegate { return false; },
                            delegate { return true; },
                            delegate(Godot.Color c) { },
                            delegate(bool v) { },
                            delegate { Interlocked.Increment(ref workerFallbackCount); }
                        );
                    } catch (Exception ex) {
                        workerEx = ex;
                    }
                });
                bg.Start();
                bg.Join();
                Assert(workerEx == null && workerFallbackCount == 1 && workerOut == RichTextSinePathOutcome.ManagedFallback,
                    "Case F: off-thread call falls back safely and returns ManagedFallback");

                // Null CharFXTransform throws NullReferenceException identically to vanilla
                bool threwNre = false;
                try {
                    RichTextSineEnvBridge.ApplyEnvColorAndVisibility(null);
                } catch (NullReferenceException) {
                    threwNre = true;
                }
                Assert(threwNre, "Null CharFXTransform preserves vanilla NullReferenceException");

                // 6) Exact 0-byte per-frame entry allocation gates (100,000 calls each) across OFF, Pending, Installed, Skipped
                Func<bool> allocFalseReady = delegate { return false; };
                Func<bool> allocTrueReady = delegate { return true; };
                Func<RichTextSineSelfTestResult> allocPassRunner = CreatePassingRichTextSineSelfTestResult;
                Func<RichTextSineSelfTestResult> allocFallbackRunner = delegate {
                    RichTextSineSelfTestResult forged = CreatePassingRichTextSineSelfTestResult();
                    forged.HexVisOutcome = RichTextSinePathOutcome.ManagedFallback;
                    return forged;
                };
                Action<string> allocNoopLog = delegate(string s) { };

                // 6a) Explicit OFF (public entry)
                Environment.SetEnvironmentVariable("STS2_RICHTEXT_SINE_FAST_PATH", null);
                CompatConfig.ResetDefaults();
                CompatConfig.ApplyConfigLines(new string[] { "EnableRichTextSineFastPath=false", "EnableBasicDiagnostics=false" }, out applied, out ignored);
                Assert(applied == 2 && ignored == 0 && !CompatConfig.EnableRichTextSineFastPath, "Config disabled for H1 OFF allocation probe");
                RichTextSineAdapter.ResetForTests();
                Harmony hAllocOff = new Harmony("Sts2PerfCompatFix.Test.H1.AllocOff");
                long offBytes1, offBytes2;
                try {
                    PatchRegistry regAllocOff = new PatchRegistry(hAllocOff);
                    RichTextSineAdapter.ArmDeferredInstall(allocNoopLog);
                    MeasureTryCompleteDeferredInstall100k(regAllocOff, false, null, null, allocNoopLog, out offBytes1, out offBytes2);
                } finally {
                    hAllocOff.UnpatchAll("Sts2PerfCompatFix.Test.H1.AllocOff");
                }
                Assert(offBytes2 == 0 && offBytes1 < 256,
                    "Default OFF TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + offBytes1 + ", p2=" + offBytes2 + ")");

                // Enable fast-path for Pending / Installed / Skipped probes
                CompatConfig.ApplyConfigLines(new string[] { "EnableRichTextSineFastPath=true", "EnableBasicDiagnostics=false" }, out applied, out ignored);
                Assert(applied == 2 && ignored == 0 && CompatConfig.EnableRichTextSineFastPath, "Config enabled for H1 allocation probes");

                // 6b) Pending post-mod-init (internal entry with injected non-allocating readyCheck)
                RichTextSineAdapter.ResetForTests();
                Harmony hAllocPend = new Harmony("Sts2PerfCompatFix.Test.H1.AllocPend");
                long pendBytes1, pendBytes2;
                try {
                    PatchRegistry regAllocPend = new PatchRegistry(hAllocPend);
                    RichTextSineAdapter.ArmDeferredInstall(allocNoopLog);
                    MeasureTryCompleteDeferredInstall100k(regAllocPend, true, allocFalseReady, allocPassRunner, allocNoopLog, out pendBytes1, out pendBytes2);
                } finally {
                    hAllocPend.UnpatchAll("Sts2PerfCompatFix.Test.H1.AllocPend");
                }
                Assert(pendBytes2 == 0 && pendBytes1 < 256,
                    "Pending TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + pendBytes1 + ", p2=" + pendBytes2 + ")");

                // 6c) Installed / steady-state (public entry after one-shot patch succeeds)
                RichTextSineAdapter.ResetForTests();
                Harmony hAllocOn = new Harmony("Sts2PerfCompatFix.Test.H1.AllocOn");
                long installedBytes1, installedBytes2;
                try {
                    PatchRegistry regAllocOn = new PatchRegistry(hAllocOn);
                    RichTextSineAdapter.ArmDeferredInstall(allocNoopLog);
                    bool didInstall = RichTextSineAdapter.TryCompleteDeferredInstall(regAllocOn, allocTrueReady, null, null, allocPassRunner, allocNoopLog, allocNoopLog);
                    Assert(didInstall && RichTextSineAdapter.GetStatsSnapshot().Installed, "H1 alloc probe installed cleanly before steady-state measurement");
                    MeasureTryCompleteDeferredInstall100k(regAllocOn, false, null, null, allocNoopLog, out installedBytes1, out installedBytes2);
                } finally {
                    hAllocOn.UnpatchAll("Sts2PerfCompatFix.Test.H1.AllocOn");
                    RichTextSineAdapter.ResetForTests();
                }
                Assert(installedBytes2 == 0 && installedBytes1 < 256,
                    "Installed steady-state TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + installedBytes1 + ", p2=" + installedBytes2 + ")");

                // 6d) Completed via self-test skip (public entry after one-shot skip)
                RichTextSineAdapter.ResetForTests();
                Harmony hAllocSkip = new Harmony("Sts2PerfCompatFix.Test.H1.AllocSkip");
                long skippedBytes1, skippedBytes2;
                try {
                    PatchRegistry regAllocSkip = new PatchRegistry(hAllocSkip);
                    RichTextSineAdapter.ArmDeferredInstall(allocNoopLog);
                    bool didSkip = RichTextSineAdapter.TryCompleteDeferredInstall(regAllocSkip, allocTrueReady, null, null, allocFallbackRunner, allocNoopLog, allocNoopLog);
                    Assert(didSkip && !RichTextSineAdapter.GetStatsSnapshot().Installed, "H1 alloc probe skipped cleanly before steady-state measurement");
                    MeasureTryCompleteDeferredInstall100k(regAllocSkip, false, null, null, allocNoopLog, out skippedBytes1, out skippedBytes2);
                } finally {
                    hAllocSkip.UnpatchAll("Sts2PerfCompatFix.Test.H1.AllocSkip");
                    RichTextSineAdapter.ResetForTests();
                }
                Assert(skippedBytes2 == 0 && skippedBytes1 < 256,
                    "Skipped steady-state TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + skippedBytes1 + ", p2=" + skippedBytes2 + ")");

                Console.WriteLine("[INFO] H1_TryCompleteDeferredInstall_100k_Alloc: defaultOff={0}/{1}B pending={2}/{3}B installed={4}/{5}B skipped={6}/{7}B",
                    offBytes1, offBytes2, pendBytes1, pendBytes2, installedBytes1, installedBytes2, skippedBytes1, skippedBytes2);
            } finally {
                Environment.SetEnvironmentVariable("STS2_RICHTEXT_SINE_FAST_PATH", oldEnv);
                Diagnostics.MainThreadId = oldMainTid;
                RichTextSineAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int FakeVariantSlotIndex(Godot.Variant item) {
            return item.VariantType == Godot.Variant.Type.Nil ? 77 : -77;
        }

        private static SpirePokerSilhouetteSelfTestResult CreatePassingSpirePokerSilhouetteSelfTestResult() {
            return new SpirePokerSilhouetteSelfTestResult {
                Passed = true,
                MethodStringNamesReadyOk = true,
                NestedCallParityOk = true,
                DirectIndexCallOk = true,
                FallbackPreservesVariantOk = true,
                FailureDetail = null
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void MeasureSilhouetteTryCompleteDeferredInstall100k(
            PatchRegistry reg,
            bool useInternal,
            Func<bool> readyCheck,
            Func<SpirePokerSilhouetteSelfTestResult> selfTestRunner,
            Action<string> noopLog,
            out long pass1Bytes,
            out long pass2Bytes
        ) {
            const int warmIters = 2000;
            const int measureIters = 100000;
            for (int w = 0; w < warmIters; w++) {
                bool res = useInternal
                    ? SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(reg, readyCheck, null, null, selfTestRunner, noopLog, noopLog)
                    : SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(reg);
                if (res) Assert(false, "Silhouette alloc warmup returned unexpected true");
            }
            GC.GetAllocatedBytesForCurrentThread();
            long b0 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measureIters; i++) {
                bool res = useInternal
                    ? SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(reg, readyCheck, null, null, selfTestRunner, noopLog, noopLog)
                    : SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(reg);
                if (res) Assert(false, "Silhouette alloc pass1 returned unexpected true");
            }
            pass1Bytes = GC.GetAllocatedBytesForCurrentThread() - b0;
            long b1 = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < measureIters; i++) {
                bool res = useInternal
                    ? SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(reg, readyCheck, null, null, selfTestRunner, noopLog, noopLog)
                    : SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(reg);
                if (res) Assert(false, "Silhouette alloc pass2 returned unexpected true");
            }
            pass2Bytes = GC.GetAllocatedBytesForCurrentThread() - b1;
        }

        private static void TestH2SpirePokerSilhouetteMaskFastPath() {
            string spDll = RequireWorkshopSample("H2.SpirePoker", @"3820170031\SpirePoker.dll");
            string oldEnv = Environment.GetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH");
            int oldMainTid = Diagnostics.MainThreadId;
            Diagnostics.MainThreadId = Thread.CurrentThread.ManagedThreadId;
            Assembly spAsm = Assembly.LoadFrom(spDll);

            Type silType = spAsm.GetType("SpirePoker.Ui.SilhouetteMask", false);
            Type slotsType = spAsm.GetType("SpirePoker.Ui.SilhouetteMask+Slots", false);
            Assert(silType != null && slotsType != null, "Resolved SilhouetteMask and Slots types from real SpirePoker.dll");

            MethodInfo applySlots = silType.GetMethod("ApplySlots", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { slotsType, typeof(Godot.Node2D), typeof(uint) }, null);
            MethodInfo slotIndex = silType.GetMethod("SlotIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(Godot.Variant) }, null);
            MethodInfo asGodotObject = SpirePokerSilhouetteMaskAdapter.FindZeroArgNonGenericVariantMethod("AsGodotObject");
            MethodInfo stringNameImplicit = SpirePokerSilhouetteMaskAdapter.FindStringNameImplicitFromString();
            MethodInfo arrayEmptyDef = SpirePokerSilhouetteMaskAdapter.FindArrayEmptyGenericDefinition();
            MethodInfo callArray = typeof(Godot.GodotObject).GetMethod("Call", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(Godot.StringName), typeof(Godot.Variant[]) }, null);
            MethodInfo callSpan = SpirePokerSilhouetteMaskAdapter.FindGodotObjectCallReadOnlySpanMethod();
            MethodInfo asInt32 = SpirePokerSilhouetteMaskAdapter.FindZeroArgNonGenericVariantMethod("AsInt32");
            MethodInfo asInt64 = SpirePokerSilhouetteMaskAdapter.FindZeroArgNonGenericVariantMethod("AsInt64");
            MethodInfo godotObjDispose = typeof(Godot.GodotObject).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            MethodInfo variantDispose = typeof(Godot.Variant).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

            Assert(applySlots != null && slotIndex != null && asGodotObject != null
                && stringNameImplicit != null && arrayEmptyDef != null && callArray != null && callSpan != null
                && asInt32 != null && asInt64 != null && godotObjDispose != null && variantDispose != null,
                "Resolved all SilhouetteMask.SlotIndex and GodotSharp conflict/guard targets");

            try {
                // 1) Defaults, 20-arg vs 21-arg ApplyExternalValues, env var, local cfg, OFF short-circuit
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", null);
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableSpirePokerSilhouetteMaskFastPath, "ResetDefaults keeps EnableSpirePokerSilhouetteMaskFastPath default ON");

                CompatConfig.ApplyExternalValues(
                    "Legacy20", true, true, true, true, true,
                    false, true, true, false, false, true, true, false,
                    false, false, false, false, false, false
                );
                Assert(!CompatConfig.EnableSpirePokerSilhouetteMaskFastPath, "Legacy 20-arg ApplyExternalValues leaves SilhouetteMask fast-path OFF");

                CompatConfig.ApplyExternalValues(
                    "New21", true, true, true, true, true,
                    false, true, true, false, false, true, true, false, true,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableSpirePokerSilhouetteMaskFastPath, "21-arg ApplyExternalValues enables SilhouetteMask fast-path");

                CompatConfig.ResetDefaults();
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", "1");
                CompatConfig.ApplyExternalValues(
                    "EnvCheck", true, true, true, true, true,
                    false, true, true, false, false, true, true, false,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableSpirePokerSilhouetteMaskFastPath, "Env STS2_SPIREPOKER_SILHOUETTE_FAST_PATH=1 enables SilhouetteMask fast-path");

                int applied, ignored;
                CompatConfig.ApplyConfigLines(new string[] { "EnableSpirePokerSilhouetteMaskFastPath=false" }, out applied, out ignored);
                Assert(applied == 1 && ignored == 0 && !CompatConfig.EnableSpirePokerSilhouetteMaskFastPath,
                    "Local cfg EnableSpirePokerSilhouetteMaskFastPath=false overrides env");

                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hOff = new Harmony("Sts2PerfCompatFix.Test.H2.Off");
                try {
                    PatchRegistry regOff = new PatchRegistry(hOff);
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, delegate(string s) { });
                    bool ranOff = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                        regOff,
                        delegate { Assert(false, "OFF must not invoke readyCheck"); return true; },
                        null,
                        null,
                        delegate { Assert(false, "OFF must not invoke selfTestRunner"); return CreatePassingSpirePokerSilhouetteSelfTestResult(); },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    Assert(!ranOff && !SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().Installed
                        && SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().StatusTag == "Disabled(LocalOverrideOff)"
                        && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex)
                        && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(applySlots),
                        "OFF keeps SilhouetteMask.SlotIndex fast-path NotInstalled and leaves SlotIndex and ApplySlots unpatched");
                } finally {
                    hOff.UnpatchAll("Sts2PerfCompatFix.Test.H2.Off");
                }

                // 2) Exact 48-instruction SlotIndex IL verification & tight same-length / structural negative mutations
                string morphOk;
                Assert(SpirePokerSilhouetteMaskAdapter.VerifySlotIndexMorphology(spAsm, null, out morphOk),
                    "Real SpirePoker.Ui.SilhouetteMask.SlotIndex exact 48-instruction IL passes: " + (morphOk ?? "ok"));

                MethodInfo arrayEmptyString = arrayEmptyDef.MakeGenericMethod(typeof(string));
                Func<MethodBase, List<CodeInstruction>>[] badReaders = new Func<MethodBase, List<CodeInstruction>>[] {
                    // 0: Truncated body
                    delegate(MethodBase mb) {
                        return new List<CodeInstruction> { new CodeInstruction(OpCodes.Ret) };
                    },
                    // 1: Same-length string literal mutation on get_data
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[6].operand = "get_other";
                        return cloned;
                    },
                    // 2: Same-length string literal swap get_index -> get_data
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[15].operand = "get_data";
                        return cloned;
                    },
                    // 3: Wrong generic instantiation Array.Empty<string>() instead of Array.Empty<Variant>()
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[8].operand = arrayEmptyString;
                        return cloned;
                    },
                    // 4: Replace Variant.AsInt32() with Variant.AsInt64()
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[21].operand = asInt64;
                        return cloned;
                    },
                    // 5: Change return local index il[46] ldloc.s 5 -> ldloc.0
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[46] = new CodeInstruction(OpCodes.Ldloc_0) { labels = new List<Label>(cloned[46].labels), blocks = new List<ExceptionBlock>(cloned[46].blocks) };
                        return cloned;
                    },
                    // 6: Alter leave.s branch target from il[46] to il[47]
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        ILGenerator tmpGen = new DynamicMethod("h2_lbl_tmp", typeof(void), Type.EmptyTypes).GetILGenerator();
                        Label alt = tmpGen.DefineLabel();
                        while (cloned[46].labels != null && cloned[46].labels.Contains(alt)) {
                            alt = tmpGen.DefineLabel();
                        }
                        cloned[47].labels.Add(alt);
                        cloned[23].operand = alt;
                        return cloned;
                    },
                    // 7: Remove BeginFinallyBlock marker on il[42]
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[42].blocks.Clear();
                        return cloned;
                    },
                    // 8: Mutate constrained. Variant -> constrained. object on il[43]
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[43].operand = typeof(object);
                        return cloned;
                    },
                    // 9: Add extra BeginCatchBlock marker on il[24]
                    delegate(MethodBase mb) {
                        List<CodeInstruction> cloned = CloneInstructionsWithBlocks(PatchProcessor.GetOriginalInstructions(mb));
                        cloned[24].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginCatchBlock, typeof(Exception)));
                        return cloned;
                    }
                };
                for (int mi = 0; mi < badReaders.Length; mi++) {
                    string mutReason;
                    Assert(!SpirePokerSilhouetteMaskAdapter.VerifySlotIndexMorphology(spAsm, badReaders[mi], out mutReason),
                        "SlotIndex IL mutation #" + mi + " rejects cleanly (" + mutReason + ")");
                }

                // Enable fast path with diagnostics OFF for install/conflict/self-test verification
                CompatConfig.ApplyConfigLines(new string[] { "EnableSpirePokerSilhouetteMaskFastPath=true", "EnableBasicDiagnostics=false" }, out applied, out ignored);
                Assert(applied == 2 && ignored == 0 && CompatConfig.EnableSpirePokerSilhouetteMaskFastPath && !CompatConfig.EnableBasicDiagnostics,
                    "Local cfg enables SpirePokerSilhouetteMaskFastPath with BasicDiagnostics=false");
                Assert(CompatConfig.BuildEffectiveSummary("Vulkan").IndexOf("SpirePokerSilhouetteFastPath=True", StringComparison.Ordinal) >= 0,
                    "Effective summary reports SpirePokerSilhouetteFastPath=True");

                // Unarmed TryCompleteDeferredInstall does nothing and skips readyCheck
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hUnarmed = new Harmony("Sts2PerfCompatFix.Test.H2.Unarmed");
                try {
                    bool unarmedDone = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                        new PatchRegistry(hUnarmed),
                        delegate { Assert(false, "Unarmed must not invoke readyCheck"); return true; },
                        null,
                        null,
                        null,
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    Assert(!unarmedDone && !SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().Installed,
                        "Unarmed SilhouetteMask TryCompleteDeferredInstall does nothing");
                } finally {
                    hUnarmed.UnpatchAll("Sts2PerfCompatFix.Test.H2.Unarmed");
                }

                // Morphology failure aborts cleanly BEFORE self-test runner
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hBadMorph = new Harmony("Sts2PerfCompatFix.Test.H2.BadMorph");
                try {
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, delegate(string s) { });
                    bool badMorphDone = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                        new PatchRegistry(hBadMorph),
                        delegate { return true; },
                        AlwaysFalsePatchChecker,
                        badReaders[1],
                        delegate { Assert(false, "Morphology mismatch must abort before selfTestRunner"); return CreatePassingSpirePokerSilhouetteSelfTestResult(); },
                        delegate(string s) { },
                        delegate(string w) { }
                    );
                    SpirePokerSilhouetteMaskStats bmStats = SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot();
                    Assert(badMorphDone && !bmStats.Installed
                        && bmStats.StatusTag.StartsWith("Unsupported(", StringComparison.Ordinal)
                        && bmStats.NativeSelfTestState == "NotRun"
                        && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex),
                        "Morphology mismatch aborts before self-test: " + bmStats.StatusTag);
                } finally {
                    hBadMorph.UnpatchAll("Sts2PerfCompatFix.Test.H2.BadMorph");
                }

                // 3) All 8 conflict targets (synthetic + real 0Harmony external prefixes)
                MethodBase[] conflictTargets = new MethodBase[] {
                    slotIndex, asGodotObject, stringNameImplicit, callArray,
                    callSpan, asInt32, godotObjDispose, variantDispose
                };
                string[] conflictTargetNames = new string[] {
                    "SilhouetteMask.SlotIndex",
                    "Variant.AsGodotObject",
                    "StringName.op_Implicit(string)",
                    "GodotObject.Call(StringName, Variant[])",
                    "GodotObject.Call(StringName, ReadOnlySpan<Variant>)",
                    "Variant.AsInt32",
                    "GodotObject.Dispose",
                    "Variant.Dispose"
                };

                for (int ci = 0; ci < conflictTargets.Length; ci++) {
                    MethodBase blocked = conflictTargets[ci];
                    SpirePokerSilhouetteMaskAdapter.ResetForTests();
                    Harmony hExt = new Harmony("Sts2PerfCompatFix.Test.H2.Ext." + ci);
                    try {
                        PatchRegistry regExt = new PatchRegistry(hExt);
                        SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, delegate(string s) { });
                        bool extDone = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                            regExt,
                            delegate { return true; },
                            delegate(MethodBase m) { return m == blocked; },
                            null,
                            delegate { Assert(false, "Conflict check must abort BEFORE selfTestRunner"); return CreatePassingSpirePokerSilhouetteSelfTestResult(); },
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        SpirePokerSilhouetteMaskStats extStats = SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot();
                        Assert(extDone && !extStats.Installed
                            && extStats.StatusTag.StartsWith("Skipped(", StringComparison.Ordinal)
                            && extStats.FailureReason == "ExternalPatch:" + conflictTargetNames[ci]
                            && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex),
                            "External patch on " + conflictTargetNames[ci] + " skips cleanly before self-test: " + extStats.StatusTag);

                        int postSkipReadyCalls = 0;
                        bool rep = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                            regExt,
                            delegate { postSkipReadyCalls++; return true; },
                            AlwaysFalsePatchChecker,
                            null,
                            null,
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        Assert(!rep && postSkipReadyCalls == 0,
                            "After Silhouette conflict skip, subsequent frames short-circuit without readyCheck");
                    } finally {
                        hExt.UnpatchAll("Sts2PerfCompatFix.Test.H2.Ext." + ci);
                    }
                }

                MethodBase[] realConflictMethods = new MethodBase[] {
                    slotIndex, asGodotObject, stringNameImplicit, callArray, asInt32
                };
                string[] realConflictNames = new string[] {
                    "SilhouetteMask.SlotIndex",
                    "Variant.AsGodotObject",
                    "StringName.op_Implicit(string)",
                    "GodotObject.Call(StringName, Variant[])",
                    "Variant.AsInt32"
                };
                MethodInfo prefixMethod = typeof(Program).GetMethod("DummyRichTextSinePrefix", BindingFlags.Public | BindingFlags.Static);
                for (int ri = 0; ri < realConflictMethods.Length; ri++) {
                    MethodBase realBlocked = realConflictMethods[ri];
                    Harmony hRealExt = new Harmony("Sts2PerfCompatFix.Test.H2.RealExt." + ri);
                    Harmony hRealSkip = new Harmony("Sts2PerfCompatFix.Test.H2.RealSkip." + ri);
                    try {
                        hRealExt.Patch(realBlocked, new HarmonyMethod(prefixMethod), null, null, null);
                        SpirePokerSilhouetteMaskAdapter.ResetForTests();
                        SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, delegate(string s) { });
                        bool realSkipped = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                            new PatchRegistry(hRealSkip),
                            delegate { return true; },
                            null,
                            null,
                            delegate { Assert(false, "Real conflict on " + realConflictNames[ri] + " must abort before selfTestRunner"); return CreatePassingSpirePokerSilhouetteSelfTestResult(); },
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        SpirePokerSilhouetteMaskStats skipStats = SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot();
                        HarmonyLib.Patches slotIndexPatches = Harmony.GetPatchInfo(slotIndex);
                        bool ownPatchAbsent = slotIndexPatches == null
                            || !slotIndexPatches.Owners.Contains("Sts2PerfCompatFix.Test.H2.RealSkip." + ri);
                        bool otherTargetClean = realBlocked == slotIndex || !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex);
                        Assert(realSkipped && !skipStats.Installed
                            && skipStats.StatusTag.StartsWith("Skipped(", StringComparison.Ordinal)
                            && skipStats.FailureReason == "ExternalPatch:" + realConflictNames[ri]
                            && ownPatchAbsent
                            && otherTargetClean,
                            "Real Harmony prefix on " + realConflictNames[ri] + " skips cleanly: " + skipStats.StatusTag);
                    } finally {
                        hRealExt.UnpatchAll("Sts2PerfCompatFix.Test.H2.RealExt." + ri);
                        hRealSkip.UnpatchAll("Sts2PerfCompatFix.Test.H2.RealSkip." + ri);
                    }
                }

                // 4) Strict pre-install self-test enforcement (even when BasicDiagnostics=false) + deferred gate + real Harmony install on SlotIndex only
                for (int fi = 0; fi < 5; fi++) {
                    SpirePokerSilhouetteMaskAdapter.ResetForTests();
                    Harmony hFailSt = new Harmony("Sts2PerfCompatFix.Test.H2.StFail." + fi);
                    try {
                        int failCase = fi;
                        SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, delegate(string s) { });
                        bool failDone = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(
                            new PatchRegistry(hFailSt),
                            delegate { return true; },
                            null,
                            null,
                            delegate {
                                SpirePokerSilhouetteSelfTestResult r = CreatePassingSpirePokerSilhouetteSelfTestResult();
                                if (failCase == 0) r.MethodStringNamesReadyOk = false;
                                else if (failCase == 1) r.NestedCallParityOk = false;
                                else if (failCase == 2) r.DirectIndexCallOk = false;
                                else if (failCase == 3) r.FallbackPreservesVariantOk = false;
                                else {
                                    r.Passed = false;
                                    r.FailureDetail = "SyntheticParityFail";
                                }
                                return r;
                            },
                            delegate(string s) { },
                            delegate(string w) { }
                        );
                        SpirePokerSilhouetteMaskStats fStats = SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot();
                        Assert(failDone && !fStats.Installed
                            && fStats.NativeSelfTestState.StartsWith("Failed(", StringComparison.Ordinal)
                            && SpirePokerSilhouetteMaskBridge.IsDegraded
                            && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex),
                            "Self-test failure case #" + fi + " rejects BEFORE Harmony install (diag=false): " + fStats.NativeSelfTestState);
                    } finally {
                        hFailSt.UnpatchAll("Sts2PerfCompatFix.Test.H2.StFail." + fi);
                    }
                }

                // Deferred gate hold -> pass self-test BEFORE patch -> real Harmony prefix install on SlotIndex ONLY -> short-circuit
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hRealOn = new Harmony("Sts2PerfCompatFix.Test.H2.RealOn");
                try {
                    PatchRegistry regOn = new PatchRegistry(hRealOn);
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, delegate(string s) { });
                    Assert(SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().StatusTag == "PendingPostModInit",
                        "ArmDeferredInstall sets PendingPostModInit");

                    bool readyNow = false;
                    int readyCalls = 0;
                    int stCalls = 0;
                    Func<bool> gatedReady = delegate { readyCalls++; return readyNow; };
                    Func<SpirePokerSilhouetteSelfTestResult> preInstallRunner = delegate {
                        stCalls++;
                        Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex)
                            && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(applySlots),
                            "SlotIndex self-test MUST execute BEFORE SlotIndex is Harmony-patched");
                        return CreatePassingSpirePokerSilhouetteSelfTestResult();
                    };

                    Assert(!SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, preInstallRunner, delegate(string s) { }, delegate(string w) { })
                        && !SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, preInstallRunner, delegate(string s) { }, delegate(string w) { }),
                        "Pending gate waits while readyCheck=false");
                    Assert(readyCalls == 2 && stCalls == 0 && !CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex),
                        "Pending gate neither runs self-test nor patches SlotIndex");

                    readyNow = true;
                    bool installedNow = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, preInstallRunner, delegate(string s) { }, delegate(string w) { });
                    SpirePokerSilhouetteMaskStats onStats = SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot();
                    Assert(installedNow && readyCalls == 3 && stCalls == 1
                        && onStats.Installed && onStats.StatusTag == "Active(Patched)" && onStats.NativeSelfTestState == "Pass",
                        "Deferred SlotIndex install succeeded after self-test (diag=false): " + onStats.StatusTag);
                    Assert(CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex),
                        "SilhouetteMask.SlotIndex carries our Harmony prefix");
                    Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(applySlots),
                        "SilhouetteMask.ApplySlots MUST remain completely unpatched");

                    // Subsequent ticks short-circuit cleanly
                    Assert(!SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(regOn, gatedReady, null, null, preInstallRunner, delegate(string s) { }, delegate(string w) { })
                        && readyCalls == 3 && stCalls == 1,
                        "Installed adapter short-circuits subsequent frame calls");

                    // Verify exact Harmony Prefix attached to SilhouetteMask.SlotIndex, direct Prefix guard on Nil, and end-to-end 0Harmony dynamic wrapper invocation
                    HarmonyLib.Patches installedInfo = Harmony.GetPatchInfo(slotIndex);
                    MethodInfo expectedPrefix = typeof(SpirePokerSilhouetteMaskBridge).GetMethod(
                        "SlotIndexPrefix",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new Type[] { typeof(Godot.Variant).MakeByRefType(), typeof(int).MakeByRefType() },
                        null
                    );
                    Assert(installedInfo != null && installedInfo.Prefixes.Count == 1
                        && expectedPrefix != null && installedInfo.Prefixes[0].PatchMethod == expectedPrefix,
                        "Harmony attached exact SlotIndexPrefix onto SilhouetteMask.SlotIndex");

                    Godot.Variant nilVar = default(Godot.Variant);
                    int prefixOut = -1;
                    bool passToVanilla = SpirePokerSilhouetteMaskBridge.SlotIndexPrefix(ref nilVar, ref prefixOut);
                    Assert(passToVanilla && prefixOut == -1 && nilVar.VariantType == Godot.Variant.Type.Nil,
                        "Direct SlotIndexPrefix(default(Variant)) falls back cleanly without mutating __result or Variant");

                    MethodInfo fakeSlotIdx = typeof(Program).GetMethod("FakeVariantSlotIndex", BindingFlags.NonPublic | BindingFlags.Static);
                    hRealOn.Patch(fakeSlotIdx, new HarmonyMethod(expectedPrefix), null, null, null);
                    int fakeOut = FakeVariantSlotIndex(default(Godot.Variant));
                    Assert(fakeOut == 77,
                        "Real 0Harmony wrapper around SlotIndexPrefix(ref Variant, ref int) falls back cleanly and preserves vanilla return (got " + fakeOut + ")");
                } finally {
                    hRealOn.UnpatchAll("Sts2PerfCompatFix.Test.H2.RealOn");
                    Assert(!CombatStateHookCapacityAdapter.HasAnyHarmonyPatch(slotIndex), "SilhouetteMask.SlotIndex unpatched cleanly");
                    SpirePokerSilhouetteMaskAdapter.ResetForTests();
                }

                // 5) Pure-managed TrySlotIndexFromProvider parity, single-dispose-on-success / zero-dispose-on-fallback & diagnostic counter tests
                CompatConfig.ApplyConfigLines(new string[] { "EnableBasicDiagnostics=false" }, out applied, out ignored);
                SpirePokerSilhouetteMaskBridge.ResetForTests();

                // 5a) Diagnostics OFF -> zero counter updates on both NativeFast and VanillaFallback
                int offDisposes = 0;
                int offFallbacks = 0;
                int offIdx;
                SpirePokerSilhouettePathOutcome offFast = SpirePokerSilhouetteMaskBridge.TrySlotIndexFromProvider(
                    true,
                    delegate { return new IntPtr(100); },
                    delegate(IntPtr p, out IntPtr d) { d = new IntPtr(200); return p == new IntPtr(100); },
                    delegate(IntPtr d, out int idx) { idx = 17; return d == new IntPtr(200); },
                    delegate { offDisposes++; },
                    delegate { offFallbacks++; },
                    out offIdx
                );
                Assert(offFast == SpirePokerSilhouettePathOutcome.NativeFast && offIdx == 17 && offDisposes == 1 && offFallbacks == 0,
                    "Diag OFF NativeFast returns exact slotIdx and disposes item once");

                SpirePokerSilhouettePathOutcome offFb = SpirePokerSilhouetteMaskBridge.TrySlotIndexFromProvider(
                    false,
                    delegate { return IntPtr.Zero; },
                    delegate(IntPtr p, out IntPtr d) { d = IntPtr.Zero; return false; },
                    delegate(IntPtr d, out int idx) { idx = 0; return false; },
                    delegate { offDisposes++; },
                    delegate { offFallbacks++; },
                    out offIdx
                );
                Assert(offFb == SpirePokerSilhouettePathOutcome.VanillaFallback && offDisposes == 1 && offFallbacks == 1,
                    "Diag OFF VanillaFallback invokes vanillaFallback once without disposing item");

                long t0, nat0, fb0;
                SpirePokerSilhouetteMaskBridge.ReadCounters(out t0, out nat0, out fb0);
                Assert(t0 == 0 && nat0 == 0 && fb0 == 0,
                    "Diagnostics OFF incurs zero Silhouette bridge counter updates");

                // Enable BasicDiagnostics=true for exact counter, disposal, and failure-mode coverage
                CompatConfig.ApplyConfigLines(new string[] { "EnableBasicDiagnostics=true" }, out applied, out ignored);
                SpirePokerSilhouetteMaskBridge.ResetForTests();

                int[] sampleSlotIndices = new int[] { 0, 17, 240, 355, -1 };
                for (int si = 0; si < sampleSlotIndices.Length; si++) {
                    int expectedIdx = sampleSlotIndices[si];
                    int disposes = 0;
                    int fallbacks = 0;
                    int actualIdx;
                    SpirePokerSilhouettePathOutcome okOut = SpirePokerSilhouetteMaskBridge.TrySlotIndexFromProvider(
                        true,
                        delegate { return new IntPtr(1000 + expectedIdx); },
                        delegate(IntPtr p, out IntPtr d) { d = new IntPtr(2000 + expectedIdx); return true; },
                        delegate(IntPtr d, out int idx) { idx = expectedIdx; return true; },
                        delegate { disposes++; },
                        delegate { fallbacks++; },
                        out actualIdx
                    );
                    Assert(okOut == SpirePokerSilhouettePathOutcome.NativeFast && actualIdx == expectedIdx
                        && disposes == 1 && fallbacks == 0,
                        "Success case for slotIdx=" + expectedIdx + " disposes once and avoids vanilla fallback");
                }

                // Every failure/fallback mode leaves item UNDISPOSED (0 calls to disposeItem) and invokes vanillaFallback once
                for (int mode = 0; mode < 8; mode++) {
                    int disposes = 0;
                    int fallbacks = 0;
                    int actualIdx;
                    SpirePokerSilhouettePathOutcome fbOut;
                    if (mode == 7) {
                        SpirePokerSilhouettePathOutcome bgOut = SpirePokerSilhouettePathOutcome.None;
                        Exception bgEx = null;
                        Thread bgThread = new Thread(delegate() {
                            try {
                                int dummy;
                                bgOut = SpirePokerSilhouetteMaskBridge.TrySlotIndexFromProvider(
                                    true,
                                    delegate { return new IntPtr(10); },
                                    delegate(IntPtr p, out IntPtr d) { d = new IntPtr(20); return true; },
                                    delegate(IntPtr d, out int idx) { idx = 1; return true; },
                                    delegate { Interlocked.Increment(ref disposes); },
                                    delegate { Interlocked.Increment(ref fallbacks); },
                                    out dummy
                                );
                            } catch (Exception ex) {
                                bgEx = ex;
                            }
                        });
                        bgThread.Start();
                        bgThread.Join();
                        Assert(bgEx == null && bgOut == SpirePokerSilhouettePathOutcome.VanillaFallback && disposes == 0 && fallbacks == 1,
                            "Fallback mode #7 (off-thread) preserves item undisposed and calls vanillaFallback once");
                        continue;
                    }

                    if (mode == 6) {
                        SpirePokerSilhouetteMaskBridge.MarkDegraded("UnitTestDegrade");
                    }
                    int curMode = mode;
                    fbOut = SpirePokerSilhouetteMaskBridge.TrySlotIndexFromProvider(
                        curMode != 0,
                        delegate { return curMode == 1 ? IntPtr.Zero : new IntPtr(111); },
                        delegate(IntPtr p, out IntPtr d) {
                            if (curMode == 2) { d = IntPtr.Zero; return false; }
                            if (curMode == 3) { d = IntPtr.Zero; return true; }
                            if (curMode == 5) { throw new InvalidOperationException("Simulated get_data exception"); }
                            d = new IntPtr(222);
                            return true;
                        },
                        delegate(IntPtr d, out int idx) {
                            if (curMode == 4) { idx = 0; return false; }
                            idx = 99;
                            return true;
                        },
                        delegate { disposes++; },
                        delegate { fallbacks++; },
                        out actualIdx
                    );
                    Assert(fbOut == SpirePokerSilhouettePathOutcome.VanillaFallback && disposes == 0 && fallbacks == 1,
                        "Fallback mode #" + mode + " preserves item undisposed and calls vanillaFallback once");
                }

                long tot, nat, fb;
                SpirePokerSilhouetteMaskBridge.ReadCounters(out tot, out nat, out fb);
                Assert(tot == 13 && nat == 5 && fb == 8,
                    "Exact SlotIndex counter accounting (tot=" + tot + ",nat=" + nat + ",fb=" + fb + ")");

                // 6) Exact 0-byte 100,000-call steady-state allocation gates across OFF, Pending, Installed, Skipped
                Func<bool> allocFalseReady = delegate { return false; };
                Func<bool> allocTrueReady = delegate { return true; };
                Func<SpirePokerSilhouetteSelfTestResult> allocPassRunner = CreatePassingSpirePokerSilhouetteSelfTestResult;
                Func<SpirePokerSilhouetteSelfTestResult> allocFailRunner = delegate {
                    SpirePokerSilhouetteSelfTestResult f = CreatePassingSpirePokerSilhouetteSelfTestResult();
                    f.NestedCallParityOk = false;
                    return f;
                };
                Action<string> allocNoopLog = delegate(string s) { };

                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", null);
                CompatConfig.ResetDefaults();
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hAllocOff = new Harmony("Sts2PerfCompatFix.Test.H2.AllocOff");
                long offB1, offB2;
                try {
                    PatchRegistry regAllocOff = new PatchRegistry(hAllocOff);
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, allocNoopLog);
                    MeasureSilhouetteTryCompleteDeferredInstall100k(regAllocOff, false, null, null, allocNoopLog, out offB1, out offB2);
                } finally {
                    hAllocOff.UnpatchAll("Sts2PerfCompatFix.Test.H2.AllocOff");
                }
                Assert(offB2 == 0 && offB1 < 256,
                    "Default OFF Silhouette TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + offB1 + ", p2=" + offB2 + ")");

                CompatConfig.ApplyConfigLines(new string[] { "EnableSpirePokerSilhouetteMaskFastPath=true", "EnableBasicDiagnostics=false" }, out applied, out ignored);
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hAllocPend = new Harmony("Sts2PerfCompatFix.Test.H2.AllocPend");
                long pendB1, pendB2;
                try {
                    PatchRegistry regAllocPend = new PatchRegistry(hAllocPend);
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, allocNoopLog);
                    MeasureSilhouetteTryCompleteDeferredInstall100k(regAllocPend, true, allocFalseReady, allocPassRunner, allocNoopLog, out pendB1, out pendB2);
                } finally {
                    hAllocPend.UnpatchAll("Sts2PerfCompatFix.Test.H2.AllocPend");
                }
                Assert(pendB2 == 0 && pendB1 < 256,
                    "Pending Silhouette TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + pendB1 + ", p2=" + pendB2 + ")");

                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hAllocOn = new Harmony("Sts2PerfCompatFix.Test.H2.AllocOn");
                long instB1, instB2;
                try {
                    PatchRegistry regAllocOn = new PatchRegistry(hAllocOn);
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, allocNoopLog);
                    bool didInst = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(regAllocOn, allocTrueReady, null, null, allocPassRunner, allocNoopLog, allocNoopLog);
                    Assert(didInst && SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().Installed, "H2 alloc probe installed cleanly");
                    MeasureSilhouetteTryCompleteDeferredInstall100k(regAllocOn, false, null, null, allocNoopLog, out instB1, out instB2);
                } finally {
                    hAllocOn.UnpatchAll("Sts2PerfCompatFix.Test.H2.AllocOn");
                    SpirePokerSilhouetteMaskAdapter.ResetForTests();
                }
                Assert(instB2 == 0 && instB1 < 256,
                    "Installed Silhouette TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + instB1 + ", p2=" + instB2 + ")");

                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                Harmony hAllocSkip = new Harmony("Sts2PerfCompatFix.Test.H2.AllocSkip");
                long skipB1, skipB2;
                try {
                    PatchRegistry regAllocSkip = new PatchRegistry(hAllocSkip);
                    SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(spAsm, allocNoopLog);
                    bool didSkip = SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(regAllocSkip, allocTrueReady, null, null, allocFailRunner, allocNoopLog, allocNoopLog);
                    Assert(didSkip && !SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().Installed, "H2 alloc probe skipped cleanly");
                    MeasureSilhouetteTryCompleteDeferredInstall100k(regAllocSkip, false, null, null, allocNoopLog, out skipB1, out skipB2);
                } finally {
                    hAllocSkip.UnpatchAll("Sts2PerfCompatFix.Test.H2.AllocSkip");
                    SpirePokerSilhouetteMaskAdapter.ResetForTests();
                }
                Assert(skipB2 == 0 && skipB1 < 256,
                    "Skipped Silhouette TryCompleteDeferredInstall must allocate 0 B steady-state (p1=" + skipB1 + ", p2=" + skipB2 + ")");

                Console.WriteLine("[INFO] H2_TryCompleteDeferredInstall_100k_Alloc: defaultOff={0}/{1}B pending={2}/{3}B installed={4}/{5}B skipped={6}/{7}B",
                    offB1, offB2, pendB1, pendB2, instB1, instB2, skipB1, skipB2);
            } finally {
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", oldEnv);
                Diagnostics.MainThreadId = oldMainTid;
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static List<CodeInstruction> CloneInstructionsWithBlocks(List<CodeInstruction> orig) {
            List<CodeInstruction> cloned = new List<CodeInstruction>(orig.Count);
            for (int i = 0; i < orig.Count; i++) {
                CodeInstruction src = orig[i];
                CodeInstruction copy = new CodeInstruction(src.opcode, src.operand);
                if (src.labels != null && src.labels.Count > 0) {
                    copy.labels = new List<Label>(src.labels);
                }
                if (src.blocks != null && src.blocks.Count > 0) {
                    copy.blocks = new List<ExceptionBlock>(src.blocks.Count);
                    for (int bi = 0; bi < src.blocks.Count; bi++) {
                        copy.blocks.Add(new ExceptionBlock(src.blocks[bi].blockType, src.blocks[bi].catchType));
                    }
                }
                cloned.Add(copy);
            }
            return cloned;
        }

        private sealed class FakeLiteralTestHarness {
            public static int SiblingCalls;
            public static readonly string ReplacementTintKey = "tint";
            public static int PriorProbeHits;
            public static string LastConsumedStr;
            public static void SiblingTarget() { SiblingCalls++; }
            public static void SiblingPostfix() { SiblingCalls += 10; }
            public static void RecordPriorProbe() { PriorProbeHits++; }
            public static Godot.StringName FakeImplicitStringName(string s) { return null; }
            public static Godot.NodePath FakeImplicitNodePath(string s) { return null; }

            public static void SampleTargetOk() {
                Godot.StringName a = FakeImplicitStringName("tint");
                Godot.NodePath b = FakeImplicitNodePath("Icon");
                if (a != null && b != null) SiblingCalls++;
            }

            public static void DeformedMissingGlow() {
                Godot.StringName a = FakeImplicitStringName("tint");
                if (a != null) SiblingCalls++;
            }

            public static void ProdTargetShader(Godot.ShaderMaterial mat, bool consume) {
                PriorProbeHits += 0;
                if (consume && mat != null) {
                    mat.SetShaderParameter((Godot.StringName)"tint", (Godot.Variant)1.0f);
                }
            }

            public static void ProdTargetNode(Godot.Node parent, bool consume) {
                if (consume && parent != null) {
                    Godot.Control icon = parent.GetNodeOrNull<Godot.Control>((Godot.NodePath)"Icon");
                    if (icon != null) SiblingCalls++;
                }
            }

            public static void ProdTargetConsumerChanged(bool consume) {
                string key = "tint";
                LastConsumedStr = key;
                if (consume) {
                    Godot.StringName sn = (Godot.StringName)"tint";
                    if (sn != null) sn.Dispose();
                }
            }

            public static void ProbeStringUse(Godot.StringName sn) {
                if (sn != null) LastConsumedStr = "probed";
            }

            public static IEnumerable<CodeInstruction> TranspileSampleTint(IEnumerable<CodeInstruction> il) {
                MethodInfo fakeSn = typeof(FakeLiteralTestHarness).GetMethod("FakeImplicitStringName", BindingFlags.Public | BindingFlags.Static);
                MethodInfo fakeNp = typeof(FakeLiteralTestHarness).GetMethod("FakeImplicitNodePath", BindingFlags.Public | BindingFlags.Static);
                MethodInfo snGet = typeof(SpirePokerLiteralCacheBridge).GetMethod("GetStringName", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(int) }, null);
                MethodInfo npGet = typeof(SpirePokerLiteralCacheBridge).GetMethod("GetNodePath", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(int) }, null);
                SpirePokerLiteralConsumerRefs cRefs;
                string err;
                if (!SpirePokerLiteralConsumerRefs.TryResolve(out cRefs, out err)) {
                    throw new InvalidOperationException(err);
                }
                SpirePokerLiteralRule[] rules = new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "tint", 0, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "glow", 1, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter)
                };
                return SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(il, rules, fakeSn, fakeNp, snGet, npGet, cRefs);
            }

            [HarmonyPriority(Priority.First)]
            public static IEnumerable<CodeInstruction> ExternalReplaceTintTranspiler(IEnumerable<CodeInstruction> il) {
                FieldInfo fRep = typeof(FakeLiteralTestHarness).GetField("ReplacementTintKey", BindingFlags.Public | BindingFlags.Static);
                List<CodeInstruction> list = new List<CodeInstruction>(il);
                for (int i = 0; i < list.Count; i++) {
                    if (list[i].opcode == OpCodes.Ldstr && object.Equals(list[i].operand, "tint")) {
                        list[i].opcode = OpCodes.Ldsfld;
                        list[i].operand = fRep;
                    }
                }
                return list;
            }

            public static IEnumerable<CodeInstruction> ExternalNonConflictingTranspiler(IEnumerable<CodeInstruction> il) {
                MethodInfo mProbe = typeof(FakeLiteralTestHarness).GetMethod("RecordPriorProbe", BindingFlags.Public | BindingFlags.Static);
                List<CodeInstruction> list = new List<CodeInstruction>(il);
                list.Insert(0, new CodeInstruction(OpCodes.Call, mProbe));
                return list;
            }
        }

        private static void TestSpirePokerLiteralCacheAndV3Warmup() {
            SpirePokerLiteralCacheAdapter.SuppressGodotLogForTests = true;
            try {
                TestSpirePokerLiteralCacheAndV3WarmupCore();
            } finally {
                SpirePokerLiteralCacheAdapter.SuppressGodotLogForTests = false;
            }
        }

        private static void TestSpirePokerLiteralCacheAndV3WarmupCore() {
            // 1. Candidate 4: verify v3 card-frame assets in SpirePokerVfxWarmup (43 items)
            Assert(SpirePokerVfxWarmup.TotalAssets == 43,
                "SpirePokerVfxWarmup.TotalAssets expected 43, got " + SpirePokerVfxWarmup.TotalAssets);
            FieldInfo fPaths = typeof(SpirePokerVfxWarmup).GetField("VfxAssetPaths", BindingFlags.NonPublic | BindingFlags.Static);
            string[] paths = fPaths != null ? (fPaths.GetValue(null) as string[]) : null;
            Assert(paths != null && paths.Length == 43, "VfxAssetPaths array resolved with 43 entries");
            string[] expectedV3 = new string[] {
                "res://SpirePoker/shaders/frame_v3.gdshader",
                "res://SpirePoker/images/frames/v3/night_attack.png",
                "res://SpirePoker/images/frames/v3/night_skill.png",
                "res://SpirePoker/images/frames/v3/night_power.png"
            };
            for (int i = 0; i < expectedV3.Length; i++) {
                Assert(Array.IndexOf(paths, expectedV3[i]) >= 0, "Missing v3 asset in warmup list: " + expectedV3[i]);
            }
            Assert(SpirePokerWarmupEngine.ClassifyKind("res://SpirePoker/shaders/frame_v3.gdshader") == WarmAssetKind.Shader,
                "frame_v3.gdshader must classify as Shader");
            Assert(SpirePokerWarmupEngine.ClassifyKind("res://SpirePoker/images/frames/v3/night_attack.png") == WarmAssetKind.Texture2D,
                "night_attack.png must classify as Texture2D");

            // 2. Candidate 1 & 2: operand-level IL transpiler with consumer validation
            MethodInfo snImp = SpirePokerLiteralCacheAdapter.ResolveImplicitStringOperator(typeof(Godot.StringName));
            MethodInfo npImp = SpirePokerLiteralCacheAdapter.ResolveImplicitStringOperator(typeof(Godot.NodePath));
            MethodInfo snGet = typeof(SpirePokerLiteralCacheBridge).GetMethod("GetStringName", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(int) }, null);
            MethodInfo npGet = typeof(SpirePokerLiteralCacheBridge).GetMethod("GetNodePath", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(int) }, null);
            SpirePokerLiteralConsumerRefs cRefs;
            string cErr;
            Assert(SpirePokerLiteralConsumerRefs.TryResolve(out cRefs, out cErr), "Resolved Godot consumer refs: " + cErr);
            Assert(snImp != null && npImp != null && snGet != null && npGet != null,
                "Resolved Godot op_Implicit(string) and SpirePokerLiteralCacheBridge getters");

            MethodInfo mShaderSet = cRefs.ShaderSetShaderParameter;
            MethodInfo mNodeGetCtrl = cRefs.NodeGetNodeOrNullDef.MakeGenericMethod(typeof(Godot.Control));
            MethodInfo mAddFontSize = cRefs.ControlAddThemeFontSizeOverride;
            MethodInfo mVarFloat = typeof(Godot.Variant).GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(float) }, null);
            MethodInfo mVarSn = typeof(Godot.Variant).GetMethod("op_Implicit", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(Godot.StringName) }, null);
            MethodInfo mSnDispose = typeof(Godot.StringName).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
            MethodInfo mProbeStr = typeof(FakeLiteralTestHarness).GetMethod("ProbeStringUse", BindingFlags.Public | BindingFlags.Static);
            Assert(mVarFloat != null && mVarSn != null && mSnDispose != null, "Resolved Variant/StringName helper methods");

            Label lblLdstr = new Label();
            CodeInstruction ciLdstr = new CodeInstruction(OpCodes.Ldstr, "tint");
            ciLdstr.labels.Add(lblLdstr);
            ciLdstr.blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            CodeInstruction ciCall = new CodeInstruction(OpCodes.Call, snImp);
            CodeInstruction ciIconStr = new CodeInstruction(OpCodes.Ldstr, "Icon");
            CodeInstruction ciIconCall = new CodeInstruction(OpCodes.Call, npImp);
            CodeInstruction ciOtherStr = new CodeInstruction(OpCodes.Ldstr, "untouched");
            CodeInstruction ciOtherCall = new CodeInstruction(OpCodes.Call, snImp);
            CodeInstruction ciFontStr = new CodeInstruction(OpCodes.Ldstr, "font_size");
            CodeInstruction ciFontCall = new CodeInstruction(OpCodes.Call, snImp);

            SpirePokerLiteralRule[] testRules = new SpirePokerLiteralRule[] {
                new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "tint", 0, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter),
                new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "font_size", 3, 1, SpirePokerLiteralConsumer.ControlAddThemeFontSizeOverride)
            };
            List<CodeInstruction> rewritten = SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                new CodeInstruction[] {
                    new CodeInstruction(OpCodes.Ldnull),
                    ciLdstr, ciCall, new CodeInstruction(OpCodes.Ldc_R4, 1.0f), new CodeInstruction(OpCodes.Call, mVarFloat), new CodeInstruction(OpCodes.Callvirt, mShaderSet),
                    new CodeInstruction(OpCodes.Ldnull),
                    ciIconStr, ciIconCall, new CodeInstruction(OpCodes.Call, mNodeGetCtrl), new CodeInstruction(OpCodes.Pop),
                    new CodeInstruction(OpCodes.Ldnull),
                    ciFontStr, ciFontCall, new CodeInstruction(OpCodes.Ldc_I4, 16), new CodeInstruction(OpCodes.Callvirt, mAddFontSize),
                    ciOtherStr, ciOtherCall, new CodeInstruction(OpCodes.Pop),
                    new CodeInstruction(OpCodes.Ret)
                },
                testRules, snImp, npImp, snGet, npGet, cRefs
            );
            Assert(rewritten.Count == 20, "Rewrite preserves exact instruction count");
            Assert(rewritten[1].opcode == OpCodes.Ldc_I4 && object.Equals(rewritten[1].operand, 0) && rewritten[1].labels.Count == 1 && rewritten[1].blocks.Count == 1,
                "Ldstr 'tint' rewritten to Ldc_I4(0) with labels & blocks intact");
            Assert(rewritten[2].opcode == OpCodes.Call && object.Equals(rewritten[2].operand, snGet),
                "StringName.op_Implicit rewritten to GetStringName(int)");
            Assert(rewritten[7].opcode == OpCodes.Ldc_I4 && object.Equals(rewritten[7].operand, 0),
                "NodePath literal 'Icon' rewritten to Ldc_I4(0)");
            Assert(rewritten[8].opcode == OpCodes.Call && object.Equals(rewritten[8].operand, npGet),
                "NodePath.op_Implicit rewritten to GetNodePath(int)");
            Assert(rewritten[12].opcode == OpCodes.Ldc_I4 && object.Equals(rewritten[12].operand, 3) && rewritten[13].opcode == OpCodes.Call && object.Equals(rewritten[13].operand, snGet),
                "StringName 'font_size' rewritten cleanly for AddThemeFontSizeOverride");
            Assert(rewritten[16].opcode == OpCodes.Ldstr && object.Equals(rewritten[16].operand, "untouched") && object.Equals(rewritten[17].operand, snImp),
                "Unlisted StringName conversion left completely untouched");

            // Negative fail-closed unit cases: 0 match, duplicate match, labeled call, and 4 consumer-change variants
            SpirePokerLiteralRule[] tintOnly = new SpirePokerLiteralRule[] {
                new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "tint", 0, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter)
            };
            SpirePokerLiteralRule[] iconOnly = new SpirePokerLiteralRule[] {
                new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
            };
            SpirePokerLiteralRule[] fontOnly = new SpirePokerLiteralRule[] {
                new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "font_size", 3, 1, SpirePokerLiteralConsumer.ControlAddThemeFontSizeOverride)
            };

            bool threwZero = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] { new CodeInstruction(OpCodes.Ret) },
                    tintOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwZero = true; }
            Assert(threwZero, "Fails closed when expected literal conversion count is 0");

            bool threwDup = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] {
                        new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Ldstr, "tint"), new CodeInstruction(OpCodes.Call, snImp), new CodeInstruction(OpCodes.Ldc_R4, 1f), new CodeInstruction(OpCodes.Call, mVarFloat), new CodeInstruction(OpCodes.Callvirt, mShaderSet),
                        new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Ldstr, "tint"), new CodeInstruction(OpCodes.Call, snImp), new CodeInstruction(OpCodes.Ldc_R4, 1f), new CodeInstruction(OpCodes.Call, mVarFloat), new CodeInstruction(OpCodes.Callvirt, mShaderSet),
                        new CodeInstruction(OpCodes.Ret)
                    },
                    tintOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwDup = true; }
            Assert(threwDup, "Fails closed when expected literal conversion appears twice");

            CodeInstruction badLabeledCall = new CodeInstruction(OpCodes.Call, snImp);
            badLabeledCall.labels.Add(new Label());
            bool threwLabel = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] {
                        new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Ldstr, "tint"), badLabeledCall, new CodeInstruction(OpCodes.Ldc_R4, 1f), new CodeInstruction(OpCodes.Call, mVarFloat), new CodeInstruction(OpCodes.Callvirt, mShaderSet),
                        new CodeInstruction(OpCodes.Ret)
                    },
                    tintOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwLabel = true; }
            Assert(threwLabel, "Fails closed when op_Implicit call carries an incoming branch label");

            // Same literal ('tint'/'Icon'/'font_size') but consumer changed (stored to local / disposed / passed as Variant / other call)
            bool threwStoredDispose = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] {
                        new CodeInstruction(OpCodes.Ldstr, "tint"), new CodeInstruction(OpCodes.Call, snImp),
                        new CodeInstruction(OpCodes.Stloc_0), new CodeInstruction(OpCodes.Ldloc_0), new CodeInstruction(OpCodes.Callvirt, mSnDispose),
                        new CodeInstruction(OpCodes.Ret)
                    },
                    tintOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwStoredDispose = true; }
            Assert(threwStoredDispose, "Rejects same 'tint' literal when stored in local and disposed instead of SetShaderParameter");

            bool threwVariantArg2 = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] {
                        new CodeInstruction(OpCodes.Ldnull), new CodeInstruction(OpCodes.Ldnull),
                        new CodeInstruction(OpCodes.Ldstr, "tint"), new CodeInstruction(OpCodes.Call, snImp),
                        new CodeInstruction(OpCodes.Call, mVarSn), new CodeInstruction(OpCodes.Callvirt, mShaderSet),
                        new CodeInstruction(OpCodes.Ret)
                    },
                    tintOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwVariantArg2 = true; }
            Assert(threwVariantArg2, "Rejects same 'tint' literal when converted to Variant arg2 instead of param name arg1");

            bool threwNodeNonConsumer = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] {
                        new CodeInstruction(OpCodes.Ldstr, "Icon"), new CodeInstruction(OpCodes.Call, npImp), new CodeInstruction(OpCodes.Pop),
                        new CodeInstruction(OpCodes.Ret)
                    },
                    iconOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwNodeNonConsumer = true; }
            Assert(threwNodeNonConsumer, "Rejects same 'Icon' NodePath literal when not directly consumed by Node.GetNodeOrNull<T>");

            bool threwFontOtherMethod = false;
            try {
                SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(
                    new CodeInstruction[] {
                        new CodeInstruction(OpCodes.Ldstr, "font_size"), new CodeInstruction(OpCodes.Call, snImp), new CodeInstruction(OpCodes.Call, mProbeStr),
                        new CodeInstruction(OpCodes.Ret)
                    },
                    fontOnly, snImp, npImp, snGet, npGet, cRefs
                );
            } catch (InvalidOperationException) { threwFontOtherMethod = true; }
            Assert(threwFontOtherMethod, "Rejects same 'font_size' StringName literal when consumer is not AddThemeFontSizeOverride");

            // 3. Full production TryInstallSpecs coexistence & state/rollback fidelity tests with real 0Harmony
            Assembly selfAsm = typeof(FakeLiteralTestHarness).Assembly;
            MethodInfo mShaderProd = typeof(FakeLiteralTestHarness).GetMethod("ProdTargetShader", BindingFlags.Public | BindingFlags.Static);
            MethodInfo mNodeProd = typeof(FakeLiteralTestHarness).GetMethod("ProdTargetNode", BindingFlags.Public | BindingFlags.Static);
            MethodInfo mExtReplace = typeof(FakeLiteralTestHarness).GetMethod("ExternalReplaceTintTranspiler", BindingFlags.Public | BindingFlags.Static);
            MethodInfo mExtSafe = typeof(FakeLiteralTestHarness).GetMethod("ExternalNonConflictingTranspiler", BindingFlags.Public | BindingFlags.Static);

            SpirePokerLiteralTargetSpec[] twoMethodSpecs = new SpirePokerLiteralTargetSpec[] {
                new SpirePokerLiteralTargetSpec(
                    typeof(FakeLiteralTestHarness).FullName,
                    "ProdTargetShader",
                    new string[] { typeof(Godot.ShaderMaterial).FullName, typeof(bool).FullName },
                    new SpirePokerLiteralRule[] {
                        new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "tint", 0, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter)
                    }
                ),
                new SpirePokerLiteralTargetSpec(
                    typeof(FakeLiteralTestHarness).FullName,
                    "ProdTargetNode",
                    new string[] { typeof(Godot.Node).FullName, typeof(bool).FullName },
                    new SpirePokerLiteralRule[] {
                        new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
                    }
                )
            };

            // 3a. Consumer changed in target method -> rejected pre-install (Unsupported, 0 hooks applied)
            Harmony hPre = new Harmony("sts2perf.sp.preflight." + Guid.NewGuid().ToString("N"));
            try {
                SpirePokerLiteralCacheAdapter.ResetForTests();
                PatchRegistry regPre = new PatchRegistry(hPre);
                SpirePokerLiteralTargetSpec[] badConsumerSpecs = new SpirePokerLiteralTargetSpec[] {
                    new SpirePokerLiteralTargetSpec(
                        typeof(FakeLiteralTestHarness).FullName,
                        "ProdTargetConsumerChanged",
                        new string[] { typeof(bool).FullName },
                        tintOnly
                    )
                };
                SpirePokerLiteralCacheAdapter.TryInstallSpecs(selfAsm, regPre, "TestPreFail", badConsumerSpecs, cRefs);
                SpirePokerLiteralCacheStats stPre = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                Assert(!stPre.Installed && stPre.StatusTag == "Unsupported" && stPre.PatchedMethods == 0 && stPre.RewrittenSites == 0
                    && stPre.FailureReason != null && stPre.FailureReason.Contains("Consumer mismatch"),
                    "Consumer change rejected pre-install as Unsupported (status=" + stPre.StatusTag + ", reason=" + stPre.FailureReason + ")");
                Assert(regPre.Coordinator.ActiveHookCount == 0, "Zero Harmony hooks applied on pre-install rejection");
            } finally {
                hPre.UnpatchAll(hPre.Id);
                SpirePokerLiteralCacheAdapter.ResetForTests();
            }

            // 3b. LiteralCache installed FIRST, THEN higher-priority conflicting Transpiler installed on method #0 -> Harmony re-composition must skip #0 cleanly & preserve #1
            Harmony hAfter = new Harmony("sts2perf.sp.after." + Guid.NewGuid().ToString("N"));
            Harmony hOtherAfter = new Harmony("sts2perf.sp.otherafter." + Guid.NewGuid().ToString("N"));
            try {
                SpirePokerLiteralCacheAdapter.ResetForTests();
                PatchRegistry regAfter = new PatchRegistry(hAfter);
                SpirePokerLiteralCacheAdapter.TryInstallSpecs(selfAsm, regAfter, "TestAfter", twoMethodSpecs, cRefs);
                SpirePokerLiteralCacheStats stInitial = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                Assert(stInitial.Installed && stInitial.StatusTag == "Active" && stInitial.PatchedMethods == 2 && stInitial.RewrittenSites == 2,
                    "Two-method production harness installed cleanly (st=" + stInitial.StatusTag + ", m=" + stInitial.PatchedMethods + ", s=" + stInitial.RewrittenSites + ", reason=" + stInitial.FailureReason + ")");

                bool extPatched = false;
                try {
                    hOtherAfter.Patch(mShaderProd, null, null, new HarmonyMethod(mExtReplace));
                    extPatched = true;
                } catch (Exception ex) {
                    Assert(false, "Later higher-priority Transpiler on same method must not be blocked: " + ex);
                }
                Assert(extPatched, "Later higher-priority Transpiler installed cleanly over LiteralCache");

                Patches infoAfter = Harmony.GetPatchInfo(mShaderProd);
                Assert(infoAfter != null && infoAfter.Owners.Contains(hOtherAfter.Id) && infoAfter.Transpilers.Count >= 2,
                    "Later Transpiler owner registered cleanly alongside LiteralCache");

                SpirePokerLiteralCacheStats stPartial = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                Assert(stPartial.Installed && stPartial.PatchedMethods == 1 && stPartial.RewrittenSites == 1 && stPartial.StatusTag == "Partial(Skipped:1)",
                    "Stats reflect exact live rewrite counts after skip (got st=" + stPartial.StatusTag + ", m=" + stPartial.PatchedMethods + ", s=" + stPartial.RewrittenSites + ")");

                // Invoking both methods works cleanly
                FakeLiteralTestHarness.ProdTargetShader(null, false);
                FakeLiteralTestHarness.ProdTargetNode(null, false);
            } finally {
                hOtherAfter.UnpatchAll(hOtherAfter.Id);
                hAfter.UnpatchAll(hAfter.Id);
                SpirePokerLiteralCacheAdapter.ResetForTests();
            }

            // 3c. External Transpiler installed FIRST (Subcase 1: non-conflicting coexists 2/2; Subcase 2: conflicting leaves external intact & rolls back)
            Harmony hFirst1 = new Harmony("sts2perf.sp.first1." + Guid.NewGuid().ToString("N"));
            Harmony hLit1 = new Harmony("sts2perf.sp.lit1." + Guid.NewGuid().ToString("N"));
            try {
                SpirePokerLiteralCacheAdapter.ResetForTests();
                FakeLiteralTestHarness.PriorProbeHits = 0;
                hFirst1.Patch(mShaderProd, null, null, new HarmonyMethod(mExtSafe));
                PatchRegistry regLit1 = new PatchRegistry(hLit1);
                SpirePokerLiteralCacheAdapter.TryInstallSpecs(selfAsm, regLit1, "TestFirstCoexist", twoMethodSpecs, cRefs);
                SpirePokerLiteralCacheStats stCo = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                Assert(stCo.Installed && stCo.StatusTag == "Active" && stCo.PatchedMethods == 2 && stCo.RewrittenSites == 2,
                    "LiteralCache coexists when non-conflicting external Transpiler was installed first");
                FakeLiteralTestHarness.ProdTargetShader(null, false);
                Assert(FakeLiteralTestHarness.PriorProbeHits == 1, "Prior non-conflicting Transpiler logic still executes (hits=" + FakeLiteralTestHarness.PriorProbeHits + ")");
            } finally {
                hLit1.UnpatchAll(hLit1.Id);
                hFirst1.UnpatchAll(hFirst1.Id);
                SpirePokerLiteralCacheAdapter.ResetForTests();
            }

            Harmony hFirst2 = new Harmony("sts2perf.sp.first2." + Guid.NewGuid().ToString("N"));
            Harmony hLit2 = new Harmony("sts2perf.sp.lit2." + Guid.NewGuid().ToString("N"));
            try {
                SpirePokerLiteralCacheAdapter.ResetForTests();
                // Conflicting earlier transpiler on method #0 -> LiteralCache must roll back/refuse cleanly while keeping hFirst2 intact
                hFirst2.Patch(mShaderProd, null, null, new HarmonyMethod(mExtReplace));
                PatchRegistry regLit2 = new PatchRegistry(hLit2);
                SpirePokerLiteralCacheAdapter.TryInstallSpecs(selfAsm, regLit2, "TestFirstConflict", twoMethodSpecs, cRefs);
                SpirePokerLiteralCacheStats stFail = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                string keyFail = PatchRegistry.BuildModuleKey("TestFirstConflict", selfAsm);
                AdapterState regState = regLit2.GetAdapterState(keyFail);
                Assert(!stFail.Installed && stFail.PatchedMethods == 0 && stFail.RewrittenSites == 0,
                    "LiteralCache refuses/rolls back cleanly when conflicting external Transpiler installed first");
                Assert(stFail.StatusTag == (regState == AdapterState.RolledBack ? "RolledBack" : "Failed"),
                    "StatusTag matches PatchRegistry state (" + regState + " vs " + stFail.StatusTag + ")");
                Patches infoExt = Harmony.GetPatchInfo(mShaderProd);
                Assert(infoExt != null && infoExt.Owners.Contains(hFirst2.Id) && !infoExt.Owners.Contains(hLit2.Id),
                    "Conflicting earlier Transpiler remains completely intact after LiteralCache rollback");
                FakeLiteralTestHarness.ProdTargetShader(null, false);
            } finally {
                hLit2.UnpatchAll(hLit2.Id);
                hFirst2.UnpatchAll(hFirst2.Id);
                SpirePokerLiteralCacheAdapter.ResetForTests();
            }

            // 3d. Partial failure rollback isolation without affecting sibling adapters
            Harmony h = new Harmony("sts2perf.sp.litcache." + Guid.NewGuid().ToString("N"));
            try {
                FakeLiteralTestHarness.SiblingCalls = 0;
                PatchRegistry reg = new PatchRegistry(h);
                MethodInfo mSib = typeof(FakeLiteralTestHarness).GetMethod("SiblingTarget", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mSibPost = typeof(FakeLiteralTestHarness).GetMethod("SiblingPostfix", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mOk = typeof(FakeLiteralTestHarness).GetMethod("SampleTargetOk", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mBad = typeof(FakeLiteralTestHarness).GetMethod("DeformedMissingGlow", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mTrans = typeof(FakeLiteralTestHarness).GetMethod("TranspileSampleTint", BindingFlags.Public | BindingFlags.Static);

                bool sibOk = reg.InstallAdapter("SpirePoker.Sibling", delegate(List<AppliedHarmonyPatch> applied) {
                    return reg.TryPatchExact("SpirePoker.Sibling", "SiblingTarget", mSib, true, typeof(void), Type.EmptyTypes, null, mSibPost, null, applied)
                        ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
                });
                Assert(sibOk, "Sibling adapter installed cleanly");

                bool litGroupOk = reg.InstallAdapter("SpirePoker.LitRollback", delegate(List<AppliedHarmonyPatch> applied) {
                    if (!reg.TryTranspile("SpirePoker.LitRollback", "SampleOk", mOk, mTrans, applied)) return AdapterInstallResult.Failed;
                    if (!reg.TryTranspile("SpirePoker.LitRollback", "DeformedBad", mBad, mTrans, applied)) return AdapterInstallResult.Failed;
                    return AdapterInstallResult.Completed;
                });
                Assert(!litGroupOk, "Literal cache group must return false when 2nd target fails validation");
                Assert(Harmony.GetPatchInfo(mOk) == null || Harmony.GetPatchInfo(mOk).Transpilers.Count == 0,
                    "Previously transpiled SampleTargetOk rolled back cleanly on group failure");
                FakeLiteralTestHarness.SiblingTarget();
                Assert(FakeLiteralTestHarness.SiblingCalls == 11,
                    "Sibling adapter remains completely unaffected after LiteralCache rollback (calls=" + FakeLiteralTestHarness.SiblingCalls + ")");
            } finally {
                h.UnpatchAll(h.Id);
            }

            // 4. Optional local live-DLL IL + Harmony re-composition verification against installed SpirePoker.dll
            string spDll = ResolveWorkshopModDll("SpirePoker.Literals", @"3820170031\SpirePoker.dll");
            if (File.Exists(spDll)) {
                Assembly spAsm = Assembly.LoadFrom(spDll);
                FieldInfo fSpecs = typeof(SpirePokerLiteralCacheAdapter).GetField("TargetSpecs", BindingFlags.NonPublic | BindingFlags.Static);
                SpirePokerLiteralTargetSpec[] specs = fSpecs.GetValue(null) as SpirePokerLiteralTargetSpec[];
                Assert(specs != null && specs.Length == 7, "7 TargetSpecs declared");
                MethodInfo mResolve = typeof(SpirePokerLiteralCacheAdapter).GetMethod("ResolveTargetMethod", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mSynergyTick = null;
                int totalSites = 0;
                for (int i = 0; i < specs.Length; i++) {
                    object[] args = new object[] { spAsm, specs[i], null };
                    MethodInfo target = mResolve.Invoke(null, args) as MethodInfo;
                    Assert(target != null, "Live SpirePoker.dll target resolved: " + specs[i].TypeName + "." + specs[i].MethodName + " (" + args[2] + ")");
                    if (specs[i].TypeName == "SpirePoker.Ui.SynergyButton" && specs[i].MethodName == "Tick") {
                        mSynergyTick = target;
                    }
                    List<CodeInstruction> origIl = PatchProcessor.GetOriginalInstructions(target);
                    List<CodeInstruction> outIl = SpirePokerLiteralCacheAdapter.RewriteLiteralInstructions(origIl, specs[i].Rules, snImp, npImp, snGet, npGet, cRefs);
                    Assert(outIl.Count == origIl.Count, "Live SpirePoker.dll IL rewrite length preserved for " + specs[i].TypeName + "." + specs[i].MethodName);
                    for (int r = 0; r < specs[i].Rules.Length; r++) {
                        totalSites += specs[i].Rules[r].ExpectedCount;
                    }
                }
                Assert(totalSites == 16, "Verified all 16 literal rewrite sites & consumers against real SpirePoker.dll");

                // Live Harmony re-composition reproduction on real SpirePoker.Ui.SynergyButton.Tick
                Harmony hSp = new Harmony("sts2perf.sp.realcoexist." + Guid.NewGuid().ToString("N"));
                Harmony hSpExt = new Harmony("sts2perf.sp.realcoexist.ext." + Guid.NewGuid().ToString("N"));
                try {
                    CompatConfig.ResetDefaults();
                    SpirePokerLiteralCacheAdapter.ResetForTests();
                    PatchRegistry regSp = new PatchRegistry(hSp);
                    SpirePokerLiteralCacheAdapter.TryInstall(spAsm, regSp);
                    SpirePokerLiteralCacheStats stLive = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                    Assert(stLive.Installed && stLive.StatusTag == "Active" && stLive.PatchedMethods == 7 && stLive.RewrittenSites == 16,
                        "Live SpirePoker.dll TryInstall active (m=" + stLive.PatchedMethods + ", s=" + stLive.RewrittenSites + ")");

                    hSpExt.Patch(mSynergyTick, null, null, new HarmonyMethod(mExtReplace));
                    Patches tickInfo = Harmony.GetPatchInfo(mSynergyTick);
                    Assert(tickInfo != null && tickInfo.Owners.Contains(hSpExt.Id),
                        "Live SynergyButton.Tick allows higher-priority conflicting Transpiler during Harmony re-composition");
                    SpirePokerLiteralCacheStats stLivePartial = SpirePokerLiteralCacheAdapter.GetStatsSnapshot();
                    Assert(stLivePartial.Installed && stLivePartial.PatchedMethods == 6 && stLivePartial.RewrittenSites == 13 && stLivePartial.StatusTag == "Partial(Skipped:1)",
                        "Live SynergyButton.Tick skip yields exact 6/7 methods & 13/16 sites (got st=" + stLivePartial.StatusTag + ", m=" + stLivePartial.PatchedMethods + ", s=" + stLivePartial.RewrittenSites + ")");
                } finally {
                    hSpExt.UnpatchAll(hSpExt.Id);
                    hSp.UnpatchAll(hSp.Id);
                    SpirePokerLiteralCacheAdapter.ResetForTests();
                    CompatConfig.ResetDefaults();
                }

                Console.WriteLine("[INFO] Verified all 7 methods, 16 rewrite sites/consumers & live SynergyButton.Tick coexistence against real SpirePoker.dll IL.");
            }
        }

        private static double _impactClock;
        private static int _impactWaitCalls;
        private static Task _impactTimer;

        private static bool MockImpactClock(ref double __result) {
            __result = _impactClock;
            _impactClock += 0.05;
            return false;
        }

        private static bool MockImpactFastMode(ref bool __result) {
            __result = true;
            return false;
        }

        private static bool MockImpactTimer(ref Task __result) {
            _impactWaitCalls++;
            __result = _impactTimer;
            return false;
        }

        private static bool SuppressImpactLog() { return false; }

        private static bool CallsHook(List<CodeInstruction> instructions, string name) {
            foreach (CodeInstruction instruction in instructions) {
                MethodInfo method = instruction.operand as MethodInfo;
                if (method != null && method.DeclaringType == typeof(SpirePokerRuntimeAdapter) && method.Name == name) return true;
            }
            return false;
        }

        private static void TestSpirePokerRuntime() {
            CompatConfig.ResetDefaults();
            Harmony dummyHarmony = new Harmony("sts2perf.sp.runtime.unverified");
            PatchRegistry unverifiedRegistry = new PatchRegistry(dummyHarmony);
            SpirePokerRuntimeAdapter.TryInstall(typeof(Program).Assembly, unverifiedRegistry);
            string unverifiedSummary = unverifiedRegistry.BuildStatusSummary();
            Assert(unverifiedSummary.Contains("ActiveHooks=0") &&
                   unverifiedSummary.Contains("Events(Unsup=3,"),
                "Missing target methods should skip each feature independently: " + unverifiedSummary);

            string path = ResolveWorkshopModDll("SpirePokerRuntime", @"3820170031\SpirePoker.dll");
            if (string.IsNullOrEmpty(path)) return;
            Assembly live = Assembly.LoadFrom(path);

            const BindingFlags staticAny = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type playFx = live.GetType("SpirePoker.Ui.PlayFx", true);
            Type frames = live.GetType("SpirePoker.Ui.CardFrames", true);
            Type synergy = live.GetType("SpirePoker.Ui.SynergyButton", true);
            MethodInfo wait = playFx.GetMethod("WaitForImpact", staticAny);
            Harmony mocks = new Harmony("sts2perf.sp.runtime.mocks");
            Harmony production = new Harmony("sts2perf.sp.runtime.production");
            SpirePokerLiteralCacheAdapter.SuppressGodotLogForTests = true;
            try {
                mocks.Patch(playFx.GetMethod("Now", staticAny), new HarmonyMethod(typeof(Program).GetMethod("MockImpactClock", staticAny)));
                mocks.Patch(playFx.GetMethod("get_Fast", staticAny), new HarmonyMethod(typeof(Program).GetMethod("MockImpactFastMode", staticAny)));
                mocks.Patch(playFx.GetMethod("GameWait", staticAny), new HarmonyMethod(typeof(Program).GetMethod("MockImpactTimer", staticAny)));
                mocks.Patch(playFx.GetMethod("LogOnce", staticAny), new HarmonyMethod(typeof(Program).GetMethod("SuppressImpactLog", staticAny)));

                CompatConfig.ResetDefaults();
                SpirePokerLiteralCacheAdapter.ResetForTests();
                PatchRegistry registry = new PatchRegistry(production);
                SpirePokerLiteralCacheAdapter.TryInstall(live, registry);
                SpirePokerRuntimeAdapter.TryInstall(live, registry);
                Assert(CallsHook(PatchProcessor.GetCurrentInstructions(frames.GetMethod("Attach", staticAny)), "RegisterModelChanged"),
                    "Actual CardFrames.Attach tracks only its ModelChanged subscription");
                Assert(CallsHook(PatchProcessor.GetCurrentInstructions(frames.GetMethod("AfterReload", staticAny)), "QueueRecheck"),
                    "Actual CardFrames.AfterReload coalesces deferred refresh");
                Assert(CallsHook(PatchProcessor.GetCurrentInstructions(synergy.GetMethod("Tick", staticAny)), "ShouldSkipIdleGlow"),
                    "Actual SynergyButton preserves literal-cache rewrites and skips repeated idle shader writes");
                Assert(SpirePokerLiteralCacheAdapter.GetStatsSnapshot().RewrittenSites == 16,
                    "The three new narrow adapters preserve all 16 literal sites");
                VerifySpirePokerAttachmentAndGlow();

                var impacts = (Dictionary<CardModel, double>)playFx.GetField("_impactAt", staticAny).GetValue(null);
                Type cardType = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.Cards.StrikeRegent", true);
                CardModel card = (CardModel)RuntimeHelpers.GetUninitializedObject(cardType);
                _impactClock = 0;
                _impactWaitCalls = 0;
                _impactTimer = Task.CompletedTask;
                impacts.Add(card, 1.0);
                ((Task)wait.Invoke(null, new object[] { card })).GetAwaiter().GetResult();
                Assert(_impactWaitCalls == 1 && !impacts.ContainsKey(card) && (int)playFx.GetField("_waiting", staticAny).GetValue(null) == 0,
                    "Actual SpirePoker async IL breaks after one skipped timer and runs its original cleanup");

                TaskCompletionSource<bool> timer = new TaskCompletionSource<bool>();
                _impactClock = 0;
                _impactWaitCalls = 0;
                _impactTimer = timer.Task;
                impacts.Add(card, 1.0);
                Task pending = (Task)wait.Invoke(null, new object[] { card });
                Assert(!pending.IsCompleted && _impactWaitCalls == 1, "Normal timer genuinely yields");
                _impactClock = 1.0;
                timer.SetResult(true);
                pending.GetAwaiter().GetResult();
                Assert(!impacts.ContainsKey(card), "Normal timer still runs original cleanup");
                string verLabel = live.ManifestModule.ModuleVersionId.ToString();
                Console.WriteLine("[INFO] Real SpirePoker " + verLabel + " Harmony verification: timer, card frame callbacks and idle glow");
            } finally {
                production.UnpatchAll(production.Id);
                mocks.UnpatchAll(mocks.Id);
                SpirePokerLiteralCacheAdapter.ResetForTests();
                SpirePokerLiteralCacheAdapter.SuppressGodotLogForTests = false;
                CompatConfig.ResetDefaults();
                _impactTimer = null;
            }
        }

        private sealed class FrameCallbackProbe {
            public void Changed(CardModel model) {}
            public void Recheck() {}
        }

        private static void VerifySpirePokerAttachmentAndGlow() {
            const BindingFlags staticAny = BindingFlags.Static | BindingFlags.NonPublic;
            Type adapter = typeof(SpirePokerRuntimeAdapter);
            Type nodeType = typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard);
            var node = (MegaCrit.Sts2.Core.Nodes.Cards.NCard)RuntimeHelpers.GetUninitializedObject(nodeType);
            GC.SuppressFinalize(node);
            var external = new FrameCallbackProbe();
            var oldAttachment = new FrameCallbackProbe();
            var newAttachment = new FrameCallbackProbe();
            Action<CardModel> externalHandler = external.Changed;
            node.ModelChanged += externalHandler;
            MethodInfo register = adapter.GetMethod("RegisterModelChanged", staticAny);
            MethodInfo retire = adapter.GetMethod("BeforeNodeRemoved", staticAny);
            MethodInfo queue = adapter.GetMethod("TryBeginRecheck", staticAny);
            MethodInfo enter = adapter.GetMethod("BeforeDeferredRefresh", staticAny);
            register.Invoke(null, new object[] { node, new Action<CardModel>(oldAttachment.Changed) });
            Action oldCheck = oldAttachment.Recheck;
            Assert((bool)queue.Invoke(null, new object[] { oldCheck, null }) &&
                   !(bool)queue.Invoke(null, new object[] { oldCheck, null }), "Back-to-back rechecks share one pending slot");
            retire.Invoke(null, new object[] { node });
            register.Invoke(null, new object[] { node, new Action<CardModel>(newAttachment.Changed) });
            Action newCheck = newAttachment.Recheck;
            Assert((bool)queue.Invoke(null, new object[] { newCheck, null }) &&
                   !(bool)enter.Invoke(null, new object[] { oldAttachment }) &&
                   !(bool)queue.Invoke(null, new object[] { newCheck, null }),
                   "Old callbacks cannot run or clear a pending refresh for the reused card");
            Assert((bool)enter.Invoke(null, new object[] { newAttachment }) &&
                   (bool)queue.Invoke(null, new object[] { newCheck, null }), "Executing the current refresh frees its own pending slot");
            retire.Invoke(null, new object[] { node });
            // Reflection GetValue on NCard would run Godot-backed static initialization offline.
            FieldInfo modelChanged = nodeType.GetField("ModelChanged", BindingFlags.Instance | BindingFlags.NonPublic);
            DynamicMethod readEvent = new DynamicMethod("ReadModelChanged", typeof(Action<CardModel>), new[] { nodeType }, nodeType, true);
            ILGenerator emit = readEvent.GetILGenerator();
            emit.Emit(OpCodes.Ldarg_0);
            emit.Emit(OpCodes.Ldfld, modelChanged);
            emit.Emit(OpCodes.Ret);
            var read = (Func<MegaCrit.Sts2.Core.Nodes.Cards.NCard, Action<CardModel>>)readEvent.CreateDelegate(typeof(Func<MegaCrit.Sts2.Core.Nodes.Cards.NCard, Action<CardModel>>));
            Assert(Equals(read(node), externalHandler), "Detach removes only its own ModelChanged handler");
            node.ModelChanged -= externalHandler;

            Type materialType = typeof(Godot.ShaderMaterial);
            object material = RuntimeHelpers.GetUninitializedObject(materialType);
            object replacement = RuntimeHelpers.GetUninitializedObject(materialType);
            GC.SuppressFinalize(material);
            GC.SuppressFinalize(replacement);
            MethodInfo skip = adapter.GetMethod("ShouldSkipIdleGlow", staticAny);
            MethodInfo written = adapter.GetMethod("RememberIdleGlow", staticAny);
            object[] idle = new object[] { material, 0f, -1f };
            Assert(!(bool)skip.Invoke(null, idle), "First idle frame still writes");
            written.Invoke(null, idle);
            Assert((bool)skip.Invoke(null, idle) &&
                   !(bool)skip.Invoke(null, new object[] { replacement, 0f, -1f }),
                   "Only repeated writes to the same idle material are skipped");
            written.Invoke(null, idle);
            Assert(!(bool)skip.Invoke(null, new object[] { material, 0f, 0.5f }) &&
                   !(bool)skip.Invoke(null, idle), "A pulse invalidates the previous idle write");
        }

        private sealed class FakeRegentHighlightAccessor : IRegentHighlightTestAccessor {
            public bool TryReadHolderCardState(object holder, out object cardNode, out object modelObj, out Type cardType, out bool currentVisible, out Action<bool> setVisible) {
                FakeRegentScopeNs.FakeHandHolder h = holder as FakeRegentScopeNs.FakeHandHolder;
                if (h == null || h.CardNode == null || h.CardNode.Model == null) {
                    cardNode = null;
                    modelObj = null;
                    cardType = null;
                    currentVisible = false;
                    setVisible = null;
                    return false;
                }
                FakeRegentScopeNs.FakeCardNode cn = h.CardNode;
                cardNode = cn;
                modelObj = cn.Model;
                cardType = cn.Model;
                currentVisible = cn.HighlightVisible;
                setVisible = delegate(bool v) { cn.HighlightVisible = v; };
                return true;
            }

            public bool TryReadCardTransitionState(object cardNode, object incomingModel, out bool sameModel, out Type incomingType, out bool highlightValid, out Action<bool> setVisible) {
                FakeRegentScopeNs.FakeCardNode cn = cardNode as FakeRegentScopeNs.FakeCardNode;
                Type inc = incomingModel as Type;
                if (cn == null) {
                    sameModel = true;
                    incomingType = null;
                    highlightValid = false;
                    setVisible = null;
                    return false;
                }
                sameModel = object.ReferenceEquals(cn.Model, inc);
                incomingType = inc;
                highlightValid = true;
                setVisible = delegate(bool v) { cn.HighlightVisible = v; };
                return true;
            }

            public bool TryReadCardHighlightState(object cardNode, out bool highlightValid, out Action<bool> setVisible) {
                FakeRegentScopeNs.FakeCardNode cn = cardNode as FakeRegentScopeNs.FakeCardNode;
                if (cn == null) {
                    highlightValid = false;
                    setVisible = null;
                    return false;
                }
                highlightValid = true;
                setVisible = delegate(bool v) { cn.HighlightVisible = v; };
                return true;
            }
        }

        private static void TestRegentEmptyFontAndHighlightScope() {
            RegentScopeAdapter.SuppressGodotLogForTests = true;
            try {
                TestRegentEmptyFontAndHighlightScopeCore();
            } finally {
                RegentScopeAdapter.SuppressGodotLogForTests = false;
                RegentScopeAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestRegentEmptyFontAndHighlightScopeCore() {
            Assembly testAsm = typeof(FakeRegentScopeNs.FontReplacementRegistry).Assembly;
            string ns = typeof(FakeRegentScopeNs.FontReplacementRegistry).Namespace;
            Type fakeCardType = typeof(FakeRegentScopeNs.FakeCardNode);
            Type fakeHolderType = typeof(FakeRegentScopeNs.FakeHandHolder);
            IRegentHighlightTestAccessor acc = new FakeRegentHighlightAccessor();

            // 1. When _loaded == false, TryInstallInternal MUST wait and NOT trigger EnsureLoaded prematurely
            FakeRegentScopeNs.Harness.ResetAll(fontLoaded: false, fontEntries: 0, frameLoaded: false);
            CompatConfig.ResetDefaults();
            CompatConfig.ApplyExternalValues("TestRegentScope", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
            RegentScopeAdapter.ResetForTests();
            Harmony hWait = new Harmony("sts2perf.regent.wait." + Guid.NewGuid().ToString("N"));
            try {
                PatchRegistry regWait = new PatchRegistry(hWait);
                bool any = RegentScopeAdapter.TryInstallInternal(testAsm, regWait, ns, fakeCardType, fakeHolderType, null, acc, 0);
                Assert(!any, "Must not install while _loaded is false");
                Assert(FakeRegentScopeNs.Harness.FontEnsureLoadInvocations == 0 && FakeRegentScopeNs.Harness.FrameEnsureLoadInvocations == 0,
                    "Must NOT invoke EnsureLoaded() prematurely before mod initializes");
                Assert(RegentScopeAdapter.GetEmptyFontStatsSnapshot().StatusTag == "WaitingForInit" &&
                       RegentScopeAdapter.GetHighlightStatsSnapshot().StatusTag == "WaitingForInit",
                    "StatusTag reflects WaitingForInit cleanly");
            } finally {
                hWait.UnpatchAll(hWait.Id);
            }

            // 2. Active EmptyFont + HighlightScope with real 0Harmony + sibling preservation + model switching + pooled reuse + later Transpiler coexistence
            FakeRegentScopeNs.Harness.ResetAll(fontLoaded: true, fontEntries: 0, frameLoaded: true);
            FakeRegentScopeNs.Harness.MountFakeRegentEntries();
            Harmony hFakeRegent = new Harmony("regentCardsAnimeRework");
            Harmony hSibling = new Harmony("sts2perf.regent.sibling." + Guid.NewGuid().ToString("N"));
            Harmony hPerf = new Harmony("sts2perf.regent.perf." + Guid.NewGuid().ToString("N"));
            Harmony hAfterTrans = new Harmony("sts2perf.regent.aftertrans." + Guid.NewGuid().ToString("N"));
            try {
                MethodInfo mNCardVis = fakeCardType.GetMethod("UpdateVisuals");
                MethodInfo mNCardEnter = fakeCardType.GetMethod("_EnterTree");
                MethodInfo mNCardExit = fakeCardType.GetMethod("_ExitTree");
                MethodInfo mNCardFreed = fakeCardType.GetMethod("OnFreedToPool");

                MethodInfo mFPVis = typeof(FakeRegentScopeNs.FontPatch).GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mFPEnter = typeof(FakeRegentScopeNs.FontPatch).GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mFPExit = typeof(FakeRegentScopeNs.FontPatch).GetMethod("ExitTreePrefix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mFPFreed = typeof(FakeRegentScopeNs.FontPatch).GetMethod("FreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static);

                MethodInfo mHolderUpdate = fakeHolderType.GetMethod("UpdateCard");
                MethodInfo mHolderHover = fakeHolderType.GetMethod("DoCardHoverEffects");
                MethodInfo mHolderUnfocus = fakeHolderType.GetMethod("OnUnfocus");

                MethodInfo mHPostUpdate = typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandUpdateCardPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mHPostHover = typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandDoCardHoverEffectsPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mHPostUnfocus = typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandOnUnfocusPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mHApply = typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("ApplyPlayableHighlight", BindingFlags.NonPublic | BindingFlags.Static);

                // Mount same-priority sibling BEFORE Regent (index 0) and Regent's own patches onto FakeCardNode & FakeHandHolder
                MethodInfo mSibPost = typeof(FakeRegentScopeNs.Harness).GetMethod("SiblingVisualsPostfix", BindingFlags.Public | BindingFlags.Static);
                hSibling.Patch(mNCardVis, null, new HarmonyMethod(mSibPost));
                hFakeRegent.Patch(mNCardVis, null, new HarmonyMethod(mFPVis));
                hFakeRegent.Patch(mNCardEnter, null, new HarmonyMethod(mFPEnter));
                hFakeRegent.Patch(mNCardExit, new HarmonyMethod(mFPExit), null);
                hFakeRegent.Patch(mNCardFreed, new HarmonyMethod(mFPFreed), null);
                hFakeRegent.Patch(mHolderUpdate, null, new HarmonyMethod(mHPostUpdate));
                hFakeRegent.Patch(mHolderHover, null, new HarmonyMethod(mHPostHover));
                hFakeRegent.Patch(mHolderUnfocus, null, new HarmonyMethod(mHPostUnfocus));

                CompatConfig.ResetDefaults();
                CompatConfig.ApplyExternalValues("TestRegentScope", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
                RegentScopeAdapter.ResetForTests();
                PatchRegistry regPerf = new PatchRegistry(hPerf);

                bool installed = RegentScopeAdapter.TryInstallInternal(testAsm, regPerf, ns, fakeCardType, fakeHolderType, null, acc, Thread.CurrentThread.ManagedThreadId);
                Assert(installed, "RegentScopeAdapter installed cleanly on fake Regent harness");

                RegentEmptyFontScopeStats fs = RegentScopeAdapter.GetEmptyFontStatsSnapshot();
                RegentHighlightScopeStats hs = RegentScopeAdapter.GetHighlightStatsSnapshot();
                Assert(fs.Installed && fs.StatusTag == "Active(ApplierBypass)" && fs.ObservedFontEntryCount == 0,
                    "EmptyFontScope active (st=" + fs.StatusTag + ")");
                Assert(hs.Installed && hs.StatusTag == "Active(2cards)" && hs.RegisteredCardCount == 2 && hs.HighlightVisibleEntryCount == 0,
                    "HighlightScope active for 2 registered cards (st=" + hs.StatusTag + ")");

                // NCard patch chain MUST remain completely untouched (both hSibling and hFakeRegent intact in exact order)
                Patches visPatches = Harmony.GetPatchInfo(mNCardVis);
                Assert(visPatches != null && visPatches.Postfixes.Count == 2 &&
                       visPatches.Postfixes[0].owner == hSibling.Id &&
                       visPatches.Postfixes[1].owner == hFakeRegent.Id,
                    "Cut A leaves NCard Harmony patch chain, owners, and same-priority order untouched");

                // 2a. Sibling postfix on NCard.UpdateVisuals runs, while FontRuntimeApplier Apply/ApplyImmediate/Release are completely skipped across 200+ Tier-1 JIT iterations
                FakeRegentScopeNs.FakeCardNode card1 = new FakeRegentScopeNs.FakeCardNode {
                    Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard),
                    HighlightVisible = true
                };
                for (int r = 0; r < 200; r++) {
                    card1._EnterTree();
                    card1.UpdateVisuals(MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand, MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.Normal);
                    FakeRegentScopeNs.FontRuntimeApplier.ApplyImmediate(card1);
                    card1._ExitTree();
                    card1.OnFreedToPool();
                }
                Assert(FakeRegentScopeNs.Harness.FontApplyCalls == 0 && FakeRegentScopeNs.Harness.FontReleaseCalls == 0,
                    "All empty-font FontRuntimeApplier entry points skipped in .NET 9 Release without JIT inlining (apply=" + FakeRegentScopeNs.Harness.FontApplyCalls + ", rel=" + FakeRegentScopeNs.Harness.FontReleaseCalls + ")");
                Assert(FakeRegentScopeNs.Harness.SiblingVisualCalls == 200,
                    "Sibling postfix on NCard.UpdateVisuals still runs all 200 times");

                // 2b. Unregistered card skips ApplyPlayableHighlight completely and preserves external Visible=false
                FakeRegentScopeNs.FakeCardNode silentExternallyHidden = new FakeRegentScopeNs.FakeCardNode {
                    Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard),
                    HighlightVisible = false // e.g. hidden by another mod
                };
                FakeRegentScopeNs.FakeHandHolder holder = new FakeRegentScopeNs.FakeHandHolder { CardNode = silentExternallyHidden };
                holder.UpdateCard();
                holder.DoCardHoverEffects(true);
                holder.OnUnfocus();
                Assert(FakeRegentScopeNs.Harness.ApplyPlayableCalls == 0 && FakeRegentScopeNs.Harness.CanPlayReevalCalls == 0,
                    "Unregistered card skipped ApplyPlayableHighlight & CanPlay re-eval across UpdateCard/Hover/Unfocus");
                Assert(!silentExternallyHidden.HighlightVisible,
                    "Never clobbers another mod's HighlightVisible=false on unregistered cards");

                // 2c. GPT Blocker 1 exact repro: Registered card goes Visible: true -> false (unplayable),
                //     then switches to Unregistered card -> BEFORE holder.UpdateCard() runs, sibling mod hides new card's HighlightVisible=false -> MUST stay false!
                FakeRegentScopeNs.FakeCardNode pooledCard = new FakeRegentScopeNs.FakeCardNode {
                    Model = typeof(FakeRegentScopeNs.RegisteredSovereignBlade),
                    HighlightVisible = true
                };
                holder.CardNode = pooledCard;
                holder.Playable = false;
                holder.UpdateCard(); // registered card hit -> hides Visible=false
                Assert(FakeRegentScopeNs.Harness.ApplyPlayableCalls == 1 && !pooledCard.HighlightVisible,
                    "Registered unplayable card passes through and hides HighlightVisible");

                // Switch model to unregistered card, then BEFORE UpdateCard, sibling sets HighlightVisible=false
                pooledCard.Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard);
                Assert(pooledCard.HighlightVisible, "set_Model boundary restored BeforeVisible=true before new card callbacks");
                pooledCard.HighlightVisible = false; // sibling hides new unregistered card!
                holder.UpdateCard();
                holder.DoCardHoverEffects(true);
                holder.OnUnfocus();
                Assert(!pooledCard.HighlightVisible && FakeRegentScopeNs.Harness.ApplyPlayableCalls == 1,
                    "Blocker 1 fixed: sibling's HighlightVisible=false on new card is preserved after UpdateCard/Hover/Unfocus");

                // 2d. No-sibling model switch + playable/unplayable + red/gold + hover/unfocus + REAL pool reuse
                pooledCard.HighlightVisible = true;
                pooledCard.Model = typeof(FakeRegentScopeNs.RegisteredSovereignBlade);
                holder.Playable = false;
                holder.UpdateCard(); // hits -> sets Visible=false
                Assert(!pooledCard.HighlightVisible && FakeRegentScopeNs.Harness.ApplyPlayableCalls == 2, "Unplayable registered hides again");
                holder.Playable = true;
                holder.ShouldGlowGold = true;
                holder.UpdateCard(); // playable + gold -> sets Visible=true & gold modulate
                Assert(pooledCard.HighlightVisible && pooledCard.HighlightModulate == "gold",
                    "Registered card transitions unplayable->playable with gold glow cleanly");
                holder.Playable = false;
                holder.ShouldGlowGold = false;
                holder.ShouldGlowRed = false;
                holder.UpdateCard(); // back to Visible=false

                // Switch in-place with NO sibling interference -> restores true immediately, then vanilla runs gold/red & skips Regent 200x
                pooledCard.Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard);
                Assert(pooledCard.HighlightVisible, "No-sibling model switch restores pre-Regent HighlightVisible=true cleanly at set_Model");
                int callsBefore200 = FakeRegentScopeNs.Harness.ApplyPlayableCalls;
                holder.Playable = true;
                holder.ShouldGlowRed = true;
                for (int r = 0; r < 200; r++) {
                    holder.UpdateCard();
                }
                Assert(FakeRegentScopeNs.Harness.ApplyPlayableCalls == callsBefore200 && pooledCard.HighlightModulate == "red",
                    "200 repeated updates preserve vanilla red highlight without running or JIT-inlining ApplyPlayableHighlight");
                holder.ShouldGlowRed = false;

                // True pooled reuse cycle: Registered hides Visible -> OnFreedToPool -> OnReturnedFromPool -> Unregistered (with & without sibling)
                pooledCard.HighlightVisible = true;
                pooledCard.Model = typeof(FakeRegentScopeNs.RegisteredSovereignBlade);
                holder.Playable = false;
                holder.UpdateCard(); // sets Visible=false
                Assert(!pooledCard.HighlightVisible, "Registered card hid Visible prior to pooling");
                pooledCard.OnFreedToPool();
                Assert(pooledCard.HighlightVisible, "OnFreedToPool release boundary restores BeforeVisible while old owner releases node");
                pooledCard.OnReturnedFromPool();
                Assert(pooledCard.HighlightVisible && pooledCard.HighlightModulate == "playableColor",
                    "OnReturnedFromPool preserves pre-Regent HighlightVisible=true alongside vanilla Modulate reset");
                // Rebind pooled node to unregistered card + red highlight (no sibling interference)
                pooledCard.Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard);
                holder.Playable = true;
                holder.ShouldGlowRed = true;
                holder.UpdateCard();
                Assert(pooledCard.HighlightVisible && pooledCard.HighlightModulate == "red",
                    "Pooled node bound to unregistered card shows vanilla red highlight");
                holder.Playable = false;
                holder.ShouldGlowRed = false;

                // GPT 830355CC Blocker 1 exact repro: sibling Postfix on OnReturnedFromPool hides HighlightVisible=false!
                // Case A: normal OnFreedToPool -> OnReturnedFromPool with sibling Postfix hiding HighlightVisible=false
                // Case B: direct OnReturnedFromPool (without OnFreedToPool) with sibling Postfix hiding HighlightVisible=false
                MethodInfo mNCardRetPool = fakeCardType.GetMethod("OnReturnedFromPool");
                MethodInfo mSibPoolHide = typeof(FakeRegentScopeNs.Harness).GetMethod("SiblingPoolReturnHidePostfix", BindingFlags.Public | BindingFlags.Static);
                hSibling.Patch(mNCardRetPool, null, new HarmonyMethod(mSibPoolHide));

                pooledCard.HighlightVisible = true;
                pooledCard.Model = typeof(FakeRegentScopeNs.RegisteredSovereignBlade);
                holder.Playable = false;
                holder.UpdateCard(); // sets Visible=false
                Assert(!pooledCard.HighlightVisible, "Registered card hid Visible prior to pooling (sibling pool test)");
                pooledCard.OnFreedToPool();
                pooledCard.OnReturnedFromPool();
                Assert(!pooledCard.HighlightVisible,
                    "Blocker 1 fixed (OnFreedToPool->OnReturnedFromPool): sibling Postfix HighlightVisible=false on OnReturnedFromPool is NOT overwritten");
                pooledCard.Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard);
                holder.UpdateCard();
                Assert(!pooledCard.HighlightVisible,
                    "After rebind + UpdateCard, sibling OnReturnedFromPool Postfix HighlightVisible=false stays preserved");

                // Case B: direct OnReturnedFromPool without prior OnFreedToPool
                pooledCard.HighlightVisible = true;
                pooledCard.Model = typeof(FakeRegentScopeNs.RegisteredSovereignBlade);
                holder.Playable = false;
                holder.UpdateCard(); // Visible=false, HasPendingRestore=true
                pooledCard.OnReturnedFromPool(); // OnReturnedFromPool Prefix clears old state BEFORE sibling Postfix runs
                Assert(!pooledCard.HighlightVisible,
                    "Blocker 1 fixed (direct OnReturnedFromPool): sibling Postfix HighlightVisible=false is NOT overwritten");
                pooledCard.Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard);
                holder.UpdateCard();
                Assert(!pooledCard.HighlightVisible,
                    "After direct OnReturnedFromPool + UpdateCard, sibling HighlightVisible=false stays preserved");

                // GPT 830355CC Blocker 2 exact check: verify zero OpCodes.Newobj in lifecycle fast-path hooks
                // and verify 0 B allocated across 30,000 warmed calls when _pendingRestoreCount == 0 AND when another card has pending restore.
                MethodInfo[] zeroAllocHooks = new MethodInfo[] {
                    typeof(RegentScopeAdapter).GetMethod("OnCardModelSettingPrefix", BindingFlags.NonPublic | BindingFlags.Static),
                    typeof(RegentScopeAdapter).GetMethod("OnCardFreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static),
                    typeof(RegentScopeAdapter).GetMethod("OnCardReturnedFromPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static),
                    typeof(RegentScopeAdapter).GetMethod("RestoreAtPoolReleasePrefix", BindingFlags.NonPublic | BindingFlags.Static)
                };
                for (int hi = 0; hi < zeroAllocHooks.Length; hi++) {
                    List<CodeInstruction> hookIl = PatchProcessor.GetOriginalInstructions(zeroAllocHooks[hi]);
                    for (int ii = 0; ii < hookIl.Count; ii++) {
                        Assert(hookIl[ii].opcode != System.Reflection.Emit.OpCodes.Newobj,
                            "Zero heap allocation/closure check: hook " + zeroAllocHooks[hi].Name + " must contain zero OpCodes.Newobj");
                    }
                }

                // Warm up and measure 30,000 calls with _pendingRestoreCount == 0
                FakeRegentScopeNs.FakeCardNode allocProbe = new FakeRegentScopeNs.FakeCardNode {
                    Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard),
                    HighlightVisible = true
                };
                Type m1 = typeof(FakeRegentScopeNs.UnregisteredSilentCard);
                Type m2 = typeof(FakeRegentScopeNs.FakeCardNode);
                for (int w = 0; w < 2000; w++) {
                    allocProbe.Model = (w & 1) == 0 ? m1 : m2;
                    allocProbe.OnReturnedFromPool();
                }
                GC.GetAllocatedBytesForCurrentThread();
                long allocBeforeZero1 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 30000; k++) {
                    allocProbe.Model = (k & 1) == 0 ? m1 : m2;
                    allocProbe.OnReturnedFromPool();
                }
                long allocDeltaZero1 = GC.GetAllocatedBytesForCurrentThread() - allocBeforeZero1;
                long allocBeforeZero2 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 30000; k++) {
                    allocProbe.Model = (k & 1) == 0 ? m1 : m2;
                    allocProbe.OnReturnedFromPool();
                }
                long allocDeltaZero2 = GC.GetAllocatedBytesForCurrentThread() - allocBeforeZero2;

                // Now keep another card in pending-restore state (_pendingRestoreCount > 0) while probing untouched card!
                pooledCard.HighlightVisible = true;
                pooledCard.Model = typeof(FakeRegentScopeNs.RegisteredSovereignBlade);
                holder.Playable = false;
                holder.UpdateCard(); // sets _pendingRestoreCount > 0 on pooledCard
                long allocBeforeOther = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 30000; k++) {
                    allocProbe.Model = (k & 1) == 0 ? m1 : m2;
                    allocProbe.OnReturnedFromPool();
                }
                long allocDeltaOther = GC.GetAllocatedBytesForCurrentThread() - allocBeforeOther;
                Console.WriteLine("[INFO] RegentScope 30k alloc probe: zero1=" + allocDeltaZero1 + " B, zero2=" + allocDeltaZero2 + " B, otherPending=" + allocDeltaOther + " B");
                Assert(allocDeltaZero2 == 0 && allocDeltaOther == 0 && allocDeltaZero1 < 256,
                    "30,000x set_Model + OnReturnedFromPool fast-path must allocate 0 B steady-state (zero1=" + allocDeltaZero1 + ", zero2=" + allocDeltaZero2 + ", otherPending=" + allocDeltaOther + ")");
                pooledCard.OnFreedToPool();

                // 2e. Harmony re-composition compatibility: later Priority.First Transpiler on NCard.UpdateVisuals and ApplyPlayableHighlight
                MethodInfo mAfterT = typeof(FakeRegentScopeNs.Harness).GetMethod("LaterBenignTranspiler", BindingFlags.Public | BindingFlags.Static);
                hAfterTrans.Patch(mNCardVis, null, null, new HarmonyMethod(mAfterT));
                hAfterTrans.Patch(mHApply, null, null, new HarmonyMethod(mAfterT));
                Assert(Harmony.GetPatchInfo(mNCardVis).Owners.Contains(hAfterTrans.Id) && Harmony.GetPatchInfo(mHApply).Owners.Contains(hAfterTrans.Id),
                    "Later Transpilers compose cleanly on both FakeCardNode.UpdateVisuals and ApplyPlayableHighlight");
                card1.UpdateVisuals(MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand, MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.Normal);
                Assert(FakeRegentScopeNs.Harness.FontApplyCalls == 0 && FakeRegentScopeNs.Harness.SiblingVisualCalls == 201,
                    "EmptyFontScope stays clean and sibling postfix still runs after Harmony re-composition");
            } finally {
                hAfterTrans.UnpatchAll(hAfterTrans.Id);
                hPerf.UnpatchAll(hPerf.Id);
                hSibling.UnpatchAll(hSibling.Id);
                hFakeRegent.UnpatchAll(hFakeRegent.Id);
            }

            // 3. Non-empty font registry (add-on pack) or pending versions skips Cut A while keeping Cut B independent & active!
            FakeRegentScopeNs.Harness.ResetAll(fontLoaded: true, fontEntries: 2, frameLoaded: true);
            FakeRegentScopeNs.Harness.MountFakeRegentEntries();
            Harmony hFakeRegent2 = new Harmony("regentCardsAnimeRework");
            Harmony hPerf2 = new Harmony("sts2perf.regent.perf2." + Guid.NewGuid().ToString("N"));
            try {
                MethodInfo mNCardVis = fakeCardType.GetMethod("UpdateVisuals");
                MethodInfo mNCardEnter = fakeCardType.GetMethod("_EnterTree");
                MethodInfo mNCardExit = fakeCardType.GetMethod("_ExitTree");
                MethodInfo mNCardFreed = fakeCardType.GetMethod("OnFreedToPool");
                hFakeRegent2.Patch(mNCardVis, null, new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent2.Patch(mNCardEnter, null, new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent2.Patch(mNCardExit, new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("ExitTreePrefix", BindingFlags.NonPublic | BindingFlags.Static)), null);
                hFakeRegent2.Patch(mNCardFreed, new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("FreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static)), null);

                hFakeRegent2.Patch(fakeHolderType.GetMethod("UpdateCard"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandUpdateCardPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent2.Patch(fakeHolderType.GetMethod("DoCardHoverEffects"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandDoCardHoverEffectsPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent2.Patch(fakeHolderType.GetMethod("OnUnfocus"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandOnUnfocusPostfix", BindingFlags.NonPublic | BindingFlags.Static)));

                CompatConfig.ResetDefaults();
                CompatConfig.ApplyExternalValues("TestRegentScope", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
                RegentScopeAdapter.ResetForTests();
                RegentScopeAdapter.TryInstallInternal(testAsm, new PatchRegistry(hPerf2), ns, fakeCardType, fakeHolderType, null, acc, Thread.CurrentThread.ManagedThreadId);

                RegentEmptyFontScopeStats fsNonEmpty = RegentScopeAdapter.GetEmptyFontStatsSnapshot();
                RegentHighlightScopeStats hsNonEmpty = RegentScopeAdapter.GetHighlightStatsSnapshot();
                Assert(!fsNonEmpty.Installed && fsNonEmpty.StatusTag.StartsWith("Skipped(NonEmptyFontRegistry"),
                    "Cut A skips cleanly when FontReplacementRegistry has entries (st=" + fsNonEmpty.StatusTag + ")");
                Assert(hsNonEmpty.Installed && hsNonEmpty.StatusTag == "Active(2cards)",
                    "Cut B stays independently active even when Cut A skips (st=" + hsNonEmpty.StatusTag + ")");

                FakeRegentScopeNs.FakeCardNode c = new FakeRegentScopeNs.FakeCardNode { Model = typeof(FakeRegentScopeNs.UnregisteredSilentCard) };
                c.UpdateVisuals(MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand, MegaCrit.Sts2.Core.Entities.Cards.CardPreviewMode.Normal);
                Assert(FakeRegentScopeNs.Harness.FontApplyCalls == 1, "Non-empty font registry still runs FontRuntimeApplier.Apply");
            } finally {
                hPerf2.UnpatchAll(hPerf2.Id);
                hFakeRegent2.UnpatchAll(hFakeRegent2.Id);
            }

            // 3b. Cut B skips cleanly (walks original path) when HighlightVisible != null entries exist
            FakeRegentScopeNs.Harness.ResetAll(fontLoaded: true, fontEntries: 0, frameLoaded: true);
            FakeRegentScopeNs.Harness.MountFakeRegentWithVisibleOverride();
            Harmony hFakeRegent3 = new Harmony("regentCardsAnimeRework");
            Harmony hPerf3 = new Harmony("sts2perf.regent.perf3." + Guid.NewGuid().ToString("N"));
            try {
                hFakeRegent3.Patch(fakeCardType.GetMethod("UpdateVisuals"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent3.Patch(fakeCardType.GetMethod("_EnterTree"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent3.Patch(fakeCardType.GetMethod("_ExitTree"), new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("ExitTreePrefix", BindingFlags.NonPublic | BindingFlags.Static)), null);
                hFakeRegent3.Patch(fakeCardType.GetMethod("OnFreedToPool"), new HarmonyMethod(typeof(FakeRegentScopeNs.FontPatch).GetMethod("FreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static)), null);
                hFakeRegent3.Patch(fakeHolderType.GetMethod("UpdateCard"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandUpdateCardPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent3.Patch(fakeHolderType.GetMethod("DoCardHoverEffects"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandDoCardHoverEffectsPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hFakeRegent3.Patch(fakeHolderType.GetMethod("OnUnfocus"), null, new HarmonyMethod(typeof(FakeRegentScopeNs.HandHighlightPatch).GetMethod("HandOnUnfocusPostfix", BindingFlags.NonPublic | BindingFlags.Static)));

                CompatConfig.ResetDefaults();
                CompatConfig.ApplyExternalValues("TestRegentScope", true, true, true, true, true, false, false, false, false, false, true, false, false, false, false, false, false);
                RegentScopeAdapter.ResetForTests();
                RegentScopeAdapter.TryInstallInternal(testAsm, new PatchRegistry(hPerf3), ns, fakeCardType, fakeHolderType, null, acc, Thread.CurrentThread.ManagedThreadId);
                RegentHighlightScopeStats hsOv = RegentScopeAdapter.GetHighlightStatsSnapshot();
                Assert(!hsOv.Installed && hsOv.StatusTag.StartsWith("Skipped(HighlightVisibleOverridePresent"),
                    "Cut B conservatively skips when HighlightVisible override entries exist (st=" + hsOv.StatusTag + ")");
            } finally {
                hPerf3.UnpatchAll(hPerf3.Id);
                hFakeRegent3.UnpatchAll(hFakeRegent3.Id);
            }

            // 4. Optional live-DLL inspection in the selected Workshop
            string regentDll = ResolveWorkshopModDll("Regent.Registry", @"3747626664\RegentCardsAnimeRework.dll");
            if (File.Exists(regentDll)) {
                Assembly regAsm = Assembly.LoadFrom(regentDll);
                Type fRegType = regAsm.GetType("regentCardsAnimeRework.FontReplacementRegistry", false);
                Type frRegType = regAsm.GetType("regentCardsAnimeRework.FrameReplacementRegistry", false);
                Type fPatchType = regAsm.GetType("regentCardsAnimeRework.FontPatch", false);
                Type applierType = regAsm.GetType("regentCardsAnimeRework.FontRuntimeApplier", false);
                Type hlPatchType = regAsm.GetType("regentCardsAnimeRework.HandHighlightPatch", false);
                Assert(fRegType != null && frRegType != null && fPatchType != null && applierType != null && hlPatchType != null,
                    "Resolved all RegentCardsAnimeRework target types");

                Assert(fRegType.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static) != null &&
                       fRegType.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static) != null &&
                       frRegType.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static) != null &&
                       frRegType.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static) != null &&
                       applierType.GetField("PendingVersions", BindingFlags.NonPublic | BindingFlags.Static) != null,
                    "Verified all private registry/pending fields on real RegentCardsAnimeRework.dll");

                MethodInfo mRealApplyFont = applierType.GetMethod("Apply", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard) }, null);
                MethodInfo mRealApplyImmFont = applierType.GetMethod("ApplyImmediate", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard) }, null);
                MethodInfo mRealRelFont = applierType.GetMethod("Release", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard) }, null);
                MethodInfo mRealApplyCore = applierType.GetMethod("ApplyCore", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard) }, null);
                MethodInfo mRealTextCtrls = applierType.GetMethod("TextControls", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard) }, null);
                string ilReason;
                Assert(RegentScopeAdapter.VerifyFontApplierEntryMethod(mRealApplyFont, mRealApplyCore, null, out ilReason),
                    "Real FontRuntimeApplier.Apply EH+IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifyFontApplierEntryMethod(mRealApplyImmFont, mRealApplyCore, null, out ilReason),
                    "Real FontRuntimeApplier.ApplyImmediate EH+IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifyFontApplierEntryMethod(mRealRelFont, mRealTextCtrls, null, out ilReason),
                    "Real FontRuntimeApplier.Release EH+IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    fPatchType.GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealApplyFont, null, out ilReason), "Real FontPatch.UpdateVisualsPostfix IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    fPatchType.GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealApplyFont, null, out ilReason), "Real FontPatch.EnterTreePostfix IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    fPatchType.GetMethod("ExitTreePrefix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealRelFont, null, out ilReason), "Real FontPatch.ExitTreePrefix IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    fPatchType.GetMethod("FreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealRelFont, null, out ilReason), "Real FontPatch.FreedToPoolPrefix IL verified: " + ilReason);

                MethodInfo mRealApplyHl = hlPatchType.GetMethod("ApplyPlayableHighlight", BindingFlags.NonPublic | BindingFlags.Static);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    hlPatchType.GetMethod("HandUpdateCardPostfix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealApplyHl, null, out ilReason), "Real HandUpdateCardPostfix IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    hlPatchType.GetMethod("HandDoCardHoverEffectsPostfix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealApplyHl, null, out ilReason), "Real HandDoCardHoverEffectsPostfix IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifySingleForwardingIl(
                    hlPatchType.GetMethod("HandOnUnfocusPostfix", BindingFlags.NonPublic | BindingFlags.Static),
                    mRealApplyHl, null, out ilReason), "Real HandOnUnfocusPostfix IL verified: " + ilReason);
                Assert(RegentScopeAdapter.VerifyApplyPlayableHighlightIl(
                    mRealApplyHl, frRegType, hlPatchType, null, out ilReason), "Real ApplyPlayableHighlight IL verified: " + ilReason);

                Console.WriteLine("[INFO] Verified real RegentCardsAnimeRework.dll (v1.1.1) FontPatch & HandHighlightPatch IL morphologies.");
            }
        }

        private static void AssertNoLockAcquisition(object syncObj, Action action, string label) {
            bool completed = false;
            Exception workerErr = null;
            lock (syncObj) {
                Task t = Task.Run(delegate {
                    try {
                        action();
                    } catch (Exception ex) {
                        workerErr = ex;
                    }
                });
                completed = t.Wait(1500);
            }
            Assert(completed, label + " must skip lock acquisition when idle");
            if (workerErr != null) {
                throw new Exception(label + " threw unexpectedly: " + workerErr.Message, workerErr);
            }
        }

        private static void TestIdleCleanupAsyncPumpAndConfigToggle() {
            CompatConfig.ResetDefaults();
            CombatPerfTelemetry.ResetP2ForTests();
            try {
                // 1. Both CombatPerfTelemetry and SharedVisualPreload disabled (default): neither queue lock is entered when empty.
                Assert(!CompatConfig.EnableCombatPerfTelemetry && !CompatConfig.EnableSharedVisualPreload,
                    "Default config keeps both async pump consumers disabled");
                AssertNoLockAcquisition(CombatPerfTelemetry.P1AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "P1 async drain while both disabled and empty");
                AssertNoLockAcquisition(CombatPerfTelemetry.P2AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "P2 async drain while both disabled and empty");

                // 2. Enable CombatPerfTelemetry alone (SharedVisualPreload stays false): empty skips P1/P2 locks; queued task still drains.
                CompatConfig.ApplyExternalValues(
                    "TestP1Only", true, true, true, true, true,
                    false, true, true, false, false, true, true,
                    true, false, false, false, false, true
                );
                Assert(CompatConfig.EnableCombatPerfTelemetry && !CompatConfig.EnableSharedVisualPreload,
                    "Only CombatPerfTelemetry is enabled");
                AssertNoLockAcquisition(CombatPerfTelemetry.P1AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "P1 empty queue skips P1 lock even when P1 enabled");
                AssertNoLockAcquisition(CombatPerfTelemetry.P2AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "P1-only mode skips P2 lock when P2 disabled and empty");

                int tok = CombatPerfTelemetry.OnP1CombatSetupStart("IDLE_TEST_1");
                CombatPerfTelemetry.OnP1CombatSetupEnd(tok);
                int endTok = CombatPerfTelemetry.OnP1CombatEndBegin();
                Assert(endTok == tok && CombatPerfTelemetry.CurrentPhase == CombatWindowPhase.CombatTransition,
                    "P1 entered CombatTransition");
                TaskCompletionSource<int> p1Tcs = new TaskCompletionSource<int>();
                CombatPerfTelemetry.ObserveP1CombatEndTask(p1Tcs.Task, endTok);

                // Simulate BaseLib config change disabling CombatPerfTelemetry BEFORE async completion arrives.
                CompatConfig.ApplyExternalValues(
                    "TestP1DisabledMidFlight", true, true, true, true, true,
                    false, true, true, false, false, true, true,
                    false, false, false, false, false, false
                );
                p1Tcs.SetResult(0);
                CombatPerfTelemetry.DrainPendingAsyncCompletions();
                Assert(CombatPerfTelemetry.CurrentPhase == CombatWindowPhase.Unknown,
                    "Queued/late P1 completion still drains after config turns CombatPerfTelemetry off");
                AssertNoLockAcquisition(CombatPerfTelemetry.P1AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "Drained P1 queue returns to lock-free idle");

                // 3. Enable SharedVisualPreload alone + late completion after config disables it.
                CompatConfig.ApplyExternalValues(
                    "TestP2Only", true, true, true, true, true,
                    true, true, true, false, false, true, true,
                    false, false, false, false, false, false
                );
                Assert(SharedVisualPreloadManager.IsActive && !CompatConfig.EnableCombatPerfTelemetry,
                    "Only SharedVisualPreload is active");
                AssertNoLockAcquisition(CombatPerfTelemetry.P1AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "P2-only mode skips P1 lock when empty");
                AssertNoLockAcquisition(CombatPerfTelemetry.P2AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "P2 empty queue skips P2 lock before card gen");

                // Prepare P2 combat window and queue an incomplete card-gen task, then disable via BaseLib config before completion.
                CombatState fakeState = (CombatState)RuntimeHelpers.GetUninitializedObject(typeof(CombatState));
                CardModel fakeCard = (CardModel)RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
                CombatPerfTelemetry.OnP2CombatSetUp(fakeState);
                TaskCompletionSource<int> p2Tcs = new TaskCompletionSource<int>();
                CombatPerfTelemetry.OnP2CardGeneratedTask(fakeCard, p2Tcs.Task, null);
                long prevStale = CombatPerfTelemetry.P2AsyncGenStaleSkippedCount;

                CompatConfig.ApplyExternalValues(
                    "TestP2DisabledMidFlight", true, true, true, true, true,
                    false, true, true, false, false, true, true,
                    false, false, false, false, false, false
                );
                p2Tcs.SetResult(1);
                CombatPerfTelemetry.OnP2CombatEndTransitionBegin();
                CombatPerfTelemetry.DrainPendingAsyncCompletions();
                Assert(CombatPerfTelemetry.P2AsyncGenStaleSkippedCount == prevStale + 1L,
                    "Late P2 card-gen completion still drains and marks stale after config disables SharedVisualPreload");
                AssertNoLockAcquisition(CombatPerfTelemetry.P2AsyncLockForTest, delegate {
                    CombatPerfTelemetry.DrainPendingAsyncCompletions();
                }, "Drained P2 queue returns to lock-free idle");

                // 4. Coordinator cleanup when disabled mid-session preserves generation invalidation, memory release, and engine settlement.
                FakeSharedPreloadHost host = new FakeSharedPreloadHost();
                host.Existing.Add("res://a.png");
                host.Existing.Add("res://b.png");
                SharedVisualPreloadCoordinator coord = new SharedVisualPreloadCoordinator(host, 2, 16, 16, 2, 5.0, 0.0001);
                Assert(!coord.HasPendingCleanupWork, "Fresh coordinator has no cleanup work");
                Assert(coord.EnqueueCandidate("res://a.png") && coord.EnqueueCandidate("res://b.png"), "Candidates enqueued");
                Assert(coord.HasPendingCleanupWork, "Queued candidates mark pending cleanup work");
                coord.PumpFrame(false); // Submits res://a.png & res://b.png as InProgress
                host.Statuses["res://a.png"] = SharedPreloadStatus.Loaded;
                coord.PumpFrame(false); // Moves a.png to ready and claims it into RetainedList; b.png remains InProgress

                int genBeforeDisable = coord.CurrentGeneration;
                coord.DrainWhenDisabledBounded(false); // Invalidates gen, releases retained a.png, leaves b.png in draining
                SharedPreloadSnapshot midSnap = coord.GetSnapshot();
                Assert(coord.CurrentGeneration == genBeforeDisable + 1 && midSnap.RetainedCount == 0 && midSnap.RetainedBytes == 0L,
                    "Disabled cleanup invalidates generation and releases retained resources");
                Assert(midSnap.DrainingCount == 1 && coord.HasPendingCleanupWork,
                    "In-flight engine request remains tracked for settlement after disable");

                host.Statuses["res://b.png"] = SharedPreloadStatus.Loaded;
                coord.DrainWhenDisabledBounded(false);
                SharedPreloadSnapshot endSnap = coord.GetSnapshot();
                Assert(endSnap.DrainedCount == 1 && endSnap.DrainingCount == 0 && !coord.HasPendingCleanupWork,
                    "All disabled draining requests settle cleanly to idle");
            } finally {
                CombatPerfTelemetry.ResetP2ForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestIdleCleanupQuickRestartUiEdgeAndInvalidation() {
            CompatConfig.ResetDefaults();
            HasRunSaveCache cache = new HasRunSaveCache(10000000L);
            QuickRestartIdleState idleState = default(QuickRestartIdleState);
            QuickRestartScopeState scope = default(QuickRestartScopeState);
            object owner = new object();
            int tid = Thread.CurrentThread.ManagedThreadId;

            try {
                // 1. Consecutive UI idle frames invalidate only once on idle entry (keeping progress bar check separate).
                Assert(idleState.ShouldInvalidateOnUiIdle(), "First idle entry triggers one cache invalidation");
                cache.Invalidate();
                for (int i = 0; i < 60; i++) {
                    Assert(!idleState.ShouldInvalidateOnUiIdle(), "Consecutive idle frame #" + i + " must skip repeated cache invalidation");
                }
                Assert(cache.Invalidations == 1L, "Repeated idle frames keep invalidations at 1");

                // 2. Active hold populates cache; releasing (cancel) invalidates once on idle re-entry, then stays quiet.
                idleState.MarkUiHoldActive();
                scope.UiHoldDepth = 1;
                scope.CanRestartUiDepth = 1;
                Assert(scope.AllowUiCache(tid, false, true), "Active UI hold allows cache");

                bool val;
                long genHold;
                Assert(!cache.TryGet(1000L, true, owner, 1, out val, out genHold), "Initial hold read misses");
                cache.CommitRefresh(true, true, false, owner, 1, genHold, 1005L);
                long genHit;
                Assert(cache.TryGet(1010L, true, owner, 1, out val, out genHit) && val, "Second hold read hits");

                scope.UiHoldDepth = 0;
                scope.CanRestartUiDepth = 0;
                Assert(idleState.ShouldInvalidateOnUiIdle(), "Canceling hold transitions to idle and invalidates once");
                cache.Invalidate();
                Assert(!idleState.ShouldInvalidateOnUiIdle(), "Second frame after hold cancel does not re-invalidate");
                Assert(cache.Invalidations == 2L, "Invalidations incremented once for hold->idle transition");
                Assert(!cache.TryGet(1020L, true, owner, 1, out val, out genHit), "Cache entry is cleared after hold->idle invalidation");

                // 3. Explicit save/load/delete/switch/restart invalidation advances generation and blocks stale commit.
                idleState.MarkUiHoldActive();
                long genMiss;
                Assert(!cache.TryGet(2000L, true, owner, 1, out val, out genMiss), "Miss starts refresh at genMiss");
                cache.Invalidate(); // Simulates SaveRun / LoadRunSave / DeleteCurrentRun / SwitchProfileId / RestartRoomAsync
                cache.CommitRefresh(true, true, false, owner, 1, genMiss, 2005L);
                Assert(!cache.TryGet(2010L, true, owner, 1, out val, out genHit), "Stale query result cannot write back after invalidation");

                // 4. Production QuickRestartAdapter idle state + Diagnostics QrIdleSkip gate (OFF skips counter, ON increments counter).
                QuickRestartAdapter.ResetIdleStateForTest();
                long baseAdapterInv = QuickRestartAdapter.CacheInvalidations;
                long baseQrSkip = Diagnostics.QrIdleSkipCountForTest;
                Assert(!CompatConfig.EnableBasicDiagnostics, "Basic diagnostics default false");
                Assert(!QuickRestartAdapter.EvaluateHoldProcessActive(false, false), "Production idle check returns false");
                for (int j = 0; j < 20; j++) {
                    Assert(!QuickRestartAdapter.EvaluateHoldProcessActive(false, false), "Repeated production idle #" + j);
                }
                Assert(QuickRestartAdapter.CacheInvalidations == baseAdapterInv + 1L,
                    "Production idle entry invalidates once and skips repeated invalidations");
                Assert(Diagnostics.QrIdleSkipCountForTest == baseQrSkip,
                    "Production QrIdleSkip skipped when BasicDiagnostics disabled");

                Assert(QuickRestartAdapter.EvaluateHoldProcessActive(true, false), "Production active hold returns true");
                Assert(!QuickRestartAdapter.EvaluateHoldProcessActive(false, false), "Hold release enters idle and invalidates once");
                Assert(QuickRestartAdapter.CacheInvalidations == baseAdapterInv + 2L,
                    "Hold->idle transition advances CacheInvalidations by 1");

                // EnableBasicDiagnostics=true turns QrIdleSkip back on.
                CompatConfig.ApplyExternalValues(
                    "TestQrDiagOn", true, true, true, true, true,
                    false, true, true, false, false, true, true,
                    true, false, false, false, false, false
                );
                Assert(!QuickRestartAdapter.EvaluateHoldProcessActive(false, false), "Production idle with diag=true");
                Assert(Diagnostics.QrIdleSkipCountForTest == baseQrSkip + 1L,
                    "QrIdleSkip increments when BasicDiagnostics is enabled");
                QuickRestartAdapter.ResetIdleStateForTest();
            } finally {
                QuickRestartAdapter.ResetIdleStateForTest();
                CompatConfig.ResetDefaults();
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference BuildDeadWeakReferenceForTest() {
            return new WeakReference(new object());
        }

        private static Assembly BuildCollectibleDummyAssembly(string name, out WeakReference alcWeakRef) {
            AssemblyLoadContext alc = new AssemblyLoadContext(name, true);
            alcWeakRef = new WeakReference(alc);
            AssemblyName an = new AssemblyName(name);
            AssemblyBuilder ab = AssemblyBuilder.DefineDynamicAssembly(an, AssemblyBuilderAccess.RunAndCollect);
            // Keep collectible ALC reference separate: verify both standard collectible ALC load and WeakReference semantics.
            alc.Unload();
            return ab;
        }

        private static void TestIdleCleanupDeferredInstallLockSkipAndRetry() {
            CompatConfig.ResetDefaults();
            RegentScopeAdapter.SuppressGodotLogForTests = true;
            try {
                // 1. PatchCoordinator skips _sync when queue empty, deduplicates back-to-back loads, and respects WeakReference.
                PatchCoordinator coord = new PatchCoordinator(new MockPatchBackend());
                AssertNoLockAcquisition(coord.SyncLockForTest, delegate {
                    List<Assembly> empty = coord.DrainPendingAssemblies();
                    Assert(empty == null, "Empty coordinator drain returns null");
                }, "PatchCoordinator.DrainPendingAssemblies when empty");

                WeakReference unusedAlcRef;
                Assembly dyn1 = BuildCollectibleDummyAssembly("IdleDynA_" + Guid.NewGuid().ToString("N"), out unusedAlcRef);
                Assembly dyn2 = BuildCollectibleDummyAssembly("IdleDynB_" + Guid.NewGuid().ToString("N"), out unusedAlcRef);
                coord.EnqueueAssemblyLoad(dyn1);
                coord.EnqueueAssemblyLoad(dyn2);
                coord.EnqueueAssemblyLoad(dyn1); // Duplicate must still dedup

                List<Assembly> drained = coord.DrainPendingAssemblies();
                Assert(drained != null && drained.Count == 2 && object.ReferenceEquals(drained[0], dyn1) && object.ReferenceEquals(drained[1], dyn2),
                    "Coordinator drains multiple queued assemblies in arrival order without duplicates");
                AssertNoLockAcquisition(coord.SyncLockForTest, delegate {
                    Assert(coord.DrainPendingAssemblies() == null, "Coordinator skips lock immediately after draining");
                }, "PatchCoordinator.DrainPendingAssemblies after drain");

                // 2. Dead WeakReference in shared Regent deferred helper clears cleanly and stops taking locks.
                object fakeSync = new object();
                WeakReference deadWr = BuildDeadWeakReferenceForTest();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                int deadCallbacks = 0;
                PatchRegistry helperReg = new PatchRegistry(new Harmony("sts2perf.idle.deferred." + Guid.NewGuid().ToString("N")));
                bool deadResult = RegentCommon.TryCompleteDeferredAssemblyInstall(fakeSync, ref deadWr, helperReg, delegate(Assembly a, PatchRegistry r) {
                    deadCallbacks++;
                    return true;
                });
                Assert(!deadResult && deadCallbacks == 0 && deadWr == null,
                    "Dead WeakReference clears deferred slot cleanly without invoking install");

                // 3. Regent adapters skip LifecycleSync lock when Regent is absent or deferred slot is empty.
                RegentScopeAdapter.ResetForTests();
                RegentPortraitAdapter.ResetForTests();
                RegentTextAndTinyCardAdapter.ResetForTests();

                AssertNoLockAcquisition(RegentScopeAdapter.LifecycleSyncForTest, delegate {
                    Assert(!RegentScopeAdapter.TryCompleteDeferredInstall(helperReg), "Scope returns false when not pending");
                }, "RegentScopeAdapter.TryCompleteDeferredInstall when empty");
                AssertNoLockAcquisition(RegentPortraitAdapter.LifecycleSyncForTest, delegate {
                    Assert(!RegentPortraitAdapter.TryCompleteDeferredInstall(helperReg), "Portrait returns false when not pending");
                }, "RegentPortraitAdapter.TryCompleteDeferredInstall when empty");

                // 4. Regent waiting-for-init sets _deferredAssembly, retries once ready, and clears slot afterward.
                Assembly fakeRegentAsm = typeof(FakeRegentScopeNs.FontReplacementRegistry).Assembly;
                string ns = typeof(FakeRegentScopeNs.FontReplacementRegistry).Namespace;
                Type fakeCardType = typeof(FakeRegentScopeNs.FakeCardNode);
                Type fakeHolderType = typeof(FakeRegentScopeNs.FakeHandHolder);
                FakeRegentScopeNs.Harness.ResetAll(fontLoaded: false, fontEntries: 0, frameLoaded: false);
                bool preInstalled = RegentScopeAdapter.TryInstallInternal(
                    fakeRegentAsm, helperReg, ns, fakeCardType, fakeHolderType, null, new FakeRegentHighlightAccessor(), 0);
                Assert(!preInstalled, "RegentScope waits when _loaded is false");
                // TryCompleteDeferredInstall attempts TryInstall (ns='regentCardsAnimeRework' misses on test assembly and clears _deferredAssembly cleanly)
                bool retried = RegentScopeAdapter.TryCompleteDeferredInstall(helperReg);
                Assert(!retried, "Deferred retry executes and settles on non-matching test assembly");
                AssertNoLockAcquisition(RegentScopeAdapter.LifecycleSyncForTest, delegate {
                    Assert(!RegentScopeAdapter.TryCompleteDeferredInstall(helperReg), "Subsequent call skips lock cleanly");
                }, "RegentScopeAdapter.TryCompleteDeferredInstall after retry cleared");

                // 5. Generic deferred helper verifies waiting -> ready -> completed -> subsequent lock skip end-to-end.
                WeakReference pendingRegent = new WeakReference(fakeRegentAsm);
                bool readyNow = false;
                int installCalls = 0;
                bool firstAttempt = RegentCommon.TryCompleteDeferredAssemblyInstall(fakeSync, ref pendingRegent, helperReg, delegate(Assembly a, PatchRegistry r) {
                    installCalls++;
                    if (!readyNow) return false;
                    Volatile.Write(ref pendingRegent, null);
                    return true;
                });
                Assert(!firstAttempt && installCalls == 1 && pendingRegent != null, "Deferred helper keeps slot while still waiting");
                readyNow = true;
                bool secondAttempt = RegentCommon.TryCompleteDeferredAssemblyInstall(fakeSync, ref pendingRegent, helperReg, delegate(Assembly a, PatchRegistry r) {
                    installCalls++;
                    if (!readyNow) return false;
                    Volatile.Write(ref pendingRegent, null);
                    return true;
                });
                Assert(secondAttempt && installCalls == 2 && pendingRegent == null, "Deferred helper completes retry when ready and clears slot");
                AssertNoLockAcquisition(fakeSync, delegate {
                    Assert(!RegentCommon.TryCompleteDeferredAssemblyInstall(fakeSync, ref pendingRegent, helperReg, delegate(Assembly a, PatchRegistry r) {
                        installCalls++;
                        return true;
                    }), "Cleared slot returns false immediately");
                }, "RegentCommon.TryCompleteDeferredAssemblyInstall after completion");
                Assert(installCalls == 2, "Completed deferred install no longer invokes retry callback");
            } finally {
                RegentScopeAdapter.SuppressGodotLogForTests = false;
                RegentScopeAdapter.ResetForTests();
                RegentPortraitAdapter.ResetForTests();
                RegentTextAndTinyCardAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestRegentFxDemandGate() {
            RegentCommon.SuppressGodotLogForTests = true;
            try {
                // 1. Config default ON, 21-arg vs 22-arg ApplyExternalValues, & override toggle
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableRegentFxDemandGate, "EnableRegentFxDemandGate defaults to true");
                CompatConfig.ApplyExternalValues(
                    "Legacy21", true, true, true, true, true,
                    false, true, true, false, false, true, true, false, false,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableRegentFxDemandGate, "Legacy 21-arg ApplyExternalValues keeps EnableRegentFxDemandGate ON");
                CompatConfig.ApplyExternalValues(
                    "New22Off", true, true, true, true, true,
                    false, true, true, false, false, true, true, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(!CompatConfig.EnableRegentFxDemandGate, "22-arg ApplyExternalValues disables EnableRegentFxDemandGate when false");
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableRegentFxDemandGate, "ResetDefaults restores EnableRegentFxDemandGate to true");
                int app, ign;
                CompatConfig.ApplyConfigLines(new string[] { "EnableRegentFxDemandGate=false" }, out app, out ign);
                Assert(app == 1 && ign == 0 && !CompatConfig.EnableRegentFxDemandGate, "EnableRegentFxDemandGate=false disables demand gate");
                CompatConfig.ResetDefaults();

                // 2. Zero newobj/newarr/box in CanOmitSupermassiveController & IsSupermassiveKnownAbsent
                MethodInfo[] zeroAllocMethods = new MethodInfo[] {
                    typeof(RegentFxAdapter).GetMethod("CanOmitSupermassiveController", BindingFlags.Public | BindingFlags.Static),
                    typeof(RegentFxAdapter).GetMethod("IsSupermassiveKnownAbsent", BindingFlags.NonPublic | BindingFlags.Static),
                    typeof(RegentFxAdapter).GetMethod("ShouldOmitLive", BindingFlags.NonPublic | BindingFlags.Static)
                };
                for (int m = 0; m < zeroAllocMethods.Length; m++) {
                    Assert(zeroAllocMethods[m] != null, "Resolved RegentFxAdapter method #" + m);
                    List<CodeInstruction> gateIl = PatchProcessor.GetOriginalInstructions(zeroAllocMethods[m]);
                    for (int i = 0; i < gateIl.Count; i++) {
                        OpCode op = gateIl[i].opcode;
                        Assert(op != OpCodes.Newobj && op != OpCodes.Newarr && op != OpCodes.Box,
                            "Zero allocation opcode in " + zeroAllocMethods[m].Name + " (found " + op.Name + ")");
                    }
                }

                // 3. Real CardPile + Supermassive type scan verification
                MegaCrit.Sts2.Core.Entities.Cards.CardPile handPile = new MegaCrit.Sts2.Core.Entities.Cards.CardPile(MegaCrit.Sts2.Core.Entities.Cards.PileType.Hand);
                List<CardModel> backingList = handPile.Cards as List<CardModel>;
                Assert(backingList != null, "sts2.dll CardPile.Cards is backed by List<CardModel>");
                Assert(!RegentFxAdapter.IsSupermassiveKnownAbsent(null), "Null CardPile returns false (cannot prove absent)");
                Assert(RegentFxAdapter.IsSupermassiveKnownAbsent(handPile), "Empty CardPile returns true (Supermassive known absent)");

                CardModel nonSuperCard = (CardModel)RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeIronclad));
                backingList.Add(nonSuperCard);
                Assert(RegentFxAdapter.IsSupermassiveKnownAbsent(handPile), "Pile with non-Supermassive card returns true");

                CardModel superCard = (CardModel)RuntimeHelpers.GetUninitializedObject(typeof(MegaCrit.Sts2.Core.Models.Cards.Supermassive));
                backingList.Add(superCard);
                Assert(!RegentFxAdapter.IsSupermassiveKnownAbsent(handPile), "Pile containing Supermassive returns false");

                // 4. Real Workshop RegentFX.dll verification + negative IL mutations + real TryInstall
                string regentFxDll = ResolveWorkshopModDll("Regent.FX", @"3747497501\RegentFX.dll");
                if (File.Exists(regentFxDll)) {
                    Assembly fxAsm = Assembly.LoadFrom(regentFxDll);
                    Type patchType = fxAsm.GetType("RegentFX.Scripts.Patches.SupermassivePatch", false);
                    Type ctrlType = fxAsm.GetType("RegentFX.Scripts.Vfx.SupermassiveController", false);
                    Type entryType = fxAsm.GetType("RegentFX.Scripts.Entry", false);
                    MethodInfo mEnsure = patchType != null ? patchType.GetMethod("EnsureController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
                    MethodInfo mVfxGet = typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom).GetProperty("CombatVfxContainer").GetGetMethod();
                    MethodInfo mIsMe = typeof(MegaCrit.Sts2.Core.Context.LocalContext).GetMethod("IsMe", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(Player) }, null);
                    PropertyInfo prop = entryType == null ? null : entryType.GetProperty("SupermassiveController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo mGetCtrl = prop == null ? null : prop.GetGetMethod(true);
                    Assert(mEnsure != null && ctrlType != null && mVfxGet != null && mIsMe != null && entryType != null,
                        "Resolved real RegentFX.dll SupermassivePatch.EnsureController and dependencies");

                    List<CodeInstruction> liveIl = PatchProcessor.GetOriginalInstructions(mEnsure);
                    int createIdx;
                    string reason;
                    Assert(RegentFxAdapter.VerifyEnsureControllerIl(
                        mEnsure,
                        typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom),
                        typeof(Player),
                        typeof(MegaCrit.Sts2.Core.Nodes.Combat.NCreature),
                        ctrlType,
                        mVfxGet,
                        mIsMe,
                        mGetCtrl,
                        liveIl,
                        out createIdx,
                        out reason),
                        "Real RegentFX.dll EnsureController passes IL guard (createIdx=" + createIdx + ", reason=" + reason + ")");

                    // Negative mutation A: extra newobj
                    List<CodeInstruction> mutExtraNew = new List<CodeInstruction>(liveIl);
                    mutExtraNew.Insert(createIdx, new CodeInstruction(liveIl[createIdx]));
                    int badIdx;
                    Assert(!RegentFxAdapter.VerifyEnsureControllerIl(
                        mEnsure, typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom), typeof(Player), typeof(MegaCrit.Sts2.Core.Nodes.Combat.NCreature), ctrlType,
                        mVfxGet, mIsMe, mGetCtrl, mutExtraNew, out badIdx, out reason),
                        "IL guard rejects duplicate newobj SupermassiveController");

                    // Negative mutation B: alter pre-create ret
                    List<CodeInstruction> mutPreRet = new List<CodeInstruction>(liveIl);
                    mutPreRet[createIdx - 1] = new CodeInstruction(OpCodes.Nop);
                    Assert(!RegentFxAdapter.VerifyEnsureControllerIl(
                        mEnsure, typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom), typeof(Player), typeof(MegaCrit.Sts2.Core.Nodes.Combat.NCreature), ctrlType,
                        mVfxGet, mIsMe, mGetCtrl, mutPreRet, out badIdx, out reason),
                        "IL guard rejects modified pre-create branch/return sequence");

                    if (mGetCtrl == null) {
                        foreach (int delta in new int[] { -16, -15, -13, -10, -4, 3, 8, 9, 10, 11, 13 }) {
                            var corrupt = new List<CodeInstruction>(liveIl);
                            corrupt[createIdx + delta] = new CodeInstruction(OpCodes.Nop);
                            Assert(!RegentFxAdapter.VerifyEnsureControllerIl(
                                mEnsure, typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom), typeof(Player), typeof(MegaCrit.Sts2.Core.Nodes.Combat.NCreature), ctrlType,
                                mVfxGet, mIsMe, null, corrupt, out badIdx, out reason),
                                "Reject damaged player cache at offset " + delta);
                        }
                    }

                    // Real TryInstall on live RegentFX.dll
                    RegentFxAdapter.ResetForTests();
                    Harmony hLiveFx = new Harmony("Sts2PerfCompatFix.Test.LiveRegentFx");
                    PatchRegistry regLiveFx = new PatchRegistry(hLiveFx);
                    try {
                        bool okLive = RegentFxAdapter.TryInstall(fxAsm, regLiveFx);
                        RegentFxDemandGateStats stLive = RegentFxAdapter.GetStatsSnapshot();
                        Assert(okLive && stLive.Installed && stLive.StatusTag == "Active(Transpiled)" && stLive.TranspilerApplyCount == 1,
                            "Real RegentFX.dll installs RegentFxDemandGate cleanly: " + stLive.StatusTag + " / " + stLive.FailureReason);
                        List<CodeInstruction> patched = PatchProcessor.GetCurrentInstructions(mEnsure);
                        int gate = patched.FindIndex(delegate(CodeInstruction x) {
                            MethodInfo mi = x.operand as MethodInfo;
                            return mi != null && mi.DeclaringType == typeof(RegentFxAdapter) && mi.Name == "CanOmitSupermassiveController";
                        });
                        Assert(gate > 0 && (mGetCtrl == null ? IlGuardHelper.IsLdargIndex(patched[gate-1], 0)
                            : IlGuardHelper.IsLdlocIndex(patched[gate-1], 1)), "Gate reads Player from a verified location");
                    } finally {
                        hLiveFx.UnpatchAll(hLiveFx.Id);
                        RegentFxAdapter.ResetForTests();
                    }
                }

                // 5. Pure-managed end-to-end 0Harmony execution test on replica FakeSupermassivePatch.EnsureController
                Type dynamicPatchType = FakeRegentFxNs.FakeSupermassivePatchBuilder.BuildDynamicPatchType();
                MethodInfo dynEnsure = dynamicPatchType.GetMethod("EnsureController", BindingFlags.Public | BindingFlags.Static);
                RegentFxAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
                Harmony hFake = new Harmony("Sts2PerfCompatFix.Test.FakeRegentFx");
                PatchRegistry regFake = new PatchRegistry(hFake);
                try {
                    bool okFake = RegentFxAdapter.TryInstallInternal(
                        dynamicPatchType.Assembly,
                        regFake,
                        dynamicPatchType.FullName,
                        "FakeRegentFxNs.DynamicController",
                        "FakeRegentFxNs.DynamicEntry",
                        typeof(FakeRegentFxNs.FakeCombatRoom),
                        typeof(Player),
                        typeof(FakeRegentFxNs.FakeCreatureNode),
                        null
                    );
                    Assert(okFake && RegentFxAdapter.GetStatsSnapshot().Installed,
                        "FakeSupermassivePatch transpiled cleanly: " + RegentFxAdapter.GetStatsSnapshot().FailureReason);

                    Player dummyPlayer = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
                    FakeRegentFxNs.FakeSupermassivePatchBuilder.ResetState();

                    // Case A: CanOmit == true (Supermassive absent in singleplayer) -> returns null, CtorCalls == 0, OmittedCalls == 1!
                    RegentFxAdapter._testCanOmitOverride = delegate(Player p) { return true; };
                    FakeRegentFxNs.FakeSupermassiveController c1 =
                        (FakeRegentFxNs.FakeSupermassiveController)dynEnsure.Invoke(null, new object[] { dummyPlayer });
                    RegentFxDemandGateStats st1 = RegentFxAdapter.GetStatsSnapshot();
                    Assert(c1 == null && FakeRegentFxNs.FakeSupermassiveController.CtorCalls == 0 && st1.OmittedCalls == 1 && st1.AllowedCreateCalls == 0,
                        "Demand gate omits controller creation when Supermassive is absent");

                    // Case B: CanOmit == false (Supermassive present) -> creates controller, CtorCalls == 1, AllowedCreateCalls == 1!
                    RegentFxAdapter._testCanOmitOverride = delegate(Player p) { return false; };
                    FakeRegentFxNs.FakeSupermassiveController c2 =
                        (FakeRegentFxNs.FakeSupermassiveController)dynEnsure.Invoke(null, new object[] { dummyPlayer });
                    RegentFxDemandGateStats st2 = RegentFxAdapter.GetStatsSnapshot();
                    Assert(c2 != null && c2.Initialized && FakeRegentFxNs.FakeSupermassiveController.CtorCalls == 1 && st2.OmittedCalls == 1 && st2.AllowedCreateCalls == 1,
                        "Demand gate creates and initializes controller when Supermassive is present");

                    // Case C: Subsequent call when controller already cached in Entry -> returns cached c2 BEFORE reaching gate!
                    RegentFxAdapter._testCanOmitOverride = delegate(Player p) { return true; };
                    FakeRegentFxNs.FakeSupermassiveController c3 =
                        (FakeRegentFxNs.FakeSupermassiveController)dynEnsure.Invoke(null, new object[] { dummyPlayer });
                    RegentFxDemandGateStats st3 = RegentFxAdapter.GetStatsSnapshot();
                    Assert(object.ReferenceEquals(c3, c2) && FakeRegentFxNs.FakeSupermassiveController.CtorCalls == 1 && st3.OmittedCalls == 1 && st3.AllowedCreateCalls == 1,
                        "Cached controller is reused directly before demand gate runs");
                } finally {
                    hFake.UnpatchAll(hFake.Id);
                    RegentFxAdapter.ResetForTests();
                    CompatConfig.ResetDefaults();
                }
            } finally {
                RegentCommon.SuppressGodotLogForTests = false;
                RegentFxAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }
    }
}

namespace FakeRegentFxNs {
    using System;
    using System.Reflection;
    using System.Reflection.Emit;
    using System.Runtime.CompilerServices;
    using MegaCrit.Sts2.Core.Entities.Players;

    public sealed class FakeCreatureNode { }

    public sealed class FakeCombatRoom {
        public static FakeCombatRoom Instance = new FakeCombatRoom();
        public object CombatVfxContainer {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get { return this; }
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public FakeCreatureNode GetCreatureNode(Player p) {
            return new FakeCreatureNode();
        }
    }

    public class FakeSupermassiveController {
        public static int CtorCalls;
        public bool Initialized;
        [MethodImpl(MethodImplOptions.NoInlining)]
        public FakeSupermassiveController() {
            CtorCalls++;
        }
        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Initialize(FakeCreatureNode node, Player player) {
            Initialized = true;
        }
    }

    public static class FakeEntry {
        public static FakeSupermassiveController SupermassiveController {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get;
            [MethodImpl(MethodImplOptions.NoInlining)]
            set;
        }
    }

    internal static class FakeSupermassivePatchBuilder {
        private static Type _cachedPatchType;

        public static void ResetState() {
            FakeEntry.SupermassiveController = null;
            FakeSupermassiveController.CtorCalls = 0;
        }

        public static Type BuildDynamicPatchType() {
            if (_cachedPatchType != null) return _cachedPatchType;

            AssemblyName an = new AssemblyName("FakeRegentFxDynamicAsm");
            AssemblyBuilder ab = AssemblyBuilder.DefineDynamicAssembly(an, AssemblyBuilderAccess.Run);
            ModuleBuilder mb = ab.DefineDynamicModule("MainModule");

            // Define Entry wrapper inside the same dynamic assembly so regentFxAssembly.GetType resolves all 3 types directly
            TypeBuilder entryTb = mb.DefineType("FakeRegentFxNs.DynamicEntry", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            PropertyBuilder entryProp = entryTb.DefineProperty("SupermassiveController", PropertyAttributes.None, typeof(FakeSupermassiveController), Type.EmptyTypes);
            MethodBuilder getEntry = entryTb.DefineMethod(
                "get_SupermassiveController",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(FakeSupermassiveController),
                Type.EmptyTypes
            );
            ILGenerator getIl = getEntry.GetILGenerator();
            getIl.Emit(OpCodes.Call, typeof(FakeEntry).GetProperty("SupermassiveController").GetGetMethod());
            getIl.Emit(OpCodes.Ret);
            MethodBuilder setEntry = entryTb.DefineMethod(
                "set_SupermassiveController",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.HideBySig,
                typeof(void),
                new Type[] { typeof(FakeSupermassiveController) }
            );
            ILGenerator setIl = setEntry.GetILGenerator();
            setIl.Emit(OpCodes.Ldarg_0);
            setIl.Emit(OpCodes.Call, typeof(FakeEntry).GetProperty("SupermassiveController").GetSetMethod());
            setIl.Emit(OpCodes.Ret);
            entryProp.SetGetMethod(getEntry);
            entryProp.SetSetMethod(setEntry);
            Type dynEntryType = entryTb.CreateType();

            // Define Controller subclass inside the same dynamic assembly
            TypeBuilder ctrlTb = mb.DefineType(
                "FakeRegentFxNs.DynamicController",
                TypeAttributes.Public | TypeAttributes.Sealed,
                typeof(FakeSupermassiveController)
            );
            ConstructorBuilder ctrlCtor = ctrlTb.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
            ILGenerator ctorIl = ctrlCtor.GetILGenerator();
            ctorIl.Emit(OpCodes.Ldarg_0);
            ctorIl.Emit(OpCodes.Call, typeof(FakeSupermassiveController).GetConstructor(Type.EmptyTypes));
            ctorIl.Emit(OpCodes.Ret);
            Type dynCtrlType = ctrlTb.CreateType();

            TypeBuilder tb = mb.DefineType("FakeRegentFxNs.DynamicSupermassivePatch", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed);
            MethodBuilder ensure = tb.DefineMethod(
                "EnsureController",
                MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                dynCtrlType,
                new Type[] { typeof(Player) }
            );

            ILGenerator il = ensure.GetILGenerator();
            il.DeclareLocal(typeof(FakeCombatRoom));            // loc.0
            il.DeclareLocal(typeof(Player));                    // loc.1
            il.DeclareLocal(typeof(FakeCreatureNode));          // loc.2
            il.DeclareLocal(dynCtrlType);                       // loc.3

            MethodInfo getCtrl = dynEntryType.GetProperty("SupermassiveController").GetGetMethod();
            MethodInfo setCtrl = dynEntryType.GetProperty("SupermassiveController").GetSetMethod();
            FieldInfo roomInst = typeof(FakeCombatRoom).GetField("Instance");
            MethodInfo getNode = typeof(FakeCombatRoom).GetMethod("GetCreatureNode");
            MethodInfo getVfx = typeof(FakeCombatRoom).GetProperty("CombatVfxContainer").GetGetMethod();
            ConstructorInfo dynCtor = dynCtrlType.GetConstructor(Type.EmptyTypes);
            MethodInfo initCtrl = typeof(FakeSupermassiveController).GetMethod("Initialize");

            Label lblNoExisting = il.DefineLabel();
            Label lblCreate = il.DefineLabel();

            // if (DynamicEntry.SupermassiveController != null) return (DynamicController)DynamicEntry.SupermassiveController;
            il.Emit(OpCodes.Call, getCtrl);
            il.Emit(OpCodes.Brfalse_S, lblNoExisting);
            il.Emit(OpCodes.Call, getCtrl);
            il.Emit(OpCodes.Castclass, dynCtrlType);
            il.Emit(OpCodes.Ret);

            // loc.0 = FakeCombatRoom.Instance; loc.1 = preferredPlayer; loc.2 = loc.0.GetCreatureNode(loc.1);
            il.MarkLabel(lblNoExisting);
            il.Emit(OpCodes.Ldsfld, roomInst);
            il.Emit(OpCodes.Stloc_0);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Stloc_1);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Callvirt, getNode);
            il.Emit(OpCodes.Stloc_2);

            // Exact pre-create sequence: ldloc.0; callvirt get_CombatVfxContainer; brtrue.s lblCreate; ldnull; ret;
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Callvirt, getVfx);
            il.Emit(OpCodes.Brtrue_S, lblCreate);
            il.Emit(OpCodes.Ldnull);
            il.Emit(OpCodes.Ret);

            // lblCreate: newobj DynamicController..ctor(); stloc.3; ...
            il.MarkLabel(lblCreate);
            il.Emit(OpCodes.Newobj, dynCtor);
            il.Emit(OpCodes.Stloc_3);
            il.Emit(OpCodes.Ldloc_3);
            il.Emit(OpCodes.Ldloc_2);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Callvirt, initCtrl);
            il.Emit(OpCodes.Ldloc_3);
            il.Emit(OpCodes.Call, setCtrl);
            il.Emit(OpCodes.Ldloc_3);
            il.Emit(OpCodes.Ret);

            _cachedPatchType = tb.CreateType();
            return _cachedPatchType;
        }
    }
}

namespace FakeRegentScopeNs {
    using System;
    using System.Collections.Generic;
    using HarmonyLib;
    using MegaCrit.Sts2.Core.Entities.Cards;

    internal sealed class FakeCardNode {
        private Type _model;
        public Type Model {
            get { return _model; }
            set {
                if (_model != value) {
                    _model = value;
                }
            }
        }
        public bool HighlightVisible = true;
        public string HighlightModulate = "playableColor";
        public int AnimShowCalls;
        public int AnimHideCalls;
        public void UpdateVisuals(PileType pileType, CardPreviewMode previewMode) { }
        public void _EnterTree() { }
        public void _ExitTree() { }
        public void OnFreedToPool() { }
        public void OnReturnedFromPool() {
            // Mimics vanilla NCard.OnReturnedFromPool: resets Modulate, Tween/AnimHide, and _model,
            // leaving HighlightVisible untouched.
            HighlightModulate = "playableColor";
            AnimHideCalls++;
            _model = null;
        }
    }

    internal sealed class FakeHandHolder {
        public FakeCardNode CardNode;
        public bool Playable;
        public bool ShouldGlowRed;
        public bool ShouldGlowGold;
        public void UpdateCard() {
            if (CardNode == null) return;
            if (Playable || ShouldGlowRed || ShouldGlowGold) {
                CardNode.AnimShowCalls++;
                CardNode.HighlightModulate = ShouldGlowRed ? "red" : (ShouldGlowGold ? "gold" : "playableColor");
            } else {
                CardNode.AnimHideCalls++;
            }
        }
        public void DoCardHoverEffects(bool isHovered) { }
        public void OnUnfocus() { }
    }

    internal sealed class UnregisteredSilentCard { }
    internal sealed class RegisteredSovereignBlade { }

    internal static class FontReplacementRegistry {
        private static bool _loaded;
        private static readonly Dictionary<string, object> Entries = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

        public static int EntryCount {
            get {
                EnsureLoaded();
                return Entries.Count;
            }
        }

        public static void EnsureLoaded() {
            Harness.FontEnsureLoadInvocations++;
            _loaded = true;
        }

        public static void Reset(bool loaded, int count) {
            _loaded = loaded;
            Entries.Clear();
            for (int i = 0; i < count; i++) {
                Entries["Card" + i] = new object();
            }
        }
    }

    internal static class FontRuntimeApplier {
        private static readonly Dictionary<ulong, int> PendingVersions = new Dictionary<ulong, int>();

        public static void Apply(FakeCardNode card) {
            try {
                if (card == null) return;
                ApplyCore(card);
            } catch (Exception) {
                Harness.FontApplyCalls++;
            }
        }

        public static void ApplyImmediate(FakeCardNode card) {
            try {
                if (card == null) return;
                ApplyCore(card);
            } catch (Exception) {
                Harness.FontApplyCalls++;
            }
        }

        public static void Release(FakeCardNode card) {
            if (card == null) return;
            foreach (object item in TextControls(card)) {
                if (item != null) {
                    Harness.FontReleaseCalls++;
                }
            }
        }

        private static bool ApplyCore(FakeCardNode card) {
            if (card == null) return false;
            Harness.FontApplyCalls++;
            return false;
        }

        private static IEnumerable<object> TextControls(FakeCardNode card) {
            if (card != null) {
                yield return card;
            }
        }

        public static void Reset() { PendingVersions.Clear(); }
    }

    internal static class FontPatch {
        private static void UpdateVisualsPostfix(FakeCardNode __instance, PileType pileType, CardPreviewMode previewMode) { FontRuntimeApplier.Apply(__instance); }
        private static void EnterTreePostfix(FakeCardNode __instance) { FontRuntimeApplier.Apply(__instance); }
        private static void ExitTreePrefix(FakeCardNode __instance) { FontRuntimeApplier.Release(__instance); }
        private static void FreedToPoolPrefix(FakeCardNode __instance) { FontRuntimeApplier.Release(__instance); }
    }

    internal static class FrameReplacementRegistry {
        internal sealed class FrameReplacementEntry {
            public bool? HighlightVisible { get; set; }
        }

        private static bool _loaded;
        private static readonly Dictionary<string, FrameReplacementEntry> Entries = new Dictionary<string, FrameReplacementEntry>(StringComparer.OrdinalIgnoreCase);

        public static void EnsureLoaded() {
            Harness.FrameEnsureLoadInvocations++;
            _loaded = true;
        }

        public static bool TryGetEntry(string cardId, out FrameReplacementEntry entry) {
            return Entries.TryGetValue(cardId ?? "", out entry);
        }

        public static void Reset(bool loaded, bool populate) {
            _loaded = loaded;
            Entries.Clear();
            if (populate) {
                Entries[typeof(RegisteredSovereignBlade).FullName] = new FrameReplacementEntry { HighlightVisible = null };
                Entries["Some.Other.Card"] = new FrameReplacementEntry { HighlightVisible = null };
            }
        }

        public static void AddHighlightOverride() {
            Entries[typeof(RegisteredSovereignBlade).FullName] = new FrameReplacementEntry { HighlightVisible = true };
        }
    }

    internal static class HandHighlightPatch {
        private static void HandUpdateCardPostfix(FakeHandHolder __instance) { ApplyPlayableHighlight(__instance); }
        private static void HandDoCardHoverEffectsPostfix(FakeHandHolder __instance, bool isHovered) { ApplyPlayableHighlight(__instance); }
        private static void HandOnUnfocusPostfix(FakeHandHolder __instance) { ApplyPlayableHighlight(__instance); }

        private static void ApplyPlayableHighlight(FakeHandHolder holder) {
            if (holder == null) return;
            FakeCardNode card = holder.CardNode;
            if (card == null || card.Model == null) return;
            Harness.ApplyPlayableCalls++;
            EvaluateNativeHandHighlightState(holder);
            bool nextVis = ResolveHandHighlightVisibility(holder, card);
            if (card.HighlightVisible != nextVis) {
                card.HighlightVisible = nextVis;
            }
        }

        private static void EvaluateNativeHandHighlightState(FakeHandHolder holder) {
            Harness.CanPlayReevalCalls++;
        }

        private static bool ResolveHandHighlightVisibility(FakeHandHolder holder, FakeCardNode card) {
            bool shouldShow = holder.Playable || holder.ShouldGlowRed || holder.ShouldGlowGold;
            if (!shouldShow) return false;
            FrameReplacementRegistry.FrameReplacementEntry entry;
            FrameReplacementRegistry.TryGetEntry(card.Model != null ? card.Model.FullName : "", out entry);
            return entry == null || !entry.HighlightVisible.HasValue || entry.HighlightVisible.Value;
        }
    }

    internal static class Harness {
        public static int FontEnsureLoadInvocations;
        public static int FrameEnsureLoadInvocations;
        public static int FontApplyCalls;
        public static int FontReleaseCalls;
        public static int SiblingVisualCalls;
        public static int ApplyPlayableCalls;
        public static int CanPlayReevalCalls;

        public static void ResetAll(bool fontLoaded, int fontEntries, bool frameLoaded) {
            FontEnsureLoadInvocations = 0;
            FrameEnsureLoadInvocations = 0;
            FontApplyCalls = 0;
            FontReleaseCalls = 0;
            SiblingVisualCalls = 0;
            ApplyPlayableCalls = 0;
            CanPlayReevalCalls = 0;
            FontReplacementRegistry.Reset(fontLoaded, fontEntries);
            FontRuntimeApplier.Reset();
            FrameReplacementRegistry.Reset(frameLoaded, false);
        }

        public static void MountFakeRegentEntries() {
            FrameReplacementRegistry.Reset(true, true);
        }

        public static void MountFakeRegentWithVisibleOverride() {
            FrameReplacementRegistry.Reset(true, true);
            FrameReplacementRegistry.AddHighlightOverride();
        }

        public static void SiblingVisualsPostfix() {
            SiblingVisualCalls++;
        }

        public static void SiblingPoolReturnHidePostfix(FakeCardNode __instance) {
            if (__instance != null) {
                __instance.HighlightVisible = false;
            }
        }

        [HarmonyPriority(Priority.First)]
        public static IEnumerable<CodeInstruction> LaterBenignTranspiler(IEnumerable<CodeInstruction> il) {
            return il;
        }
    }
}

namespace SpirePoker.Game {
    public static class Log {
        public const long RotateBytes = 8388608L;
        private static readonly object _lock = new object();
        private static string _dir = "";
        private static string _fileName = "SpirePoker.log";
        private static bool _rotated;
        public static int VanillaWriteCalls;

        public static string Dir { get { return _dir; } }
        public static string FileName { get { return _fileName; } }

        public static void ResetForTest(string dir, string fileName) {
            lock (_lock) {
                _dir = dir;
                _fileName = fileName;
                _rotated = false;
                VanillaWriteCalls = 0;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Write(string line) {
            lock (_lock) {
                VanillaWriteCalls++;
                Directory.CreateDirectory(Dir);
                string text = Path.Combine(Dir, FileName);
                if (!_rotated) {
                    _rotated = true;
                }
                File.AppendAllText(text, DateTime.Now.ToString("HH:mm:ss") + " " + (line ?? "") + "\n");
            }
        }
    }
}
