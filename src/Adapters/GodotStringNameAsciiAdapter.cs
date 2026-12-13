using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using Godot;
using Godot.NativeInterop;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    internal struct GodotStringNameAsciiStats {
        public bool Installed;
        public string StatusTag;
        public long TranspilerApplyCount;
        public long TotalCalls;
        public long AsciiFastHits;
        public long FallbackCalls;
        public string FailureReason;
    }

    internal static unsafe class GodotStringNameAsciiBridge {
        private static long _totalCalls;
        private static long _asciiFastHits;
        private static long _fallbackCalls;

        /// <summary>
        /// Fast path for Godot.StringName.ToString() replacing ONLY the single
        /// Marshaling.ConvertStringToManaged call while preserving native acquisition and
        /// the original finally/Dispose lifetime block.
        /// Handles little-endian 1..128 ASCII code points via stackalloc; delegates
        /// null/empty/long/non-ASCII/invalid code points verbatim to Marshaling.ConvertStringToManaged.
        /// </summary>
        public static string ConvertStringToManagedAsciiFast(ref godot_string value) {
            bool trackStats = CompatConfig.EnableBasicDiagnostics;
            if (trackStats) {
                Interlocked.Increment(ref _totalCalls);
            }

            if (!BitConverter.IsLittleEndian) {
                if (trackStats) Interlocked.Increment(ref _fallbackCalls);
                return Marshaling.ConvertStringToManaged(value);
            }

            IntPtr buffer = value.Buffer;
            if (buffer == IntPtr.Zero) {
                if (trackStats) Interlocked.Increment(ref _fallbackCalls);
                return Marshaling.ConvertStringToManaged(value);
            }

            int size = value.Size;
            if (size <= 1 || size > 129) {
                if (trackStats) Interlocked.Increment(ref _fallbackCalls);
                return Marshaling.ConvertStringToManaged(value);
            }

            int count = size - 1;
            uint* input = (uint*)buffer;
            char* output = stackalloc char[count];
            for (int i = 0; i < count; i++) {
                uint c = input[i];
                if (c > 127) {
                    if (trackStats) Interlocked.Increment(ref _fallbackCalls);
                    return Marshaling.ConvertStringToManaged(value);
                }
                output[i] = (char)c;
            }

            if (trackStats) {
                Interlocked.Increment(ref _asciiFastHits);
            }
            return new string(output, 0, count);
        }

        internal static void ReadCounters(out long total, out long fastHits, out long fallbacks) {
            total = Interlocked.Read(ref _totalCalls);
            fastHits = Interlocked.Read(ref _asciiFastHits);
            fallbacks = Interlocked.Read(ref _fallbackCalls);
        }

        internal static void ResetCounters() {
            Interlocked.Exchange(ref _totalCalls, 0);
            Interlocked.Exchange(ref _asciiFastHits, 0);
            Interlocked.Exchange(ref _fallbackCalls, 0);
        }
    }

    /// <summary>
    /// Installs an exact IL transpiler on Godot.StringName.ToString() rewriting only its
    /// single Marshaling.ConvertStringToManaged call after validating GodotSharp IL morphology,
    /// parameter/return signature parity, and absence of external Harmony patches.
    /// </summary>
    internal static class GodotStringNameAsciiAdapter {
        private static readonly object LifecycleSync = new object();

        private static bool _installAttempted;
        private static bool _installed;
        private static bool _inInitialInstall;
        private static string _statusTag = "NotInstalled";
        private static string _failureReason;
        private static long _transpilerApplyCount;
        private static int _initialApplyCount;
        private static int _nativeSelfTestRan;

        private static MethodInfo _originalConverter;
        private static MethodInfo _replacementConverter;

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
            if (!CompatConfig.EnableGodotStringNameAsciiFastPath || registry == null) return;

            string adapterKey = "GodotStringNameAscii:" + PatchRegistry.BuildModuleKey("GodotSharp", typeof(StringName).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            MethodInfo toStringTarget = typeof(StringName).GetMethod(
                "ToString",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null
            );
            MethodInfo originalConverter = typeof(Marshaling).GetMethod(
                "ConvertStringToManaged",
                BindingFlags.Public | BindingFlags.Static
            );
            MethodInfo replacementConverter = typeof(GodotStringNameAsciiBridge).GetMethod(
                "ConvertStringToManagedAsciiFast",
                BindingFlags.Public | BindingFlags.Static
            );

            if (toStringTarget == null || originalConverter == null || replacementConverter == null) {
                RecordSkip(registry, adapterKey, "TargetOrConverterMissing", true);
                return;
            }
            ParameterInfo[] origParams = originalConverter.GetParameters();
            ParameterInfo[] repParams = replacementConverter.GetParameters();
            if (toStringTarget.ReturnType != typeof(string)
                || originalConverter.ReturnType != typeof(string)
                || replacementConverter.ReturnType != typeof(string)
                || origParams.Length != 1
                || repParams.Length != 1
                || origParams[0].ParameterType != repParams[0].ParameterType) {
                RecordSkip(registry, adapterKey, "ConverterSignatureMismatch", true);
                return;
            }

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            string extReason;
            if (DetectExternalPatches(toStringTarget, originalConverter, checker, out extReason)) {
                RecordSkip(registry, adapterKey, extReason, false);
                return;
            }

            string morphReason;
            if (!VerifyGodotStringMorphologies(toStringTarget, originalConverter, instructionReader, out morphReason)) {
                RecordSkip(registry, adapterKey, morphReason, true);
                return;
            }

            MethodInfo transpiler = typeof(GodotStringNameAsciiAdapter).GetMethod(
                "StringNameToStringTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "StringName.ToString", HookInstallStatus.Failed, _failureReason);
                return;
            }

            _originalConverter = originalConverter;
            _replacementConverter = replacementConverter;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "StringName.ToString", toStringTarget, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) _failureReason = "PatchFailed";
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "TranspilerDidNotApplyCleanly(count=" + _initialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "StringName.ToString", HookInstallStatus.Unsupported, _failureReason);
                        return AdapterInstallResult.Failed;
                    }

                    _installed = true;
                    _statusTag = "Active(Patched)";
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] Godot StringName.ToString ASCII fast-path installed.");
            } else {
                if (!_statusTag.StartsWith("Unsupported(") && !_statusTag.StartsWith("Skipped(")) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] Godot StringName.ToString ASCII fast-path failed (" + (_failureReason ?? "InstallFailed") + "); vanilla converter preserved.");
            }
        }

        private static void RecordSkip(PatchRegistry registry, string adapterKey, string reason, bool unsupported) {
            _statusTag = (unsupported ? "Unsupported(" : "Skipped(") + reason + ")";
            _failureReason = reason;
            registry.Record(adapterKey, "StringName.ToString", HookInstallStatus.Unsupported, reason);
            EmitWarn("[Sts2PerfCompatFix] Godot StringName.ToString ASCII fast-path skipped (" + reason + "); vanilla converter preserved.");
        }

        internal static bool DetectExternalPatches(
            MethodInfo toStringTarget,
            MethodInfo originalConverter,
            Func<MethodBase, bool> checker,
            out string reason
        ) {
            reason = null;
            if (checker == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            PropertyInfo isEmptyProp = typeof(StringName).GetProperty("IsEmpty", BindingFlags.Public | BindingFlags.Instance);
            MethodBase getIsEmpty = isEmptyProp != null ? isEmptyProp.GetGetMethod(true) : null;
            PropertyInfo bufProp = typeof(godot_string).GetProperty("Buffer", BindingFlags.Public | BindingFlags.Instance);
            MethodBase getBuffer = bufProp != null ? bufProp.GetGetMethod(true) : null;
            PropertyInfo sizeProp = typeof(godot_string).GetProperty("Size", BindingFlags.Public | BindingFlags.Instance);
            MethodBase getSize = sizeProp != null ? sizeProp.GetGetMethod(true) : null;
            MethodBase disposeMethod = typeof(godot_string).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

            MethodBase[] targets = new MethodBase[] {
                toStringTarget,
                getIsEmpty,
                originalConverter,
                getBuffer,
                getSize,
                disposeMethod
            };
            string[] names = new string[] {
                "StringName.ToString",
                "StringName.IsEmpty",
                "Marshaling.ConvertStringToManaged",
                "godot_string.Buffer",
                "godot_string.Size",
                "godot_string.Dispose"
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

        internal static bool VerifyGodotStringMorphologies(
            MethodInfo toStringTarget,
            MethodInfo originalConverter,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            try {
                List<CodeInstruction> toStringIl = ReadOriginalInstructions(toStringTarget, instructionReader);
                if (!VerifyStringNameToStringMorphology(toStringIl, originalConverter, out reason)) {
                    return false;
                }
                List<CodeInstruction> convIl = ReadOriginalInstructions(originalConverter, instructionReader);
                if (!VerifyConvertStringToManagedMorphology(convIl, out reason)) {
                    return false;
                }
                return true;
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }
        }

        private static bool MethodEquals(MethodInfo a, MethodInfo b) {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.MetadataToken == b.MetadataToken && a.Module == b.Module;
        }

        internal static bool VerifyStringNameToStringMorphology(
            List<CodeInstruction> il,
            MethodInfo originalConverter,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 23) {
                reason = "ToStringIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            PropertyInfo isEmptyProp = typeof(StringName).GetProperty("IsEmpty", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getIsEmpty = isEmptyProp != null ? isEmptyProp.GetGetMethod(true) : null;
            FieldInfo nativeValueField = typeof(StringName).GetField("NativeValue", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo emptyStringField = typeof(string).GetField("Empty", BindingFlags.Public | BindingFlags.Static);
            MethodInfo gsDispose = typeof(godot_string).GetMethod("Dispose", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);

            Type movableType = typeof(godot_string_name).GetNestedType("movable", BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo movableExplicit = movableType != null
                ? movableType.GetMethod("op_Explicit", BindingFlags.Public | BindingFlags.Static, null, new Type[] { movableType }, null)
                : null;
            Type nativeFuncsType = typeof(godot_string).Assembly.GetType("Godot.NativeInterop.NativeFuncs", false);
            MethodInfo asStringNative = nativeFuncsType != null
                ? nativeFuncsType.GetMethod("godotsharp_string_name_as_string", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                : null;

            if (getIsEmpty == null || nativeValueField == null || emptyStringField == null
                || gsDispose == null || movableExplicit == null || asStringNative == null || originalConverter == null) {
                reason = "ToStringMetadataMissing";
                return false;
            }

            bool structureOk =
                il[0].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsCallTo(il[1], OpCodes.Call, getIsEmpty)
                && IlGuardHelper.IsBranchTo(il, 2, OpCodes.Brfalse_S, OpCodes.Brfalse, 5)
                && IlGuardHelper.IsFieldAccess(il[3], OpCodes.Ldsfld, emptyStringField)
                && il[4].opcode == OpCodes.Ret
                && il[5].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsFieldAccess(il[6], OpCodes.Ldfld, nativeValueField)
                && IlGuardHelper.IsCallTo(il[7], OpCodes.Call, movableExplicit)
                && IlGuardHelper.IsStlocIndex(il[8], 0)
                && IlGuardHelper.IsLdlocaIndex(il[9], 1)
                && IlGuardHelper.IsLdlocaIndex(il[10], 0)
                && IlGuardHelper.IsCallTo(il[11], OpCodes.Call, asStringNative)
                && IlGuardHelper.IsLdlocIndex(il[12], 1)
                && IlGuardHelper.IsStlocIndex(il[13], 2)
                && IlGuardHelper.IsLdlocaIndex(il[14], 1)
                && IlGuardHelper.IsCallTo(il[15], OpCodes.Call, originalConverter)
                && IlGuardHelper.IsStlocIndex(il[16], 3)
                && IlGuardHelper.IsBranchTo(il, 17, OpCodes.Leave_S, OpCodes.Leave, 21)
                && IlGuardHelper.IsLdlocaIndex(il[18], 2)
                && IlGuardHelper.IsCallTo(il[19], OpCodes.Call, gsDispose)
                && il[20].opcode == OpCodes.Endfinally
                && IlGuardHelper.IsLdlocIndex(il[21], 3)
                && il[22].opcode == OpCodes.Ret;

            if (!structureOk) {
                reason = "ToStringStructureMismatch";
                return false;
            }

            if (IlGuardHelper.CountAllExceptionBlocks(il) != 3
                || !IlGuardHelper.HasBlockType(il[14], ExceptionBlockType.BeginExceptionBlock)
                || !IlGuardHelper.HasBlockType(il[18], ExceptionBlockType.BeginFinallyBlock)
                || !IlGuardHelper.HasBlockType(il[20], ExceptionBlockType.EndExceptionBlock)) {
                reason = "ToStringExceptionRegionMismatch";
                return false;
            }
            return true;
        }

        internal static bool VerifyConvertStringToManagedMorphology(
            List<CodeInstruction> il,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 29) {
                reason = "ConvertIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            PropertyInfo bufProp = typeof(godot_string).GetProperty("Buffer", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getBuffer = bufProp != null ? bufProp.GetGetMethod(true) : null;
            PropertyInfo sizeProp = typeof(godot_string).GetProperty("Size", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getSize = sizeProp != null ? sizeProp.GetGetMethod(true) : null;
            FieldInfo intPtrZeroField = typeof(IntPtr).GetField("Zero", BindingFlags.Public | BindingFlags.Static);
            FieldInfo emptyStringField = typeof(string).GetField("Empty", BindingFlags.Public | BindingFlags.Static);
            PropertyInfo utf32Prop = typeof(Encoding).GetProperty("UTF32", BindingFlags.Public | BindingFlags.Static);
            MethodInfo getUtf32 = utf32Prop != null ? utf32Prop.GetGetMethod(true) : null;
            MethodInfo encodingGetString = typeof(Encoding).GetMethod(
                "GetString",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(byte).MakePointerType(), typeof(int) },
                null
            );

            if (getBuffer == null || getSize == null || intPtrZeroField == null
                || emptyStringField == null || getUtf32 == null || encodingGetString == null) {
                reason = "ConvertMetadataMissing";
                return false;
            }

            bool structureOk =
                il[0].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsCallTo(il[1], OpCodes.Call, getBuffer)
                && IlGuardHelper.IsFieldAccess(il[2], OpCodes.Ldsfld, intPtrZeroField)
                && IlGuardHelper.IsBranchTo(il, 3, OpCodes.Bne_Un_S, OpCodes.Bne_Un, 6)
                && IlGuardHelper.IsFieldAccess(il[4], OpCodes.Ldsfld, emptyStringField)
                && il[5].opcode == OpCodes.Ret
                && il[6].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsCallTo(il[7], OpCodes.Call, getBuffer)
                && IlGuardHelper.IsStlocIndex(il[8], 0)
                && il[9].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsCallTo(il[10], OpCodes.Call, getSize)
                && IlGuardHelper.IsStlocIndex(il[11], 1)
                && IlGuardHelper.IsLdlocIndex(il[12], 1)
                && IlGuardHelper.IsBranchTo(il, 13, OpCodes.Brtrue_S, OpCodes.Brtrue, 16)
                && IlGuardHelper.IsFieldAccess(il[14], OpCodes.Ldsfld, emptyStringField)
                && il[15].opcode == OpCodes.Ret
                && IlGuardHelper.IsLdlocIndex(il[16], 1)
                && il[17].opcode == OpCodes.Ldc_I4_1
                && il[18].opcode == OpCodes.Sub
                && IlGuardHelper.IsStlocIndex(il[19], 1)
                && IlGuardHelper.IsLdlocIndex(il[20], 1)
                && il[21].opcode == OpCodes.Ldc_I4_4
                && il[22].opcode == OpCodes.Mul
                && IlGuardHelper.IsStlocIndex(il[23], 2)
                && IlGuardHelper.IsCallTo(il[24], OpCodes.Call, getUtf32)
                && IlGuardHelper.IsLdlocIndex(il[25], 0)
                && IlGuardHelper.IsLdlocIndex(il[26], 2)
                && IlGuardHelper.IsCallTo(il[27], OpCodes.Callvirt, encodingGetString)
                && il[28].opcode == OpCodes.Ret;

            if (!structureOk || IlGuardHelper.CountAllExceptionBlocks(il) != 0) {
                reason = "ConvertMorphologyMismatch";
                return false;
            }
            return true;
        }

        private static IEnumerable<CodeInstruction> StringNameToStringTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            if (_originalConverter == null || _replacementConverter == null) {
                HandleTranspilerFailure("ConverterStateMissing");
                return original;
            }

            string failReason = null;
            if (!VerifyStringNameToStringMorphology(original, _originalConverter, out failReason)) {
                HandleTranspilerFailure(failReason ?? "ToStringMorphologyChanged");
                return original;
            }

            List<CodeInstruction> rewritten = new List<CodeInstruction>(original.Count);
            int matches = 0;
            for (int i = 0; i < original.Count; i++) {
                CodeInstruction c = new CodeInstruction(original[i]);
                if ((c.opcode == OpCodes.Call || c.opcode == OpCodes.Callvirt)
                    && MethodEquals(c.operand as MethodInfo, _originalConverter)) {
                    c.opcode = OpCodes.Call;
                    c.operand = _replacementConverter;
                    matches++;
                }
                rewritten.Add(c);
            }

            if (matches != 1) {
                HandleTranspilerFailure("ExpectedSingleConverterCall(" + matches + ")");
                return original;
            }

            if (_inInitialInstall) {
                _initialApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);
            return rewritten;
        }

        private static void HandleTranspilerFailure(string reason) {
            if (_inInitialInstall) {
                _failureReason = reason;
            } else {
                _installed = false;
                _failureReason = reason;
                _statusTag = "Deactivated(" + reason + ")";
                EmitWarn("[Sts2PerfCompatFix] Godot StringName.ToString ASCII fast-path deactivated on re-transpile: " + reason);
                Diagnostics.EnqueueNote("STRINGNAME_ASCII_DEACTIVATED reason=" + reason);
            }
        }

        public static GodotStringNameAsciiStats GetStatsSnapshot() {
            GodotStringNameAsciiStats stats = new GodotStringNameAsciiStats();
            stats.Installed = _installed;
            stats.StatusTag = _statusTag;
            stats.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);
            stats.FailureReason = _failureReason;
            GodotStringNameAsciiBridge.ReadCounters(out stats.TotalCalls, out stats.AsciiFastHits, out stats.FallbackCalls);
            return stats;
        }

        public static void TryRunNativeSelfTestOnceOnMainThread() {
            if (Volatile.Read(ref _nativeSelfTestRan) != 0) return;
            if (!CompatConfig.EnableBasicDiagnostics
                || !CompatConfig.EnableGodotStringNameAsciiFastPath
                || !_installed) {
                return;
            }
            try {
                if (Engine.GetMainLoop() == null) return;
            } catch {
                return;
            }
            if (Interlocked.CompareExchange(ref _nativeSelfTestRan, 1, 0) != 0) return;

            bool emptyOk = false;
            bool asciiOk = false;
            bool cjkOk = false;
            bool emojiOk = false;
            bool len129Ok = false;
            long fastDelta = 0;
            long fbDelta = 0;
            string errDetail = null;

            long t0, f0, b0;
            GodotStringNameAsciiBridge.ReadCounters(out t0, out f0, out b0);
            try {
                string asciiInput = "Sts2Perf_NCard_Probe";
                string cjkInput = "\u661f\u754c\u795e\u5149_\u6d4b\u8bd5";
                string emojiInput = "\ud83d\udd25";
                string longInput = new string('A', 129);

                StringName snEmpty = new StringName(string.Empty);
                try {
                    emptyOk = string.Equals(snEmpty.ToString(), string.Empty, StringComparison.Ordinal);
                } finally {
                    snEmpty.Dispose();
                }

                StringName snAscii = new StringName(asciiInput);
                try {
                    asciiOk = string.Equals(snAscii.ToString(), asciiInput, StringComparison.Ordinal);
                } finally {
                    snAscii.Dispose();
                }

                StringName snCjk = new StringName(cjkInput);
                try {
                    cjkOk = string.Equals(snCjk.ToString(), cjkInput, StringComparison.Ordinal);
                } finally {
                    snCjk.Dispose();
                }

                StringName snEmoji = new StringName(emojiInput);
                try {
                    emojiOk = string.Equals(snEmoji.ToString(), emojiInput, StringComparison.Ordinal);
                } finally {
                    snEmoji.Dispose();
                }

                StringName snLong = new StringName(longInput);
                try {
                    len129Ok = string.Equals(snLong.ToString(), longInput, StringComparison.Ordinal);
                } finally {
                    snLong.Dispose();
                }
            } catch (Exception ex) {
                errDetail = ex.GetType().Name;
            }

            long t1, f1, b1;
            GodotStringNameAsciiBridge.ReadCounters(out t1, out f1, out b1);
            fastDelta = f1 - f0;
            fbDelta = b1 - b0;
            bool pass = (errDetail == null) && emptyOk && asciiOk && cjkOk && emojiOk && len129Ok && fastDelta >= 1 && fbDelta >= 3;
            string note = string.Format(
                "STRINGNAME_ASCII_NATIVE_SELFTEST[pass={0},empty={1},ascii={2},cjk={3},emoji={4},len129={5},fastDelta={6},fbDelta={7}{8}]",
                pass,
                emptyOk ? "ok" : "fail",
                asciiOk ? "ok" : "fail",
                cjkOk ? "ok" : "fail",
                emojiOk ? "ok" : "fail",
                len129Ok ? "ok" : "fail",
                fastDelta,
                fbDelta,
                errDetail != null ? ",err=" + errDetail : string.Empty
            );
            Diagnostics.EnqueueNote(note);
            if (!pass) {
                EmitWarn("[Sts2PerfCompatFix] " + note);
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _installAttempted = false;
                _installed = false;
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _failureReason = null;
                Interlocked.Exchange(ref _transpilerApplyCount, 0);
                Interlocked.Exchange(ref _nativeSelfTestRan, 0);
                _initialApplyCount = 0;
                _originalConverter = null;
                _replacementConverter = null;
                GodotStringNameAsciiBridge.ResetCounters();
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }
    }
}
