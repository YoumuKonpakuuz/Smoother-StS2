using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.ControllerInput;

namespace Sts2PerfCompatFix {
    internal struct ControllerInputsCacheStats {
        public bool Installed;
        public string StatusTag;
        public long TranspilerApplyCount;
        public string FailureReason;
    }

    internal static class ControllerInputsCacheBridge {
        private static StringName[] _cachedProcessInputArray;

        /// <summary>
        /// Lazily captures and reuses a single StringName[] snapshot exclusively for the
        /// verified read-only polling loop inside GodotControllerInputStrategy.ProcessInput(),
        /// leaving public Controller.AllControllerInputs untouched and allocating fresh arrays.
        /// </summary>
        public static StringName[] GetProcessInputControllerInputs() {
            StringName[] cached = Volatile.Read(ref _cachedProcessInputArray);
            if (cached != null) return cached;

            StringName[] fresh = Controller.AllControllerInputs;
            StringName[] existing = Interlocked.CompareExchange(ref _cachedProcessInputArray, fresh, null);
            return existing != null ? existing : fresh;
        }

        internal static void ResetForTests() {
            Volatile.Write(ref _cachedProcessInputArray, null);
        }
    }

    /// <summary>
    /// Caches Controller.AllControllerInputs strictly at the verified read-only call site
    /// GodotControllerInputStrategy.ProcessInput() rather than modifying Controller.get_AllControllerInputs
    /// globally, preserving fresh-array semantics for all external callers.
    /// </summary>
    internal static class ControllerInputsCacheAdapter {
        private static readonly object LifecycleSync = new object();

        private static bool _installAttempted;
        private static bool _installed;
        private static bool _inInitialInstall;
        private static string _statusTag = "NotInstalled";
        private static string _failureReason;
        private static long _transpilerApplyCount;
        private static int _initialApplyCount;

        private static Action<string> _infoLog = GodotInfoLog;
        private static Action<string> _warnLog = GodotWarnLog;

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

        public static void TryInstall(PatchRegistry registry) {
            TryInstall(registry, null, null, GodotInfoLog, GodotWarnLog);
        }

        internal static void TryInstall(
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableControllerInputsCache || registry == null) return;

            string adapterKey = "ControllerInputsCache:" + PatchRegistry.BuildModuleKey("sts2", typeof(Controller).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;

            PropertyInfo prop = typeof(Controller).GetProperty("AllControllerInputs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo allInputsGetter = prop != null ? prop.GetGetMethod(true) : null;
            MethodInfo processInputMethod = typeof(GodotControllerInputStrategy).GetMethod(
                "ProcessInput",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                Type.EmptyTypes,
                null
            );

            if (allInputsGetter == null || processInputMethod == null) {
                _statusTag = "Unsupported(TargetMissing)";
                _failureReason = "TargetMissing";
                registry.Record(adapterKey, "GodotControllerInputStrategy.ProcessInput", HookInstallStatus.Unsupported, _failureReason);
                EmitWarn("[Sts2PerfCompatFix] Controller inputs cache skipped (TargetMissing); vanilla call preserved.");
                return;
            }

            if (checker(allInputsGetter)) {
                _statusTag = "Skipped(ExternalPatch:Controller.AllControllerInputs)";
                _failureReason = "ExternalPatch:Controller.AllControllerInputs";
                registry.Record(adapterKey, "GodotControllerInputStrategy.ProcessInput", HookInstallStatus.Unsupported, _failureReason);
                EmitWarn("[Sts2PerfCompatFix] Controller inputs cache skipped (" + _failureReason + "); vanilla call preserved.");
                return;
            }

            if (checker(processInputMethod)) {
                _statusTag = "Skipped(ExternalPatch:GodotControllerInputStrategy.ProcessInput)";
                _failureReason = "ExternalPatch:GodotControllerInputStrategy.ProcessInput";
                registry.Record(adapterKey, "GodotControllerInputStrategy.ProcessInput", HookInstallStatus.Unsupported, _failureReason);
                EmitWarn("[Sts2PerfCompatFix] Controller inputs cache skipped (" + _failureReason + "); vanilla call preserved.");
                return;
            }

            string morphReason;
            int callIndex;
            if (!VerifyVanillaMorphologies(instructionReader, allInputsGetter, processInputMethod, out callIndex, out morphReason)) {
                _statusTag = "Unsupported(" + morphReason + ")";
                _failureReason = morphReason;
                registry.Record(adapterKey, "GodotControllerInputStrategy.ProcessInput", HookInstallStatus.Unsupported, morphReason);
                EmitWarn("[Sts2PerfCompatFix] Controller inputs cache skipped (" + morphReason + "); vanilla call preserved.");
                return;
            }

            MethodInfo transpiler = typeof(ControllerInputsCacheAdapter).GetMethod(
                "ProcessInputTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "GodotControllerInputStrategy.ProcessInput", HookInstallStatus.Failed, _failureReason);
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "GodotControllerInputStrategy.ProcessInput", processInputMethod, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "PatchFailed";
                        }
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "TranspilerDidNotApplyCleanly(count=" + _initialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "GodotControllerInputStrategy.ProcessInput", HookInstallStatus.Unsupported, _failureReason);
                        return AdapterInstallResult.Failed;
                    }

