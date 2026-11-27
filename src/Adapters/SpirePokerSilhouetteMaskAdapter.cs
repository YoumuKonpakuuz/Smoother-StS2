using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using Godot.NativeInterop;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    internal enum SpirePokerSilhouettePathOutcome {
        None = 0,
        NativeFast = 1,
        VanillaFallback = 2
    }

    internal struct SpirePokerSilhouetteSelfTestResult {
        public bool Passed;
        public bool MethodStringNamesReadyOk;
        public bool NestedCallParityOk;
        public bool DirectIndexCallOk;
        public bool FallbackPreservesVariantOk;
        public string FailureDetail;
    }

    internal struct SpirePokerSilhouetteMaskStats {
        public bool Installed;
        public string StatusTag;
        public long TotalCalls;
        public long NativeFastHits;
        public long FallbackCalls;
        public string NativeSelfTestState;
        public string FailureReason;
    }

    /// <summary>
    /// Narrow zero-wrapper native bridge for SpirePoker.Ui.SilhouetteMask.SlotIndex(Variant item).
    /// Evaluates slot.get_data().get_index() via cached Godot StringNames and Object::call without
    /// allocating managed GodotObject wrappers, StringNames, params Variant[] arrays, or
    /// DisposablesTracker registrations, leaving vanilla ApplySlots mask rules completely untouched.
    /// </summary>
    public static unsafe class SpirePokerSilhouetteMaskBridge {
        private const ulong ObjectCallCompatibilityHash = 3400424181uL;

        private static long _totalCalls;
        private static long _nativeFastHits;
        private static long _fallbackCalls;

        private static IntPtr _objectCallMethodBind;
        private static int _resolveAttempted;
        private static StringName _snGetData;
        private static StringName _snGetIndex;
        private static int _degraded;
        private static string _degradeReason;

        internal static bool IsDegraded {
            get { return Volatile.Read(ref _degraded) != 0; }
        }

        internal static string DegradeReason {
            get { return Volatile.Read(ref _degradeReason); }
        }

        public static bool SlotIndexPrefix(ref Variant __0, ref int __result) {
            bool trackStats = CompatConfig.EnableBasicDiagnostics;

            if (Volatile.Read(ref _degraded) != 0
                || Diagnostics.IsShuttingDown
                || Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId
                || __0.VariantType != Variant.Type.Object) {
                RecordFallbackStats(trackStats);
                return true;
            }

            IntPtr mbObjectCall = EnsureObjectCallMethodBind();
            StringName snGetData;
            StringName snGetIndex;
            if (mbObjectCall == IntPtr.Zero || !EnsureMethodStringNames(out snGetData, out snGetIndex)) {
                RecordFallbackStats(trackStats);
                return true;
            }

            int slotIdx;
            if (!TryReadNestedIntFromVariant(mbObjectCall, ref __0, snGetData, snGetIndex, out slotIdx)) {
                RecordFallbackStats(trackStats);
                return true;
            }

            // Mirror vanilla SlotIndex's outer finally: dispose the Variant only when skipping vanilla.
            __0.Dispose();
            __result = slotIdx;

            if (trackStats) {
                Interlocked.Increment(ref _totalCalls);
                Interlocked.Increment(ref _nativeFastHits);
            }
            return false;
        }

        private static bool EnsureMethodStringNames(out StringName snGetData, out StringName snGetIndex) {
            if (Diagnostics.IsShuttingDown
                || Volatile.Read(ref _degraded) != 0
                || Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) {
                snGetData = null;
                snGetIndex = null;
                return false;
            }

            StringName cachedData = Volatile.Read(ref _snGetData);
            StringName cachedIndex = Volatile.Read(ref _snGetIndex);
            if (cachedData != null && cachedIndex != null) {
                snGetData = cachedData;
                snGetIndex = cachedIndex;
                return true;
            }

            StringName createdData = null;
            StringName createdIndex = null;
            try {
                if (cachedData == null) {
                    createdData = new StringName("get_data");
                    cachedData = createdData;
                }
                if (cachedIndex == null) {
                    createdIndex = new StringName("get_index");
                    cachedIndex = createdIndex;
                }
                Volatile.Write(ref _snGetData, cachedData);
                Volatile.Write(ref _snGetIndex, cachedIndex);
                snGetData = cachedData;
                snGetIndex = cachedIndex;
                return true;
            } catch (Exception ex) {
                if (createdIndex != null) {
                    try { createdIndex.Dispose(); } catch {}
                }
                if (createdData != null) {
                    try { createdData.Dispose(); } catch {}
                }
                MarkDegraded("MethodStringNames:" + ex.GetType().Name);
                snGetData = null;
                snGetIndex = null;
                return false;
            }
        }

        internal static void ShutdownCleanup() {
            StringName snData = Interlocked.Exchange(ref _snGetData, null);
            StringName snIdx = Interlocked.Exchange(ref _snGetIndex, null);
            if (snIdx != null) {
                try { snIdx.Dispose(); } catch {}
            }
            if (snData != null) {
                try { snData.Dispose(); } catch {}
            }
        }

        private static bool TryReadNestedIntFromVariant(
            IntPtr mbObjectCall,
            ref Variant targetVar,
            StringName firstMethod,
            StringName secondMethod,
            out int result
        ) {
            result = 0;
            if (mbObjectCall == IntPtr.Zero || firstMethod == null || secondMethod == null) {
                return false;
            }
            if (targetVar.VariantType != Variant.Type.Object) {
                return false;
            }

            godot_variant targetNative = default(godot_variant);
            godot_variant argFirst = default(godot_variant);
            godot_variant firstRet = default(godot_variant);
            godot_variant argSecond = default(godot_variant);
            godot_variant secondRet = default(godot_variant);
            try {
                targetNative = targetVar.CopyNativeVariant();
                IntPtr firstObjPtr = VariantUtils.ConvertToGodotObjectPtr(targetNative);
                if (firstObjPtr == IntPtr.Zero) {
                    return false;
                }

                argFirst = VariantUtils.CreateFromStringName(firstMethod);
                if (!TryCallZeroArgMethodNative(mbObjectCall, firstObjPtr, &argFirst, out firstRet)) {
                    return false;
                }

                IntPtr secondObjPtr = VariantUtils.ConvertToGodotObjectPtr(firstRet);
                if (secondObjPtr == IntPtr.Zero) {
                    return false;
                }

                argSecond = VariantUtils.CreateFromStringName(secondMethod);
                if (!TryCallZeroArgMethodNative(mbObjectCall, secondObjPtr, &argSecond, out secondRet)) {
                    return false;
                }

                if (secondRet.Type != Variant.Type.Int) {
                    return false;
                }

                result = VariantUtils.ConvertToInt32(secondRet);
                return true;
            } catch {
                return false;
            } finally {
                secondRet.Dispose();
                argSecond.Dispose();
                firstRet.Dispose();
                argFirst.Dispose();
                targetNative.Dispose();
            }
        }

        private static bool TryReadDirectIntFromVariant(
            IntPtr mbObjectCall,
            ref Variant targetVar,
            StringName method,
            out int result
        ) {
            result = 0;
            if (mbObjectCall == IntPtr.Zero || method == null || targetVar.VariantType != Variant.Type.Object) {
                return false;
            }

            godot_variant targetNative = default(godot_variant);
            godot_variant argMethod = default(godot_variant);
            godot_variant retVar = default(godot_variant);
            try {
                targetNative = targetVar.CopyNativeVariant();
                IntPtr objPtr = VariantUtils.ConvertToGodotObjectPtr(targetNative);
                if (objPtr == IntPtr.Zero) {
                    return false;
                }

                argMethod = VariantUtils.CreateFromStringName(method);
                if (!TryCallZeroArgMethodNative(mbObjectCall, objPtr, &argMethod, out retVar)) {
                    return false;
                }

                if (retVar.Type != Variant.Type.Int) {
                    return false;
                }

                result = VariantUtils.ConvertToInt32(retVar);
                return true;
            } catch {
                return false;
            } finally {
                retVar.Dispose();
                argMethod.Dispose();
                targetNative.Dispose();
            }
        }

        private static bool TryCallZeroArgMethodNative(
            IntPtr mbObjectCall,
            IntPtr instancePtr,
            godot_variant* methodNameArgPtr,
            out godot_variant ret
        ) {
            ret = default(godot_variant);
            if (mbObjectCall == IntPtr.Zero || instancePtr == IntPtr.Zero || methodNameArgPtr == null) {
                return false;
            }
            godot_variant* argPtr = methodNameArgPtr;
            godot_variant_call_error err;
            ret = NativeFuncs.godotsharp_method_bind_call(mbObjectCall, instancePtr, &argPtr, 1, out err);
            if (err.Error != godot_variant_call_error_error.GODOT_CALL_ERROR_CALL_OK) {
                ret.Dispose();
                ret = default(godot_variant);
                return false;
            }
            return true;
        }

        private static void RecordFallbackStats(bool trackStats) {
            if (trackStats) {
                Interlocked.Increment(ref _totalCalls);
                Interlocked.Increment(ref _fallbackCalls);
            }
        }

        private static IntPtr EnsureObjectCallMethodBind() {
            IntPtr cached = Volatile.Read(ref _objectCallMethodBind);
            if (cached != IntPtr.Zero) return cached;
            if (Volatile.Read(ref _degraded) != 0) return IntPtr.Zero;
            if (Interlocked.CompareExchange(ref _resolveAttempted, 1, 0) != 0) {
                return Volatile.Read(ref _objectCallMethodBind);
            }

            godot_string_name classSn = default(godot_string_name);
            godot_string_name methodSn = default(godot_string_name);
            try {
                classSn = NativeFuncs.godotsharp_string_name_new_from_string("Object");
                methodSn = NativeFuncs.godotsharp_string_name_new_from_string("call");
                IntPtr mb = NativeFuncs.godotsharp_method_bind_get_method_with_compatibility(
                    classSn,
                    methodSn,
                    ObjectCallCompatibilityHash
                );
                if (mb == IntPtr.Zero) {
                    MarkDegraded("ObjectCallMethodBindZero");
                    return IntPtr.Zero;
                }
                Volatile.Write(ref _objectCallMethodBind, mb);
                return mb;
            } catch (Exception ex) {
                MarkDegraded("ObjectCallMethodBind:" + ex.GetType().Name);
                return IntPtr.Zero;
            } finally {
                methodSn.Dispose();
                classSn.Dispose();
            }
        }

        /// <summary>
        /// Live pre-install native self-test validating cached method StringNames, Object::call
        /// nested int lookup, direct int lookup, Dispose-on-success, and untouched-Variant
        /// preservation on fallback using temporary Godot Nodes.
        /// </summary>
        internal static SpirePokerSilhouetteSelfTestResult RunLiveNativeSelfTest() {
            SpirePokerSilhouetteSelfTestResult res = new SpirePokerSilhouetteSelfTestResult();
            IntPtr mbObjectCall = EnsureObjectCallMethodBind();
            StringName snGetData;
            StringName snGetIndexCache;
            if (mbObjectCall == IntPtr.Zero
                || !EnsureMethodStringNames(out snGetData, out snGetIndexCache)
                || snGetData == null
                || snGetIndexCache == null
                || IsDegraded) {
                res.FailureDetail = "MethodBindOrStringNamesUnavailable:" + (DegradeReason ?? "zero");
                return res;
            }
            res.MethodStringNamesReadyOk = true;

            Node parent = new Node();
            Node child0 = new Node();
            Node child1 = new Node();
            StringName snGetParent = null;
            StringName snGetChildCount = null;
            StringName snGetIndex = null;
            StringName snMissing = null;
            Variant vChild = default(Variant);
            Variant v0 = default(Variant);
            Variant v1 = default(Variant);
            Variant vFail = default(Variant);
            try {
                parent.AddChild(child0);
                parent.AddChild(child1);

                snGetParent = new StringName("get_parent");
                snGetChildCount = new StringName("get_child_count");
                snGetIndex = new StringName("get_index");
                snMissing = new StringName("__sts2perf_missing_probe__");

                vChild = (Variant)(GodotObject)child1;
                int actualCount;
                if (!TryReadNestedIntFromVariant(mbObjectCall, ref vChild, snGetParent, snGetChildCount, out actualCount)
                    || actualCount != 2) {
                    res.FailureDetail = "NestedCallParityFailed(" + actualCount + ")";
                    return res;
                }
                vChild.Dispose();
                if (vChild.VariantType != Variant.Type.Nil) {
                    res.FailureDetail = "DisposeOnSuccessFailed(" + vChild.VariantType + ")";
                    return res;
                }
                res.NestedCallParityOk = true;

                v0 = (Variant)(GodotObject)child0;
                v1 = (Variant)(GodotObject)child1;
                int idx0 = -1;
                int idx1 = -1;
                if (!TryReadDirectIntFromVariant(mbObjectCall, ref v0, snGetIndex, out idx0) || idx0 != 0
                    || !TryReadDirectIntFromVariant(mbObjectCall, ref v1, snGetIndex, out idx1) || idx1 != 1) {
                    res.FailureDetail = "DirectIndexCallFailed(" + idx0 + "," + idx1 + ")";
                    return res;
                }
                res.DirectIndexCallOk = true;

                vFail = (Variant)(GodotObject)child0;
                int failOut;
                if (TryReadNestedIntFromVariant(mbObjectCall, ref vFail, snMissing, snGetIndex, out failOut)
                    || vFail.VariantType != Variant.Type.Object
                    || !object.ReferenceEquals(vFail.AsGodotObject(), child0)) {
                    res.FailureDetail = "FallbackPreservesVariantFailed(" + vFail.VariantType + ")";
                    return res;
                }
                res.FallbackPreservesVariantOk = true;

                res.Passed = res.MethodStringNamesReadyOk
                    && res.NestedCallParityOk
                    && res.DirectIndexCallOk
                    && res.FallbackPreservesVariantOk;
                return res;
            } catch (Exception ex) {
                res.FailureDetail = ex.GetType().Name + ":" + ex.Message;
                return res;
            } finally {
                try { vFail.Dispose(); } catch {}
                try { v1.Dispose(); } catch {}
                try { v0.Dispose(); } catch {}
                try { vChild.Dispose(); } catch {}
                if (snMissing != null) { try { snMissing.Dispose(); } catch {} }
                if (snGetIndex != null) { try { snGetIndex.Dispose(); } catch {} }
                if (snGetChildCount != null) { try { snGetChildCount.Dispose(); } catch {} }
                if (snGetParent != null) { try { snGetParent.Dispose(); } catch {} }
                try { if (GodotObject.IsInstanceValid(child1) && child1.GetParent() == null) child1.Free(); } catch {}
                try { if (GodotObject.IsInstanceValid(child0) && child0.GetParent() == null) child0.Free(); } catch {}
                try { if (GodotObject.IsInstanceValid(parent)) parent.Free(); } catch {}
                try { child1.Dispose(); } catch {}
                try { child0.Dispose(); } catch {}
                try { parent.Dispose(); } catch {}
            }
        }

        internal delegate bool TryGetDataPtrDelegate(IntPtr slotPtr, out IntPtr dataPtr);
        internal delegate bool TryGetIndexIntDelegate(IntPtr dataPtr, out int slotIndex);

        /// <summary>
        /// Pure managed test seam mirroring SlotIndexPrefix guards, two-step nested resolution,
        /// single-dispose-on-success / zero-dispose-on-fallback contract, and diagnostic counter gating.
        /// </summary>
        internal static SpirePokerSilhouettePathOutcome TrySlotIndexFromProvider(
            bool isObjectVariant,
            Func<IntPtr> getSlotPtr,
            TryGetDataPtrDelegate tryGetDataPtr,
            TryGetIndexIntDelegate tryGetIndexInt,
            Action disposeItem,
            Action vanillaFallback,
            out int result
        ) {
            bool trackStats = CompatConfig.EnableBasicDiagnostics;
            result = 0;

            if (Volatile.Read(ref _degraded) != 0
                || Diagnostics.IsShuttingDown
                || Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId
                || !isObjectVariant
                || getSlotPtr == null
                || tryGetDataPtr == null
                || tryGetIndexInt == null) {
                RecordFallbackStats(trackStats);
                if (vanillaFallback != null) vanillaFallback();
                return SpirePokerSilhouettePathOutcome.VanillaFallback;
            }

            int resolvedIdx;
            bool ok = false;
            try {
                IntPtr slotPtr = getSlotPtr();
                if (slotPtr != IntPtr.Zero) {
                    IntPtr dataPtr;
                    if (tryGetDataPtr(slotPtr, out dataPtr) && dataPtr != IntPtr.Zero) {
                        if (tryGetIndexInt(dataPtr, out resolvedIdx)) {
                            ok = true;
                            result = resolvedIdx;
                        }
                    }
                }
            } catch {
                ok = false;
                result = 0;
            }

            if (!ok) {
                RecordFallbackStats(trackStats);
                if (vanillaFallback != null) vanillaFallback();
                return SpirePokerSilhouettePathOutcome.VanillaFallback;
            }

            if (disposeItem != null) {
                disposeItem();
            }
            if (trackStats) {
                Interlocked.Increment(ref _totalCalls);
                Interlocked.Increment(ref _nativeFastHits);
            }
            return SpirePokerSilhouettePathOutcome.NativeFast;
        }

        internal static void MarkDegraded(string reason) {
            Volatile.Write(ref _degradeReason, reason ?? "Degraded");
            Volatile.Write(ref _degraded, 1);
        }

        internal static void ReadCounters(
            out long total,
            out long nativeFast,
            out long fallbacks
        ) {
            total = Interlocked.Read(ref _totalCalls);
            nativeFast = Interlocked.Read(ref _nativeFastHits);
            fallbacks = Interlocked.Read(ref _fallbackCalls);
        }

        internal static void ResetCounters() {
            Interlocked.Exchange(ref _totalCalls, 0);
            Interlocked.Exchange(ref _nativeFastHits, 0);
            Interlocked.Exchange(ref _fallbackCalls, 0);
        }

        internal static void ResetForTests() {
            ResetCounters();
            ShutdownCleanup();
            Volatile.Write(ref _objectCallMethodBind, IntPtr.Zero);
            Interlocked.Exchange(ref _resolveAttempted, 0);
            Interlocked.Exchange(ref _degraded, 0);
            Volatile.Write(ref _degradeReason, null);
        }
    }

    /// <summary>
    /// Installs a deferred, conflict-checked, exact-IL-guarded, self-test-gated Harmony prefix ONLY on
    /// SpirePoker.Ui.SilhouetteMask.SlotIndex(Variant) once mod initialization finishes.
    /// Keeps steady-state and OFF-path per-frame checks strictly allocation-free.
    /// </summary>
    internal static class SpirePokerSilhouetteMaskAdapter {
        private sealed class ResolvedTargets {
            public Type SilhouetteMaskType;
            public MethodInfo SlotIndexMethod;
            public MethodInfo VariantAsGodotObjectMethod;
            public MethodInfo StringNameImplicitMethod;
            public MethodInfo ArrayEmptyVariantDefMethod;
            public MethodInfo GodotCallArrayMethod;
            public MethodInfo GodotCallSpanMethod;
            public MethodInfo VariantAsInt32Method;
            public MethodInfo DisposableDisposeMethod;
            public MethodInfo GodotObjectDisposeMethod;
            public MethodInfo VariantDisposeMethod;
            public MethodInfo PrefixMethod;
        }

        private static readonly object LifecycleSync = new object();
        private static readonly Action<string> GodotInfoLogAction = GodotInfoLog;
        private static readonly Action<string> GodotWarnLogAction = GodotWarnLog;

        private static WeakReference _armedAssembly;
        private static int _armedAtStartup;
        private static int _deferredAttempted;
        private static bool _installed;
        private static string _statusTag = "NotInstalled";
        private static string _failureReason;
        private static string _nativeSelfTestState = "NotRun";

        private static Action<string> _infoLog = GodotInfoLogAction;
        private static Action<string> _warnLog = GodotWarnLogAction;

        private static void GodotInfoLog(string msg) {
            try { GD.Print(msg); } catch {}
        }

        private static void GodotWarnLog(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        private static void EmitInfo(string msg) {
            Action<string> logger = Volatile.Read(ref _infoLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        private static void EmitWarn(string msg) {
            Action<string> logger = Volatile.Read(ref _warnLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        public static void ArmDeferredInstall(Assembly spirePokerAssembly) {
            ArmDeferredInstall(spirePokerAssembly, GodotInfoLogAction);
        }

        internal static void ArmDeferredInstall(Assembly spirePokerAssembly, Action<string> infoLog) {
            if (!CompatConfig.EnableSpirePokerSilhouetteMaskFastPath || spirePokerAssembly == null) {
                Volatile.Write(ref _armedAtStartup, 0);
                if (Volatile.Read(ref _deferredAttempted) == 0 && !_installed) {
                    _statusTag = "NotInstalled";
                }
                return;
            }
            if (Volatile.Read(ref _deferredAttempted) != 0 || _installed) {
                return;
            }
            if (Interlocked.CompareExchange(ref _armedAtStartup, 1, 0) == 0) {
                Volatile.Write(ref _armedAssembly, new WeakReference(spirePokerAssembly));
                Volatile.Write(ref _infoLog, infoLog);
                _statusTag = "PendingPostModInit";
                EmitInfo("[Sts2PerfCompatFix] SpirePoker SilhouetteMask.SlotIndex fast-path armed; deferring conflict check, native self-test, and install until mod initialization finishes.");
            }
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            if (registry == null
                || !CompatConfig.EnableSpirePokerSilhouetteMaskFastPath
                || Volatile.Read(ref _armedAtStartup) == 0
                || Volatile.Read(ref _deferredAttempted) != 0) {
                return false;
            }

            if (!DefaultPostModInitReadyCheck()) {
                return false;
            }

            if (Interlocked.CompareExchange(ref _deferredAttempted, 1, 0) != 0) {
                return false;
            }

            return ExecuteDeferredInstallOnce(
                registry,
                null,
                null,
                null,
                GodotInfoLogAction,
                GodotWarnLogAction
            );
        }

        internal static bool TryCompleteDeferredInstall(
            PatchRegistry registry,
            Func<bool> readyCheck,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Func<SpirePokerSilhouetteSelfTestResult> nativeSelfTestRunner,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (registry == null
                || !CompatConfig.EnableSpirePokerSilhouetteMaskFastPath
                || Volatile.Read(ref _armedAtStartup) == 0
                || Volatile.Read(ref _deferredAttempted) != 0) {
                return false;
            }

            bool ready = false;
            try {
                ready = readyCheck != null ? readyCheck() : DefaultPostModInitReadyCheck();
            } catch {
                ready = false;
            }
            if (!ready) {
                return false;
            }

            if (Interlocked.CompareExchange(ref _deferredAttempted, 1, 0) != 0) {
                return false;
            }

            return ExecuteDeferredInstallOnce(
                registry,
                externalPatchChecker,
                instructionReader,
                nativeSelfTestRunner,
                infoLog,
                warnLog
            );
        }

        private static bool ExecuteDeferredInstallOnce(
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Func<SpirePokerSilhouetteSelfTestResult> nativeSelfTestRunner,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            WeakReference weakAsm = Volatile.Read(ref _armedAssembly);
            Assembly spireAsm = weakAsm != null ? (weakAsm.Target as Assembly) : null;
            Volatile.Write(ref _armedAssembly, null);

            if (spireAsm == null) {
                _statusTag = "Unsupported(SpirePokerAssemblyCollected)";
                _failureReason = "SpirePokerAssemblyCollected";
                registry.Record("SpirePokerSilhouetteMask:Missing", "SilhouetteMask.SlotIndex", HookInstallStatus.Unsupported, _failureReason);
                EmitWarn("[Sts2PerfCompatFix] SpirePoker SilhouetteMask.SlotIndex fast-path skipped (assembly unavailable); vanilla preserved.");
                return true;
            }

            if (registry.CheckRestartRequiredForModReload("SpirePokerSilhouetteMask", spireAsm)) {
                _statusTag = "Skipped(RestartRequired)";
                _failureReason = "RestartRequired";
                EmitWarn("[Sts2PerfCompatFix] SpirePoker SilhouetteMask.SlotIndex fast-path skipped (mod reload requires restart).");
                return true;
            }

            string adapterKey = PatchRegistry.BuildModuleKey("SpirePokerSilhouetteMask", spireAsm) + ":" +
                PatchRegistry.BuildModuleKey("GodotSharp", typeof(GodotObject).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) {
                return false;
            }

            ResolvedTargets resolved;
            string resolveReason;
            if (!TryResolveTargets(spireAsm, out resolved, out resolveReason)) {
                RecordSkip(registry, adapterKey, resolveReason, true);
                return true;
            }

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            string extReason;
            if (DetectExternalPatches(resolved, checker, out extReason)) {
                RecordSkip(registry, adapterKey, extReason, false);
                return true;
            }

            string morphReason;
            if (!VerifySlotIndexMorphology(resolved, instructionReader, out morphReason)) {
                RecordSkip(registry, adapterKey, morphReason, true);
                return true;
            }

            SpirePokerSilhouetteSelfTestResult selfTestResult;
            try {
                selfTestResult = nativeSelfTestRunner != null ? nativeSelfTestRunner() : SpirePokerSilhouetteMaskBridge.RunLiveNativeSelfTest();
            } catch (Exception ex) {
                selfTestResult = new SpirePokerSilhouetteSelfTestResult {
                    Passed = false,
                    FailureDetail = "SelfTestException:" + ex.GetType().Name + ":" + ex.Message
                };
            }

            string selfTestFailReason;
            bool selfTestOk = ValidateSelfTestResult(selfTestResult, out selfTestFailReason);
            EmitSelfTestNote(selfTestOk, selfTestResult, selfTestFailReason);

            if (!selfTestOk) {
                _nativeSelfTestState = "Failed(" + selfTestFailReason + ")";
                if (!SpirePokerSilhouetteMaskBridge.IsDegraded) {
                    SpirePokerSilhouetteMaskBridge.MarkDegraded("NativeSelfTestFailed:" + selfTestFailReason);
                }
                RecordSkip(registry, adapterKey, "NativeSelfTestFailed:" + selfTestFailReason, true);
                return true;
            }

            _nativeSelfTestState = "Pass";

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatch(
                    adapterKey,
                    "SilhouetteMask.SlotIndex",
                    resolved.SlotIndexMethod,
                    resolved.PrefixMethod,
                    null,
                    null,
                    applied
                )) {
                    _failureReason = "PatchFailed";
                    return AdapterInstallResult.Failed;
                }

                _installed = true;
                _statusTag = "Active(Patched)";
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] SpirePoker SilhouetteMask.SlotIndex zero-wrapper fast-path installed (post-mod-init, selfTest=Pass[names=" +
                    selfTestResult.MethodStringNamesReadyOk + ",nested=" + selfTestResult.NestedCallParityOk +
                    ",directIdx=" + selfTestResult.DirectIndexCallOk + ",fbPreserve=" + selfTestResult.FallbackPreservesVariantOk +
                    "], conflictTargets=8).");
            } else {
                if (!_statusTag.StartsWith("Unsupported(", StringComparison.Ordinal) &&
                    !_statusTag.StartsWith("Skipped(", StringComparison.Ordinal)) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] SpirePoker SilhouetteMask.SlotIndex fast-path failed (" + (_failureReason ?? "InstallFailed") + "); vanilla preserved.");
            }
            return true;
        }

        private static bool DefaultPostModInitReadyCheck() {
            try {
                if (ModManager.State != ModManagerState.Initialized) {
                    return false;
                }
                return Engine.GetMainLoop() != null;
            } catch {
                return false;
            }
        }

        private static void RecordSkip(PatchRegistry registry, string adapterKey, string reason, bool unsupported) {
            _statusTag = (unsupported ? "Unsupported(" : "Skipped(") + reason + ")";
            _failureReason = reason;
            registry.Record(adapterKey, "SilhouetteMask.SlotIndex", HookInstallStatus.Unsupported, reason);
            EmitWarn("[Sts2PerfCompatFix] SpirePoker SilhouetteMask.SlotIndex fast-path skipped (" + reason + "); vanilla preserved.");
        }

        private static bool TryResolveTargets(Assembly spirePokerAssembly, out ResolvedTargets resolved, out string reason) {
            resolved = null;
            reason = null;
            if (spirePokerAssembly == null) {
                reason = "SpirePokerAssemblyNull";
                return false;
            }

            Type silType = spirePokerAssembly.GetType("SpirePoker.Ui.SilhouetteMask", false);
            if (silType == null) {
                reason = "SilhouetteMaskTypeMissing";
                return false;
            }

            MethodInfo slotIndex = silType.GetMethod(
                "SlotIndex",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                null,
                new Type[] { typeof(Variant) },
                null
            );

            MethodInfo asGodotObject = FindZeroArgNonGenericVariantMethod("AsGodotObject");
            MethodInfo stringNameImplicit = FindStringNameImplicitFromString();
            MethodInfo arrayEmptyDef = FindArrayEmptyGenericDefinition();
            MethodInfo callArray = typeof(GodotObject).GetMethod(
                "Call",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(StringName), typeof(Variant[]) },
                null
            );
            MethodInfo callSpan = FindGodotObjectCallReadOnlySpanMethod();
            MethodInfo asInt32 = FindZeroArgNonGenericVariantMethod("AsInt32");
            MethodInfo disposableDispose = typeof(IDisposable).GetMethod(
                "Dispose",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );
            MethodInfo godotObjDispose = typeof(GodotObject).GetMethod(
                "Dispose",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );
            MethodInfo variantDispose = typeof(Variant).GetMethod(
                "Dispose",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );

            MethodInfo prefixMethod = typeof(SpirePokerSilhouetteMaskBridge).GetMethod(
                "SlotIndexPrefix",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Variant).MakeByRefType(), typeof(int).MakeByRefType() },
                null
            );

            if (slotIndex == null || slotIndex.ReturnType != typeof(int)
                || asGodotObject == null || stringNameImplicit == null || arrayEmptyDef == null
                || callArray == null || callSpan == null || asInt32 == null
                || disposableDispose == null || godotObjDispose == null || variantDispose == null
                || prefixMethod == null) {
                reason = "TargetMetadataMissing";
                return false;
            }

            resolved = new ResolvedTargets {
                SilhouetteMaskType = silType,
                SlotIndexMethod = slotIndex,
                VariantAsGodotObjectMethod = asGodotObject,
                StringNameImplicitMethod = stringNameImplicit,
                ArrayEmptyVariantDefMethod = arrayEmptyDef,
                GodotCallArrayMethod = callArray,
                GodotCallSpanMethod = callSpan,
                VariantAsInt32Method = asInt32,
                DisposableDisposeMethod = disposableDispose,
                GodotObjectDisposeMethod = godotObjDispose,
                VariantDisposeMethod = variantDispose,
                PrefixMethod = prefixMethod
            };
            return true;
        }

        internal static MethodInfo FindZeroArgNonGenericVariantMethod(string name) {
            MethodInfo[] methods = typeof(Variant).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (!m.IsGenericMethod && m.Name == name && m.GetParameters().Length == 0) {
                    return m;
                }
            }
            return null;
        }

        internal static MethodInfo FindStringNameImplicitFromString() {
            MethodInfo[] methods = typeof(StringName).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (m.Name != "op_Implicit" || m.ReturnType != typeof(StringName)) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(string)) {
                    return m;
                }
            }
            return null;
        }

        internal static MethodInfo FindArrayEmptyGenericDefinition() {
            MethodInfo[] methods = typeof(Array).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (m.Name != "Empty" || !m.IsGenericMethodDefinition) continue;
                if (m.GetGenericArguments().Length == 1 && m.GetParameters().Length == 0) {
                    return m;
                }
            }
            return null;
        }

        internal static MethodInfo FindGodotObjectCallReadOnlySpanMethod() {
            MethodInfo[] methods = typeof(GodotObject).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (m.Name != "Call") continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 2
                    && ps[0].ParameterType == typeof(StringName)
                    && ps[1].ParameterType != typeof(Variant[])
                    && ps[1].ParameterType.IsGenericType
                    && ps[1].ParameterType.Name.StartsWith("ReadOnlySpan", StringComparison.Ordinal)) {
                    return m;
                }
            }
            return null;
        }

        internal static bool DetectExternalPatches(
            Assembly spirePokerAssembly,
            Func<MethodBase, bool> checker,
            out string reason
        ) {
            ResolvedTargets resolved;
            string resolveReason;
            if (!TryResolveTargets(spirePokerAssembly, out resolved, out resolveReason)) {
                reason = resolveReason;
                return true;
            }
            return DetectExternalPatches(resolved, checker, out reason);
        }

        private static bool DetectExternalPatches(
            ResolvedTargets resolved,
            Func<MethodBase, bool> checker,
            out string reason
        ) {
            reason = null;
            if (checker == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            MethodBase[] targets = new MethodBase[] {
                resolved.SlotIndexMethod,
                resolved.VariantAsGodotObjectMethod,
                resolved.StringNameImplicitMethod,
                resolved.GodotCallArrayMethod,
                resolved.GodotCallSpanMethod,
                resolved.VariantAsInt32Method,
                resolved.GodotObjectDisposeMethod,
                resolved.VariantDisposeMethod
            };
            string[] names = new string[] {
                "SilhouetteMask.SlotIndex",
                "Variant.AsGodotObject",
                "StringName.op_Implicit(string)",
                "GodotObject.Call(StringName, Variant[])",
                "GodotObject.Call(StringName, ReadOnlySpan<Variant>)",
                "Variant.AsInt32",
                "GodotObject.Dispose",
                "Variant.Dispose"
            };

            for (int i = 0; i < targets.Length; i++) {
                if (targets[i] == null) {
                    reason = "TargetMissing:" + names[i];
                    return true;
                }
                if (checker(targets[i])) {
                    reason = "ExternalPatch:" + names[i];
                    return true;
                }
            }
            return false;
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        internal static bool VerifySlotIndexMorphology(
            Assembly spirePokerAssembly,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            ResolvedTargets resolved;
            string resolveReason;
            if (!TryResolveTargets(spirePokerAssembly, out resolved, out resolveReason)) {
                reason = resolveReason;
                return false;
            }
            return VerifySlotIndexMorphology(resolved, instructionReader, out reason);
        }

        private static bool VerifySlotIndexMorphology(
            ResolvedTargets resolved,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            try {
                if (!VerifySlotIndexMethodBody(resolved.SlotIndexMethod, out reason)) {
                    return false;
                }
                List<CodeInstruction> slotIndexIl = ReadOriginalInstructions(resolved.SlotIndexMethod, instructionReader);
                return VerifySlotIndexExactIl(slotIndexIl, resolved, out reason);
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }
        }

        private static bool VerifySlotIndexMethodBody(MethodInfo slotIndexMethod, out string reason) {
            reason = null;
            MethodBody body = slotIndexMethod != null ? slotIndexMethod.GetMethodBody() : null;
            if (body == null) {
                reason = "SlotIndexMethodBodyMissing";
                return false;
            }

            IList<LocalVariableInfo> locals = body.LocalVariables;
            if (locals == null || locals.Count != 6
                || locals[0].LocalType != typeof(Variant)
                || locals[1].LocalType != typeof(GodotObject)
                || locals[2].LocalType != typeof(Variant)
                || locals[3].LocalType != typeof(GodotObject)
                || locals[4].LocalType != typeof(Variant)
                || locals[5].LocalType != typeof(int)) {
                reason = "SlotIndexLocalSignatureMismatch";
                return false;
            }

            IList<ExceptionHandlingClause> ehClauses = body.ExceptionHandlingClauses;
            if (ehClauses == null || ehClauses.Count != 5) {
                reason = "SlotIndexEhCountMismatch(" + (ehClauses != null ? ehClauses.Count.ToString() : "null") + ")";
                return false;
            }
            for (int i = 0; i < ehClauses.Count; i++) {
                if (ehClauses[i].Flags != ExceptionHandlingClauseOptions.Finally) {
                    reason = "SlotIndexNonFinallyClause@" + i;
                    return false;
                }
            }
            return true;
        }

        private static bool VerifySlotIndexExactIl(List<CodeInstruction> il, ResolvedTargets r, out string reason) {
            reason = null;
            if (il == null || il.Count != 48) {
                reason = "SlotIndexIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            if (IlGuardHelper.CountAllExceptionBlocks(il) != 15) {
                reason = "SlotIndexExceptionBlockCountMismatch";
                return false;
            }

            for (int i = 0; i < il.Count; i++) {
                if (IlGuardHelper.HasBlockType(il[i], ExceptionBlockType.BeginCatchBlock)
                    || IlGuardHelper.HasBlockType(il[i], ExceptionBlockType.BeginFaultBlock)
                    || IlGuardHelper.HasBlockType(il[i], ExceptionBlockType.BeginExceptFilterBlock)) {
                    reason = "SlotIndexUnexpectedCatchOrFaultBlock@" + i;
                    return false;
                }
            }

            bool blocksOk =
                IlGuardHelper.HasBlockType(il[2], ExceptionBlockType.BeginExceptionBlock)
                && IlGuardHelper.HasBlockType(il[5], ExceptionBlockType.BeginExceptionBlock)
                && IlGuardHelper.HasBlockType(il[11], ExceptionBlockType.BeginExceptionBlock)
                && IlGuardHelper.HasBlockType(il[14], ExceptionBlockType.BeginExceptionBlock)
                && IlGuardHelper.HasBlockType(il[20], ExceptionBlockType.BeginExceptionBlock)
                && IlGuardHelper.HasBlockType(il[24], ExceptionBlockType.BeginFinallyBlock)
                && IlGuardHelper.HasBlockType(il[27], ExceptionBlockType.EndExceptionBlock)
                && IlGuardHelper.HasBlockType(il[28], ExceptionBlockType.BeginFinallyBlock)
                && IlGuardHelper.HasBlockType(il[32], ExceptionBlockType.EndExceptionBlock)
                && IlGuardHelper.HasBlockType(il[33], ExceptionBlockType.BeginFinallyBlock)
                && IlGuardHelper.HasBlockType(il[36], ExceptionBlockType.EndExceptionBlock)
                && IlGuardHelper.HasBlockType(il[37], ExceptionBlockType.BeginFinallyBlock)
                && IlGuardHelper.HasBlockType(il[41], ExceptionBlockType.EndExceptionBlock)
                && IlGuardHelper.HasBlockType(il[42], ExceptionBlockType.BeginFinallyBlock)
                && IlGuardHelper.HasBlockType(il[45], ExceptionBlockType.EndExceptionBlock);

            if (!blocksOk) {
                reason = "SlotIndexExceptionBlockPlacementMismatch";
                return false;
            }

            bool prologueOk =
                IlGuardHelper.IsLdargIndex(il[0], 0)
                && IlGuardHelper.IsStlocIndex(il[1], 0)
                && IlGuardHelper.IsLdargaIndex(il[2], 0)
                && IlGuardHelper.IsCallTo(il[3], OpCodes.Call, r.VariantAsGodotObjectMethod)
                && IlGuardHelper.IsStlocIndex(il[4], 1);

            if (!prologueOk) {
                reason = "SlotIndexPrologueMismatch";
                return false;
            }

            bool getDataOk =
                IlGuardHelper.IsLdlocIndex(il[5], 1)
                && il[6].opcode == OpCodes.Ldstr && Equals(il[6].operand, "get_data")
                && IlGuardHelper.IsCallTo(il[7], OpCodes.Call, r.StringNameImplicitMethod)
                && IsCallToArrayEmptyVariant(il[8], r.ArrayEmptyVariantDefMethod)
                && IlGuardHelper.IsCallTo(il[9], OpCodes.Callvirt, r.GodotCallArrayMethod)
                && IlGuardHelper.IsStlocIndex(il[10], 2)
                && IlGuardHelper.IsLdlocaIndex(il[11], 2)
                && IlGuardHelper.IsCallTo(il[12], OpCodes.Call, r.VariantAsGodotObjectMethod)
                && IlGuardHelper.IsStlocIndex(il[13], 3);

            if (!getDataOk) {
                reason = "SlotIndexGetDataStepMismatch";
                return false;
            }

            bool getIndexOk =
                IlGuardHelper.IsLdlocIndex(il[14], 3)
                && il[15].opcode == OpCodes.Ldstr && Equals(il[15].operand, "get_index")
                && IlGuardHelper.IsCallTo(il[16], OpCodes.Call, r.StringNameImplicitMethod)
                && IsCallToArrayEmptyVariant(il[17], r.ArrayEmptyVariantDefMethod)
                && IlGuardHelper.IsCallTo(il[18], OpCodes.Callvirt, r.GodotCallArrayMethod)
                && IlGuardHelper.IsStlocIndex(il[19], 4)
                && IlGuardHelper.IsLdlocaIndex(il[20], 4)
                && IlGuardHelper.IsCallTo(il[21], OpCodes.Call, r.VariantAsInt32Method)
                && IlGuardHelper.IsStlocIndex(il[22], 5)
                && IlGuardHelper.IsBranchTo(il, 23, OpCodes.Leave_S, OpCodes.Leave, 46);

            if (!getIndexOk) {
                reason = "SlotIndexGetIndexStepMismatch";
                return false;
            }

            bool finallyOk =
                IsVariantFinallyDisposeBlock(il, 24, 4, r.DisposableDisposeMethod)
                && IsObjectFinallyDisposeBlock(il, 28, 3, r.DisposableDisposeMethod)
                && IsVariantFinallyDisposeBlock(il, 33, 2, r.DisposableDisposeMethod)
                && IsObjectFinallyDisposeBlock(il, 37, 1, r.DisposableDisposeMethod)
                && IsVariantFinallyDisposeBlock(il, 42, 0, r.DisposableDisposeMethod);

            if (!finallyOk) {
                reason = "SlotIndexFinallyCleanupMismatch";
                return false;
            }

            bool epilogueOk =
                IlGuardHelper.IsLdlocIndex(il[46], 5)
                && il[47].opcode == OpCodes.Ret;

            if (!epilogueOk) {
                reason = "SlotIndexEpilogueMismatch";
                return false;
            }

            return true;
        }

        private static bool IsCallToArrayEmptyVariant(CodeInstruction ci, MethodInfo arrayEmptyDef) {
            if (ci == null || arrayEmptyDef == null || ci.opcode != OpCodes.Call) return false;
            MethodInfo actual = ci.operand as MethodInfo;
            if (actual == null || !actual.IsGenericMethod) return false;
            Type[] genArgs = actual.GetGenericArguments();
            if (genArgs == null || genArgs.Length != 1 || genArgs[0] != typeof(Variant)) return false;
            return IlGuardHelper.MethodEquals(actual.GetGenericMethodDefinition(), arrayEmptyDef);
        }

        private static bool IsVariantFinallyDisposeBlock(
            List<CodeInstruction> il,
            int startIdx,
            int localIndex,
            MethodInfo disposableDispose
        ) {
            return IlGuardHelper.IsLdlocaIndex(il[startIdx], localIndex)
                && il[startIdx + 1].opcode == OpCodes.Constrained
                && Equals(il[startIdx + 1].operand, typeof(Variant))
                && IlGuardHelper.IsCallTo(il[startIdx + 2], OpCodes.Callvirt, disposableDispose)
                && il[startIdx + 3].opcode == OpCodes.Endfinally;
        }

        private static bool IsObjectFinallyDisposeBlock(
            List<CodeInstruction> il,
            int startIdx,
            int localIndex,
            MethodInfo disposableDispose
        ) {
            return IlGuardHelper.IsLdlocIndex(il[startIdx], localIndex)
                && IlGuardHelper.IsBranchTo(il, startIdx + 1, OpCodes.Brfalse_S, OpCodes.Brfalse, startIdx + 4)
                && IlGuardHelper.IsLdlocIndex(il[startIdx + 2], localIndex)
                && IlGuardHelper.IsCallTo(il[startIdx + 3], OpCodes.Callvirt, disposableDispose)
                && il[startIdx + 4].opcode == OpCodes.Endfinally;
        }

        internal static bool ValidateSelfTestResult(SpirePokerSilhouetteSelfTestResult res, out string reason) {
            reason = null;
            if (SpirePokerSilhouetteMaskBridge.IsDegraded) {
                reason = "BridgeDegraded:" + (SpirePokerSilhouetteMaskBridge.DegradeReason ?? "unknown");
                return false;
            }
            if (!string.IsNullOrEmpty(res.FailureDetail)) {
                reason = res.FailureDetail;
                return false;
            }
            if (!res.Passed || !res.MethodStringNamesReadyOk || !res.NestedCallParityOk
                || !res.DirectIndexCallOk || !res.FallbackPreservesVariantOk) {
                reason = "SelfTestProbeFailed(passed=" + res.Passed
                    + ",names=" + res.MethodStringNamesReadyOk
                    + ",nested=" + res.NestedCallParityOk
                    + ",directIdx=" + res.DirectIndexCallOk
                    + ",fbPreserve=" + res.FallbackPreservesVariantOk + ")";
                return false;
            }
            return true;
        }

        private static void EmitSelfTestNote(bool pass, SpirePokerSilhouetteSelfTestResult res, string failReason) {
            string note = string.Format(
                "SPIREPOKER_SILHOUETTE_NATIVE_SELFTEST[pass={0},names={1},nested={2},directIdx={3},fbPreserve={4},diag={5}{6}]",
                pass,
                res.MethodStringNamesReadyOk,
                res.NestedCallParityOk,
                res.DirectIndexCallOk,
                res.FallbackPreservesVariantOk,
                CompatConfig.EnableBasicDiagnostics,
                failReason != null ? ",err=" + failReason : string.Empty
            );
            Diagnostics.EnqueueNote(note);
        }

        public static SpirePokerSilhouetteMaskStats GetStatsSnapshot() {
            SpirePokerSilhouetteMaskStats stats = new SpirePokerSilhouetteMaskStats();
            stats.Installed = _installed;
            bool attempted = Volatile.Read(ref _deferredAttempted) != 0;
            if (_installed || attempted || CompatConfig.EnableSpirePokerSilhouetteMaskFastPath) {
                stats.StatusTag = _statusTag;
            } else {
                stats.StatusTag = CompatConfig.SpirePokerSilhouetteDisabledReason;
            }
            stats.NativeSelfTestState = _nativeSelfTestState;
            stats.FailureReason = _failureReason;
            SpirePokerSilhouetteMaskBridge.ReadCounters(
                out stats.TotalCalls,
                out stats.NativeFastHits,
                out stats.FallbackCalls
            );
            return stats;
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                Volatile.Write(ref _armedAssembly, null);
                Volatile.Write(ref _armedAtStartup, 0);
                Volatile.Write(ref _deferredAttempted, 0);
                _installed = false;
                _statusTag = "NotInstalled";
                _failureReason = null;
                _nativeSelfTestState = "NotRun";
                SpirePokerSilhouetteMaskBridge.ResetForTests();
                Volatile.Write(ref _infoLog, GodotInfoLogAction);
                Volatile.Write(ref _warnLog, GodotWarnLogAction);
            }
        }
    }
}
