using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Godot;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Sts2PerfCompatFix {
    internal static class QuickRestartAdapter {
        private static readonly HasRunSaveCache Cache = new HasRunSaveCache(Math.Max(1L, Stopwatch.Frequency / 5L)); // 200 ms monotonic TTL
        private static FieldInfo _holdingField, _triggeredField;
        private static Func<bool> _qrTriggered;
        private static Action<object> _qrHideAndReset;
        private static QuickRestartScopeState _scope;
        private static QuickRestartIdleState _idleState;
        private static bool _hooksCommitted;

        public static long CacheHits { get { return Cache.Hits; } }
        public static long CacheMisses { get { return Cache.Misses; } }
        public static long CacheInvalidations { get { return Cache.Invalidations; } }

        public static void TryInstall(Assembly qrAsm, PatchRegistry registry) {
            if (!CompatConfig.EnableQuickRestartAdapter || qrAsm == null || registry == null) return;
            if (registry.CheckRestartRequiredForModReload("QuickRestart", qrAsm)) {
                try { GD.PushWarning("[Sts2PerfCompatFix] QuickRestart reloaded in-process; Batch A requires game restart."); } catch {}
                return;
            }

            string adapterKey = PatchRegistry.BuildModuleKey("QuickRestart", qrAsm);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                _hooksCommitted = false;
                _scope = default(QuickRestartScopeState);
                _idleState.Reset();

                Type indicatorType = qrAsm.GetType("QuickRestart.QuickRestartCode.HoldProgressIndicator", false);
                Type keybindType = qrAsm.GetType("QuickRestart.QuickRestartCode.Keybind", false);
                Type restarterType = qrAsm.GetType("QuickRestart.QuickRestartCode.Restarter", false);
                if (indicatorType == null || keybindType == null || restarterType == null) {
                    registry.Record(adapterKey, "QuickRestartCode.*", HookInstallStatus.Unsupported, "Expected types missing");
                    return AdapterInstallResult.Failed;
                }

                FieldInfo fHold = keybindType.GetField("IsHolding", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                FieldInfo fTrig = keybindType.GetField("Triggered", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mHide = indicatorType.GetMethod("HideAndReset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                MethodInfo mProcess = indicatorType.GetMethod("_Process", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(double) }, null);
                MethodInfo mCanRestart = restarterType.GetMethod("CanRestart", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                MethodInfo mRestartAsync = restarterType.GetMethod("RestartRoomAsync", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, Type.EmptyTypes, null);
                MethodInfo mGetHasRunSave = typeof(RunSaveManager).GetMethod("get_HasRunSave", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);

                if (fHold == null || fHold.FieldType != typeof(bool) ||
                    fTrig == null || fTrig.FieldType != typeof(bool) ||
                    mHide == null || mHide.ReturnType != typeof(void) ||
                    mProcess == null || mProcess.ReturnType != typeof(void) ||
                    mCanRestart == null || mCanRestart.ReturnType != typeof(bool) ||
                    mRestartAsync == null ||
                    mGetHasRunSave == null || mGetHasRunSave.ReturnType != typeof(bool)) {
                    registry.Record(adapterKey, "Signatures", HookInstallStatus.Unsupported, "Member signature mismatch");
                    return AdapterInstallResult.Failed;
                }

                _holdingField = fHold;
                _triggeredField = fTrig;
                _qrTriggered = delegate { return (bool)fTrig.GetValue(null); };
                _qrHideAndReset = BoundCalls.Bind<Action<object>>("Apply", new[] { indicatorType }, mHide);
                if (_qrHideAndReset == null) {
                    registry.Record(adapterKey, "HideAndReset", HookInstallStatus.Unsupported, "Unable to bind instance action");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo preProc = typeof(QuickRestartAdapter).GetMethod("BeforeHoldProcess", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finProc = typeof(QuickRestartAdapter).GetMethod("FinalizerHoldProcess", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo postHide = typeof(QuickRestartAdapter).GetMethod("InvalidateCacheHook", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preCan = typeof(QuickRestartAdapter).GetMethod("BeforeCanRestart", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finCan = typeof(QuickRestartAdapter).GetMethod("FinalizerCanRestart", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preRestart = typeof(QuickRestartAdapter).GetMethod("BeforeRestartRoomAsync", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finRestart = typeof(QuickRestartAdapter).GetMethod("FinalizerRestartRoomAsync", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo preHasSave = typeof(QuickRestartAdapter).GetMethod("BeforeHasRunSave", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo postHasSave = typeof(QuickRestartAdapter).GetMethod("AfterHasRunSave", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo finHasSave = typeof(QuickRestartAdapter).GetMethod("FinalizerHasRunSave", BindingFlags.NonPublic | BindingFlags.Static);

                if (!registry.TryPatchExact(adapterKey, "HoldProgressIndicator._Process(double)", mProcess, false, typeof(void), new Type[] { typeof(double) }, preProc, null, finProc, applied)) return AdapterInstallResult.Failed;
                var guard = typeof(QuickRestartAdapter).GetMethod("GuardIdle", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryTranspile(adapterKey, "HoldProgressIndicator._Process(idle)", mProcess, guard, applied))
                    return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "HoldProgressIndicator.HideAndReset()", mHide, false, typeof(void), Type.EmptyTypes, null, postHide, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "Restarter.CanRestart()", mCanRestart, true, typeof(bool), Type.EmptyTypes, preCan, null, finCan, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "Restarter.RestartRoomAsync()", mRestartAsync, true, null, Type.EmptyTypes, preRestart, null, finRestart, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "RunSaveManager.get_HasRunSave()", mGetHasRunSave, false, typeof(bool), Type.EmptyTypes, preHasSave, postHasSave, finHasSave, applied)) return AdapterInstallResult.Failed;

                // ALL invalidation hooks are REQUIRED: missing any invalidation hook must roll back cache!
                if (!PatchExpectedNamedOverloads(registry, adapterKey, typeof(RunSaveManager), "SaveRun", 2, postHide, applied)) return AdapterInstallResult.Failed;
                MethodInfo rsmLoad = typeof(RunSaveManager).GetMethod("LoadRunSave", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo rsmDel = typeof(RunSaveManager).GetMethod("DeleteCurrentRun", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (!registry.TryPatchExact(adapterKey, "RunSaveManager.LoadRunSave()", rsmLoad, false, null, Type.EmptyTypes, null, postHide, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "RunSaveManager.DeleteCurrentRun()", rsmDel, false, null, Type.EmptyTypes, null, postHide, null, applied)) return AdapterInstallResult.Failed;

                MethodInfo smSwitch = typeof(SaveManager).GetMethod("SwitchProfileId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, new Type[] { typeof(int) }, null);
                MethodInfo smLoad = typeof(SaveManager).GetMethod("LoadRunSave", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                MethodInfo smDel = typeof(SaveManager).GetMethod("DeleteCurrentRun", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (!registry.TryPatchExact(adapterKey, "SaveManager.SwitchProfileId(int)", smSwitch, false, null, new Type[] { typeof(int) }, null, postHide, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "SaveManager.LoadRunSave()", smLoad, false, null, Type.EmptyTypes, null, postHide, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatchExact(adapterKey, "SaveManager.DeleteCurrentRun()", smDel, false, null, Type.EmptyTypes, null, postHide, null, applied)) return AdapterInstallResult.Failed;

                _hooksCommitted = true;
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                registry.MarkModAssemblyBound("QuickRestart", qrAsm);
                GD.Print("[Sts2PerfCompatFix] QuickRestart adapter installed (UI CanRestart-only HasRunSave cache + RestartRoomAsync bypass + strict invalidation hooks).");
            } else {
                _hooksCommitted = false;
                _scope = default(QuickRestartScopeState);
                _idleState.Reset();
                _holdingField = _triggeredField = null;
                _qrTriggered = null;
                _qrHideAndReset = null;
                Cache.Invalidate();
            }
        }

        private static bool PatchExpectedNamedOverloads(PatchRegistry registry, string adapterKey, Type t, string methodName, int expectedCount, MethodInfo postfix, List<AppliedHarmonyPatch> applied) {
            MethodInfo[] methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            int matched = 0;
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (!m.IsAbstract && !m.IsGenericMethodDefinition && m.Name == methodName) {
                    if (!registry.TryPatch(adapterKey, t.Name + "." + methodName + "(argc=" + m.GetParameters().Length + ")", m, null, postfix, null, applied)) {
                        return false;
                    }
                    matched++;
                }
            }
            if (matched != expectedCount) {
                registry.Record(adapterKey, t.Name + "." + methodName, HookInstallStatus.Unsupported, "Expected " + expectedCount + " overloads, found " + matched);
                return false;
            }
            return true;
        }

        internal static bool EvaluateHoldProcessActive(bool isHolding, bool triggered) {
            if (!isHolding || triggered) {
                if (_idleState.ShouldInvalidateOnUiIdle()) {
                    Cache.Invalidate();
                }
                if (CompatConfig.EnableBasicDiagnostics) {
                    Diagnostics.RecordSkip("QrIdleSkip", null);
                }
                return false;
            }
            _idleState.MarkUiHoldActive();
            return true;
        }

        internal static void ResetIdleStateForTest() {
            _idleState.Reset();
        }

        // Read the same fields already used by the indicator. Reading two bools
        // via FieldInfo.GetValue on every idle frame would box both of them.
        private static IEnumerable<CodeInstruction> GuardIdle(IEnumerable<CodeInstruction> instructions, ILGenerator generator) {
            return GuardFields(instructions, generator, _holdingField, _triggeredField);
        }

        internal static IEnumerable<CodeInstruction> GuardFields(IEnumerable<CodeInstruction> instructions,
                                                                ILGenerator generator, FieldInfo hold, FieldInfo triggered) {
            var body = new List<CodeInstruction>(instructions);
            if (body.Count==0 || hold==null || triggered==null ||
                !body.Exists(c => c.opcode==OpCodes.Ldsfld && hold.Equals(c.operand)) ||
                !body.Exists(c => c.opcode==OpCodes.Ldsfld && triggered.Equals(c.operand)))
                throw new NotSupportedException("QuickRestart indicator no longer reads both fields");
            var run = generator.DefineLabel();
            body[0].labels.Add(run);
            yield return new CodeInstruction(OpCodes.Ldarg_0);
            yield return new CodeInstruction(OpCodes.Ldsfld,hold);
            yield return new CodeInstruction(OpCodes.Ldsfld,triggered);
            yield return new CodeInstruction(OpCodes.Call,typeof(QuickRestartAdapter)
                .GetMethod("ShouldRunIndicator",BindingFlags.NonPublic|BindingFlags.Static));
            yield return new CodeInstruction(OpCodes.Brtrue,run);
            yield return new CodeInstruction(OpCodes.Ret);
            foreach (var code in body) yield return code;
        }

        private static bool ShouldRunIndicator(object instance, bool holding, bool triggered) {
            if (EvaluateHoldProcessActive(holding,triggered)) return true;
            CanvasItem ci = instance as CanvasItem;
            Godot.Range rng = instance as Godot.Range;
            if ((ci != null && ci.Visible) || (rng != null && rng.Value != 0.0)) {
                if (_qrHideAndReset != null) _qrHideAndReset(instance);
            }
            return false;
        }

        private static void BeforeHoldProcess(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref _scope.UiHoldDepth, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerHoldProcess(ref CallScope __state, Exception __exception) {
            long unusedTicks, unusedAlloc;
            DepthTracker.ExitInFinalizer(ref __state, ref _scope.UiHoldDepth, false, out unusedTicks, out unusedAlloc);
            return __exception;
        }

        private static void BeforeCanRestart(out CallScope __state) {
            __state = default(CallScope);
            if (_hooksCommitted &&
                _scope.UiHoldDepth > 0 &&
                _scope.RestartBypassDepth == 0 &&
                _qrTriggered != null &&
                !_qrTriggered()) {
                __state = DepthTracker.EnterMainThread(ref _scope.CanRestartUiDepth, Diagnostics.MainThreadId, false);
            }
        }

        private static Exception FinalizerCanRestart(ref CallScope __state, Exception __exception) {
            long unusedTicks, unusedAlloc;
            DepthTracker.ExitInFinalizer(ref __state, ref _scope.CanRestartUiDepth, false, out unusedTicks, out unusedAlloc);
            return __exception;
        }

        private static void BeforeRestartRoomAsync(out CallScope __state) {
            // Unconditionally invalidate + bypass cache before synchronous async prologue executes!
            Cache.Invalidate();
            __state = DepthTracker.EnterMainThread(ref _scope.RestartBypassDepth, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerRestartRoomAsync(ref CallScope __state, Exception __exception) {
            long unusedTicks, unusedAlloc;
            DepthTracker.ExitInFinalizer(ref __state, ref _scope.RestartBypassDepth, false, out unusedTicks, out unusedAlloc);
            return __exception;
        }

        private static int GetCurrentProfileIdSafe() {
            try {
                SaveManager sm = SaveManager.Instance;
                return sm != null ? sm.CurrentProfileId : 0;
            } catch {
                return 0;
            }
        }

        private static bool BeforeHasRunSave(object __instance, out HasRunSaveAttempt __state, ref bool __result) {
            bool allowCache = _scope.AllowUiCache(Diagnostics.MainThreadId, false, _hooksCommitted)
                && _qrTriggered != null && !_qrTriggered();
            if (!allowCache) {
                __state = default(HasRunSaveAttempt);
                return true;
            }
            int profileId = GetCurrentProfileIdSafe();
            bool cachedVal;
            long gen;
            if (Cache.TryGet(Stopwatch.GetTimestamp(), true, __instance, profileId, out cachedVal, out gen)) {
                __state = default(HasRunSaveAttempt);
                __result = cachedVal;
                return false;
            }
            __state = new HasRunSaveAttempt {
                IsMiss = true,
                StartedGen = gen,
                Owner = __instance,
                ProfileId = profileId
            };
            return true;
        }

        private static void AfterHasRunSave(ref HasRunSaveAttempt __state, bool __runOriginal, bool __result) {
            if (!__state.IsMiss) return;
            Cache.CommitRefresh(__result, __runOriginal, false, __state.Owner, __state.ProfileId, __state.StartedGen, Stopwatch.GetTimestamp());
            __state.IsMiss = false;
        }

        private static Exception FinalizerHasRunSave(ref HasRunSaveAttempt __state, Exception __exception) {
            if (__exception != null && __state.IsMiss) {
                Cache.Invalidate();
            }
            __state.IsMiss = false;
            return __exception;
        }

        private static void InvalidateCacheHook() {
            Cache.Invalidate();
        }
    }
}