                    _installed = true;
                    _statusTag = "Active(CallSiteCached)";
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] Controller inputs call-site cache installed on GodotControllerInputStrategy.ProcessInput (callIndex=" + callIndex + ").");
            } else {
                if (!_statusTag.StartsWith("Unsupported(") && !_statusTag.StartsWith("Skipped(")) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] Controller inputs cache failed (" + (_failureReason ?? "InstallFailed") + "); vanilla call preserved.");
            }
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        internal static bool VerifyVanillaMorphologies(
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            MethodInfo allInputsGetter,
            MethodInfo processInputMethod,
            out int callIndex,
            out string reason
        ) {
            callIndex = -1;
            reason = null;

            try {
                List<CodeInstruction> getterIl = ReadOriginalInstructions(allInputsGetter, instructionReader);
                if (!VerifyAllControllerInputsGetterMorphology(getterIl, out reason)) {
                    return false;
                }

                List<CodeInstruction> processIl = ReadOriginalInstructions(processInputMethod, instructionReader);
                if (!VerifyReadOnlyProcessInputCallSite(processIl, allInputsGetter, out callIndex, out reason)) {
                    return false;
                }
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }

            return true;
        }

        internal static bool VerifyAllControllerInputsGetterMorphology(List<CodeInstruction> il, out string reason) {
            reason = null;
            if (il == null || il.Count < 7) {
                reason = "GetterIlTooSmall";
                return false;
            }

            int arrayLen;
            if (!TryGetLdcI4(il[0], out arrayLen) || arrayLen <= 0 || arrayLen > 64) {
                reason = "GetterArrayLenInvalid";
                return false;
            }
            if (il[1].opcode != OpCodes.Newarr || !object.Equals(il[1].operand as Type, typeof(StringName))) {
                reason = "GetterNewarrMismatch";
                return false;
            }

            int expectedCount = 2 + arrayLen * 4 + 1;
            if (il.Count != expectedCount || il[il.Count - 1].opcode != OpCodes.Ret) {
                reason = "GetterIlCountMismatch(" + il.Count + "!=" + expectedCount + ")";
                return false;
            }

            for (int k = 0; k < arrayLen; k++) {
                int baseIdx = 2 + k * 4;
                int elemIdx;
                if (il[baseIdx].opcode != OpCodes.Dup
                    || !TryGetLdcI4(il[baseIdx + 1], out elemIdx) || elemIdx != k
                    || il[baseIdx + 2].opcode != OpCodes.Ldsfld
                    || il[baseIdx + 3].opcode != OpCodes.Stelem_Ref) {
                    reason = "GetterElementPatternMismatch@" + k;
                    return false;
                }
                FieldInfo fi = il[baseIdx + 2].operand as FieldInfo;
                if (fi == null || fi.DeclaringType != typeof(Controller) || fi.FieldType != typeof(StringName) || !fi.IsInitOnly) {
                    reason = "GetterFieldNotInitOnlyStringName@" + k;
                    return false;
                }
            }

            return true;
        }

        internal static bool VerifyReadOnlyProcessInputCallSite(
            List<CodeInstruction> il,
            MethodInfo allInputsGetter,
            out int callIndex,
            out string reason
        ) {
            callIndex = -1;
            reason = null;

            if (il == null || il.Count < 6 || allInputsGetter == null) {
                reason = "ProcessInputIlTooSmall";
                return false;
            }

            int matchCount = 0;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt)
                    && IlGuardHelper.MethodEquals(ci.operand as MethodInfo, allInputsGetter)) {
                    callIndex = i;
                    matchCount++;
                }
            }

            if (matchCount != 1) {
                reason = "CallSiteCountMismatch(" + matchCount + ")";
                return false;
            }

            if (callIndex + 1 >= il.Count) {
                reason = "CallSiteAtEndOfMethod";
                return false;
            }
            int arrLocal = IlGuardHelper.GetStlocIndex(il[callIndex + 1]);
            if (arrLocal < 0) {
                reason = "CallSiteNotStoredDirectlyInLocal";
                return false;
            }

            bool sawReadElem = false;
            bool sawReadLen = false;
            for (int i = 0; i < il.Count; i++) {
                if (i == callIndex + 1) continue;
                CodeInstruction ci = il[i];
                if (IlGuardHelper.IsStlocIndex(ci, arrLocal) || IlGuardHelper.IsLdlocaIndex(ci, arrLocal)) {
                    reason = "ArrayLocalMutatedOrAliased@" + i;
                    return false;
                }
                if (IlGuardHelper.IsLdlocIndex(ci, arrLocal)) {
                    // Check bounded read-only usage patterns:
                    //   ldloc <arr>; ldlen
                    //   ldloc <arr>; <index-load>; ldelem.ref
                    if (i + 1 < il.Count && il[i + 1].opcode == OpCodes.Ldlen) {
                        sawReadLen = true;
                        continue;
                    }
                    if (i + 2 < il.Count && il[i + 2].opcode == OpCodes.Ldelem_Ref) {
                        sawReadElem = true;
                        continue;
                    }
                    reason = "ArrayLocalUnsafeUse@" + i;
                    return false;
                }
            }

            if (!sawReadElem || !sawReadLen) {
                reason = "ReadOnlyLoopPatternMissing";
                return false;
            }

            return true;
        }

        private static bool TryGetLdcI4(CodeInstruction ci, out int val) {
            val = 0;
            if (ci == null) return false;
            OpCode op = ci.opcode;
            if (op == OpCodes.Ldc_I4_0) { val = 0; return true; }
            if (op == OpCodes.Ldc_I4_1) { val = 1; return true; }
            if (op == OpCodes.Ldc_I4_2) { val = 2; return true; }
            if (op == OpCodes.Ldc_I4_3) { val = 3; return true; }
            if (op == OpCodes.Ldc_I4_4) { val = 4; return true; }
            if (op == OpCodes.Ldc_I4_5) { val = 5; return true; }
            if (op == OpCodes.Ldc_I4_6) { val = 6; return true; }
            if (op == OpCodes.Ldc_I4_7) { val = 7; return true; }
            if (op == OpCodes.Ldc_I4_8) { val = 8; return true; }
            if (op == OpCodes.Ldc_I4_S) {
                if (ci.operand is sbyte) { val = (sbyte)ci.operand; return true; }
                if (ci.operand is byte) { val = (sbyte)(byte)ci.operand; return true; }
                if (ci.operand is int) { val = (int)ci.operand; return true; }
                return false;
            }
            if (op == OpCodes.Ldc_I4 && ci.operand is int) {
                val = (int)ci.operand;
                return true;
            }
            return false;
        }

        private static IEnumerable<CodeInstruction> ProcessInputTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);

            PropertyInfo prop = typeof(Controller).GetProperty("AllControllerInputs", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo allInputsGetter = prop != null ? prop.GetGetMethod(true) : null;
            MethodInfo bridgeMethod = typeof(ControllerInputsCacheBridge).GetMethod(
                "GetProcessInputControllerInputs",
                BindingFlags.Public | BindingFlags.Static,
                null,
                Type.EmptyTypes,
                null
            );

            int callIndex;
            string failReason = null;
            if (allInputsGetter == null || bridgeMethod == null
                || !VerifyReadOnlyProcessInputCallSite(original, allInputsGetter, out callIndex, out failReason)) {
                string reason = (allInputsGetter == null || bridgeMethod == null) ? "BridgeOrTargetMissing" : failReason;
                if (_inInitialInstall) {
                    _failureReason = reason;
                } else {
                    _installed = false;
                    _failureReason = reason;
                    _statusTag = "Deactivated(" + reason + ")";
                    EmitWarn("[Sts2PerfCompatFix] Controller inputs cache deactivated on re-transpile: " + reason);
                    Diagnostics.EnqueueNote("CONTROLLER_INPUTS_CACHE_DEACTIVATED reason=" + reason);
                }
                return original;
            }

            if (_inInitialInstall) {
                _initialApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);

            List<CodeInstruction> rewritten = new List<CodeInstruction>(original.Count);
            for (int i = 0; i < original.Count; i++) {
                CodeInstruction src = original[i];
                CodeInstruction copy = i == callIndex
                    ? new CodeInstruction(OpCodes.Call, bridgeMethod)
                    : new CodeInstruction(src.opcode, src.operand);
                if (src.labels != null && src.labels.Count > 0) {
                    copy.labels.AddRange(src.labels);
                }
                if (src.blocks != null && src.blocks.Count > 0) {
                    copy.blocks.AddRange(src.blocks);
                }
                rewritten.Add(copy);
            }
            return rewritten;
        }

        public static ControllerInputsCacheStats GetStatsSnapshot() {
            ControllerInputsCacheStats st = new ControllerInputsCacheStats();
            st.Installed = _installed;
            if (_installed || _installAttempted) {
                st.StatusTag = _statusTag;
            } else {
                st.StatusTag = CompatConfig.EnableControllerInputsCache ? _statusTag : CompatConfig.ControllerInputsCacheDisabledReason;
            }
            st.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);
            st.FailureReason = _failureReason;
            return st;
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _installAttempted = false;
                _installed = false;
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _failureReason = null;
                _initialApplyCount = 0;
                Interlocked.Exchange(ref _transpilerApplyCount, 0L);
                ControllerInputsCacheBridge.ResetForTests();
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }
    }
}
