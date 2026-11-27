using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    /// <summary>
    /// Shared validity, cache-eviction, reflection, and Harmony morphology helpers
    /// used across RegentCardsAnimeRework compatibility & scope adapters.
    /// </summary>
    internal static class RegentCommon {
        internal static bool SuppressGodotLogForTests = false;
        internal static Func<object, bool> TestValidityOverride = null;

        private static long _evictedCacheTextures;
        private static long _skippedDisposedReadsWrites;

        public static long EvictedCacheTextures {
            get { return Interlocked.Read(ref _evictedCacheTextures); }
        }

        public static long SkippedDisposedReadsWrites {
            get { return Interlocked.Read(ref _skippedDisposedReadsWrites); }
        }

        public static bool TryCompleteDeferredAssemblyInstall(
            object lifecycleSync,
            ref WeakReference deferredAssembly,
            PatchRegistry registry,
            Func<Assembly, PatchRegistry, bool> installFn
        ) {
            if (registry == null || installFn == null) return false;
            if (Volatile.Read(ref deferredAssembly) == null) return false;
            WeakReference wr;
            lock (lifecycleSync) {
                wr = deferredAssembly;
            }
            if (wr == null) return false;
            Assembly asm = wr.Target as Assembly;
            if (asm == null) {
                lock (lifecycleSync) {
                    if (object.ReferenceEquals(deferredAssembly, wr)) {
                        Volatile.Write(ref deferredAssembly, null);
                    }
                }
                return false;
            }
            return installFn(asm, registry);
        }

        public static void ResetStatsForTests() {
            Interlocked.Exchange(ref _evictedCacheTextures, 0L);
            Interlocked.Exchange(ref _skippedDisposedReadsWrites, 0L);
            TestValidityOverride = null;
        }

        public static void RecordCacheEviction() {
            if (CompatConfig.EnableBasicDiagnostics || TestValidityOverride != null) {
                Interlocked.Increment(ref _evictedCacheTextures);
            }
        }

        public static void RecordDisposedSkip() {
            if (CompatConfig.EnableBasicDiagnostics || TestValidityOverride != null) {
                Interlocked.Increment(ref _skippedDisposedReadsWrites);
            }
        }

        public static bool SafeAssignTextureRectTexture(TextureRect rect, Texture2D tex, Action onDisposedSkip) {
            if (rect == null || !IsValidObject(rect)) {
                return false;
            }
            if (!IsNullOrValidObject(tex)) {
                RecordDisposedSkip();
                if (onDisposedSkip != null) onDisposedSkip();
                return false;
            }
            rect.Texture = tex;
            return true;
        }

        public static bool SafeAssignCanvasItemMaterial(CanvasItem item, Material mat, Action onDisposedSkip) {
            if (item == null || !IsValidObject(item)) {
                return false;
            }
            if (!IsNullOrValidObject(mat)) {
                RecordDisposedSkip();
                if (onDisposedSkip != null) onDisposedSkip();
                return false;
            }
            item.Material = mat;
            return true;
        }

        public static int CountAndRewriteMethodCalls(
            List<CodeInstruction> srcIl,
            MethodInfo expectedCallee1,
            MethodInfo replacementCallee1,
            MethodInfo expectedCallee2,
            MethodInfo replacementCallee2,
            List<CodeInstruction> dstIl,
            out int count1,
            out int count2,
            out string reason
        ) {
            count1 = 0;
            count2 = 0;
            reason = null;
            if (srcIl == null || srcIl.Count == 0) {
                reason = "NullOrEmptyIl";
                return -1;
            }

            for (int i = 0; i < srcIl.Count; i++) {
                CodeInstruction ci = srcIl[i];
                MethodInfo callee = (ci != null && (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call))
                    ? (ci.operand as MethodInfo)
                    : null;
                if (callee != null && expectedCallee1 != null && replacementCallee1 != null && IlGuardHelper.MethodEquals(callee, expectedCallee1)) {
                    count1++;
                    if (dstIl != null) {
                        CodeInstruction repl = new CodeInstruction(ci);
                        repl.opcode = OpCodes.Call;
                        repl.operand = replacementCallee1;
                        dstIl.Add(repl);
                    }
                } else if (callee != null && expectedCallee2 != null && replacementCallee2 != null && IlGuardHelper.MethodEquals(callee, expectedCallee2)) {
                    count2++;
                    if (dstIl != null) {
                        CodeInstruction repl = new CodeInstruction(ci);
                        repl.opcode = OpCodes.Call;
                        repl.operand = replacementCallee2;
                        dstIl.Add(repl);
                    }
                } else if (dstIl != null && ci != null) {
                    dstIl.Add(new CodeInstruction(ci));
                }
            }
            return count1 + count2;
        }

        public static Func<object, object> BuildFieldGetter(Type ownerType, FieldInfo field) {
            if (ownerType == null || field == null) return null;
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentFldGet_" + ownerType.Name + "_" + field.Name,
                    typeof(object),
                    new Type[] { typeof(object) },
                    typeof(RegentCommon).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, ownerType);
                il.Emit(OpCodes.Ldfld, field);
                if (field.FieldType.IsValueType) il.Emit(OpCodes.Box, field.FieldType);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
            } catch {
                return null;
            }
        }

        public static Func<object, object> BuildRefPropertyGetter(Type ownerType, PropertyInfo prop) {
            MethodInfo getter = prop != null ? prop.GetGetMethod(true) : null;
            if (ownerType == null || getter == null || prop.PropertyType.IsValueType) return null;
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentRefGet_" + ownerType.Name + "_" + prop.Name,
                    typeof(object),
                    new Type[] { typeof(object) },
                    typeof(RegentCommon).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, ownerType);
                il.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter);
                il.Emit(OpCodes.Ret);
                return (Func<object, object>)dm.CreateDelegate(typeof(Func<object, object>));
            } catch {
                return null;
            }
        }

        public static Func<object, int> BuildIntPropertyGetter(Type ownerType, PropertyInfo prop) {
            MethodInfo getter = prop != null ? prop.GetGetMethod(true) : null;
            if (ownerType == null || getter == null || prop.PropertyType != typeof(int)) return null;
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentIntGet_" + ownerType.Name + "_" + prop.Name,
                    typeof(int),
                    new Type[] { typeof(object) },
                    typeof(RegentCommon).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, ownerType);
                il.Emit(getter.IsVirtual ? OpCodes.Callvirt : OpCodes.Call, getter);
                il.Emit(OpCodes.Ret);
                return (Func<object, int>)dm.CreateDelegate(typeof(Func<object, int>));
            } catch {
                return null;
            }
        }

        public static Action<object> BuildSingleObjectArgAction(MethodInfo target, Type argType) {
            if (target == null || argType == null) return null;
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentAct1_" + target.Name,
                    typeof(void),
                    new Type[] { typeof(object) },
                    typeof(RegentCommon).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, argType);
                il.Emit(target.IsVirtual && !target.IsStatic ? OpCodes.Callvirt : OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Action<object>)dm.CreateDelegate(typeof(Action<object>));
            } catch {
                return null;
            }
        }

        public static void EmitInfo(string msg) {
            if (SuppressGodotLogForTests) return;
            try { GD.Print(msg); } catch {}
        }

        public static void EmitWarn(string msg) {
            if (SuppressGodotLogForTests) return;
            try { GD.PushWarning(msg); } catch {}
        }

        /// <summary>
        /// Checks whether a non-null node/resource reference is alive.
        /// Returns false for null or disposed Godot objects.
        /// </summary>
        public static bool IsValidObject(object obj) {
            if (obj == null) return false;
            Func<object, bool> testFn = TestValidityOverride;
            if (testFn != null) {
                return testFn(obj);
            }
            GodotObject g = obj as GodotObject;
            if (g != null) {
                return GodotObject.IsInstanceValid(g);
            }
            return true;
        }

        /// <summary>
        /// Explicit-null-preserving validity rule shared across PortraitPatch, CustomFrameRuntime,
        /// and FramePatch.MaskStates: null stays assignable; non-null disposed objects fail.
        /// </summary>
        public static bool IsNullOrValidObject(object obj) {
            if (obj == null) return true;
            return IsValidObject(obj);
        }

        /// <summary>
        /// Guards TextureCache.TryGetValue sites: preserves explicit null entries, evicts disposed
        /// non-null entries in O(1) without scanning the cache, and forces the caller to reload/fallback.
        /// </summary>
        public static bool SafeDictTryGetValid<T>(Dictionary<string, T> cache, string key, out T value) where T : class {
            value = null;
            if (cache == null || key == null) return false;
            if (!cache.TryGetValue(key, out value)) {
                return false;
            }
            if (value == null) {
                // Preserve explicit null cache entries without eviction.
                return true;
            }
            if (!IsValidObject(value)) {
                cache.Remove(key);
                value = null;
                RecordCacheEviction();
                return false;
            }
            return true;
        }

        public static int CountAndRewriteDictTryGet(
            List<CodeInstruction> srcIl,
            Type keyType,
            Type valueType,
            FieldInfo expectedCacheField,
            List<CodeInstruction> dstIl,
            out string reason
        ) {
            reason = null;
            if (srcIl == null || keyType == null || valueType == null) {
                reason = "NullIlOrTypes";
                return -1;
            }

            Type dictType = typeof(Dictionary<,>).MakeGenericType(new Type[] { keyType, valueType });
            MethodInfo dictTryGet = dictType.GetMethod("TryGetValue", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { keyType, valueType.MakeByRefType() }, null);
            MethodInfo safeOpen = typeof(RegentCommon).GetMethod("SafeDictTryGetValid", BindingFlags.Public | BindingFlags.Static);
            if (dictTryGet == null || safeOpen == null) {
                reason = "TryGetOrSafeMethodMissing";
                return -1;
            }
            MethodInfo safeClosed = safeOpen.MakeGenericMethod(new Type[] { valueType });

            bool sawExpectedField = expectedCacheField == null;
            int matches = 0;

            for (int i = 0; i < srcIl.Count; i++) {
                CodeInstruction ci = srcIl[i];
                if (expectedCacheField != null && ci.opcode == OpCodes.Ldsfld) {
                    FieldInfo f = ci.operand as FieldInfo;
                    if (f != null && f == expectedCacheField) {
                        sawExpectedField = true;
                    }
                }

                MethodInfo callee = (ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) ? (ci.operand as MethodInfo) : null;
                if (callee != null &&
                    callee.DeclaringType == dictType &&
                    string.Equals(callee.Name, "TryGetValue", StringComparison.Ordinal) &&
                    callee.GetParameters().Length == 2) {
                    matches++;
                    if (dstIl != null) {
                        CodeInstruction repl = new CodeInstruction(ci);
                        repl.opcode = OpCodes.Call;
                        repl.operand = safeClosed;
                        dstIl.Add(repl);
                    }
                } else if (dstIl != null) {
                    dstIl.Add(new CodeInstruction(ci));
                }
            }

            if (!sawExpectedField) {
                reason = "ExpectedCacheFieldNotLoaded";
                return -1;
            }
            if (matches != 1) {
                reason = "Expected1TryGetSiteButFound:" + matches;
                return -1;
            }
            return matches;
        }

        public static MethodInfo ResolveStaticMethod(Type decl, string name, Type returnType, Type[] paramTypes) {
            if (decl == null || string.IsNullOrEmpty(name)) return null;
            string dummyErr;
            return MethodLookup.ResolveNonGenericMethodExact(
                decl,
                name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                returnType,
                paramTypes,
                out dummyErr
            );
        }

        public static MethodInfo ResolveInstanceMethod(Type decl, string name, Type[] paramTypes) {
            if (decl == null || string.IsNullOrEmpty(name)) return null;
            string dummyErr;
            return MethodLookup.ResolveNonGenericMethodExact(
                decl,
                name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false,
                null,
                paramTypes,
                out dummyErr
            );
        }

        public static bool IsMethodRegisteredAsPostfix(MethodBase target, MethodInfo expectedPatch) {
            if (target == null || expectedPatch == null) return false;
            Patches info = Harmony.GetPatchInfo(target);
            if (info == null || info.Postfixes == null) return false;
            for (int i = 0; i < info.Postfixes.Count; i++) {
                Patch p = info.Postfixes[i];
                if (p != null && IlGuardHelper.MethodEquals(p.PatchMethod, expectedPatch)) {
                    return true;
                }
            }
            return false;
        }

        public static bool IsMethodRegisteredAsPrefix(MethodBase target, MethodInfo expectedPatch) {
            if (target == null || expectedPatch == null) return false;
            Patches info = Harmony.GetPatchInfo(target);
            if (info == null || info.Prefixes == null) return false;
            for (int i = 0; i < info.Prefixes.Count; i++) {
                Patch p = info.Prefixes[i];
                if (p != null && IlGuardHelper.MethodEquals(p.PatchMethod, expectedPatch)) {
                    return true;
                }
            }
            return false;
        }

        public static bool HasAnyHarmonyPatchOnMethod(MethodBase method) {
            if (method == null) return false;
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return false;
            return (info.Prefixes != null && info.Prefixes.Count > 0) ||
                   (info.Postfixes != null && info.Postfixes.Count > 0) ||
                   (info.Transpilers != null && info.Transpilers.Count > 0) ||
                   (info.Finalizers != null && info.Finalizers.Count > 0);
        }

        public static bool VerifySingleArgForwardingIl(
            MethodBase wrapper,
            MethodInfo expectedTarget,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (wrapper == null || expectedTarget == null) {
                reason = "WrapperOrTargetNull";
                return false;
            }
            List<CodeInstruction> il;
            try {
                il = instructionReader != null ? instructionReader(wrapper) : PatchProcessor.GetOriginalInstructions(wrapper);
            } catch (Exception ex) {
                reason = "IlReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (il == null || il.Count < 3 || il.Count > 8) {
                reason = "ForwardingIlCountUnexpected(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            bool sawArg0 = false;
            bool sawCall = false;
            bool sawRet = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.blocks != null && ci.blocks.Count > 0)) {
                    reason = "UnexpectedBlockInForwarder";
                    return false;
                }
                if (ci.opcode == OpCodes.Nop) continue;
                if (!sawArg0 && ci.opcode == OpCodes.Ldarg_0) {
                    sawArg0 = true;
                    continue;
                }
                if (sawArg0 && !sawCall && ci.opcode == OpCodes.Call && IlGuardHelper.MethodEquals(ci.operand as MethodInfo, expectedTarget)) {
                    sawCall = true;
                    continue;
                }
                if (sawArg0 && sawCall && !sawRet && ci.opcode == OpCodes.Ret) {
                    sawRet = true;
                    continue;
                }
                reason = "UnexpectedInstructionInForwarder:" + ci.opcode.Name;
                return false;
            }

            if (!sawArg0 || !sawCall || !sawRet) {
                reason = "IncompleteForwarderPattern";
                return false;
            }
            return true;
        }

        private static bool IsLdarg0(CodeInstruction ci) {
            if (ci == null) return false;
            if (ci.opcode == OpCodes.Ldarg_0) return true;
            if (ci.opcode == OpCodes.Ldarg_S || ci.opcode == OpCodes.Ldarg) {
                if (ci.operand is byte) return (byte)ci.operand == 0;
                if (ci.operand is short) return (short)ci.operand == 0;
                if (ci.operand is int) return (int)ci.operand == 0;
                ParameterInfo p = ci.operand as ParameterInfo;
                if (p != null) return p.Position == 0;
            }
            return false;
        }

        private static bool IsLdarg1(CodeInstruction ci) {
            if (ci == null) return false;
            if (ci.opcode == OpCodes.Ldarg_1) return true;
            if (ci.opcode == OpCodes.Ldarg_S || ci.opcode == OpCodes.Ldarg) {
                if (ci.operand is byte) return (byte)ci.operand == 1;
                if (ci.operand is short) return (short)ci.operand == 1;
                if (ci.operand is int) return (int)ci.operand == 1;
                ParameterInfo p = ci.operand as ParameterInfo;
                if (p != null) return p.Position == 1;
            }
            return false;
        }

        private static bool IsLdcI4Value(CodeInstruction ci, int expected) {
            if (ci == null) return false;
            if (expected == 0 && ci.opcode == OpCodes.Ldc_I4_0) return true;
            if (expected == 1 && ci.opcode == OpCodes.Ldc_I4_1) return true;
            if (ci.opcode == OpCodes.Ldc_I4_S) {
                if (ci.operand is sbyte) return (sbyte)ci.operand == expected;
                if (ci.operand is byte) return (byte)ci.operand == expected;
            }
            if (ci.opcode == OpCodes.Ldc_I4 && ci.operand is int) {
                return (int)ci.operand == expected;
            }
            return false;
        }

        public static bool VerifyBoolArgForwardingIl(
            MethodBase wrapper,
            MethodInfo expectedTarget,
            bool expectedBoolArg,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (wrapper == null || expectedTarget == null) {
                reason = "WrapperOrTargetNull";
                return false;
            }
            List<CodeInstruction> il;
            try {
                il = instructionReader != null ? instructionReader(wrapper) : PatchProcessor.GetOriginalInstructions(wrapper);
            } catch (Exception ex) {
                reason = "IlReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (il == null || il.Count < 4 || il.Count > 10) {
                reason = "BoolForwardingIlCountUnexpected(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            int expectedInt = expectedBoolArg ? 1 : 0;
            bool sawArg0 = false;
            bool sawBool = false;
            bool sawCall = false;
            bool sawRet = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.blocks != null && ci.blocks.Count > 0)) {
                    reason = "UnexpectedBlockInBoolForwarder";
                    return false;
                }
                if (ci.opcode == OpCodes.Nop) continue;
                if (!sawArg0 && IsLdarg0(ci)) {
                    sawArg0 = true;
                    continue;
                }
                if (sawArg0 && !sawBool && IsLdcI4Value(ci, expectedInt)) {
                    sawBool = true;
                    continue;
                }
                if (sawArg0 && sawBool && !sawCall &&
                    (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) &&
                    IlGuardHelper.MethodEquals(ci.operand as MethodInfo, expectedTarget)) {
                    sawCall = true;
                    continue;
                }
                if (sawArg0 && sawBool && sawCall && !sawRet && ci.opcode == OpCodes.Ret) {
                    sawRet = true;
                    continue;
                }
                reason = "UnexpectedInstructionInBoolForwarder:" + ci.opcode.Name;
                return false;
            }

            if (!sawArg0 || !sawBool || !sawCall || !sawRet) {
                reason = "IncompleteBoolForwarderPattern";
                return false;
            }
            return true;
        }

        private enum GuardSymValue {
            Arg0 = 1,
            Arg1 = 2
        }

        public static bool VerifyGuardPortraitUpdateIl(
            MethodBase guardMethod,
            MethodInfo expectedTryReplace,
            MethodInfo expectedTryOverride,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (guardMethod == null || expectedTryReplace == null || expectedTryOverride == null) {
                reason = "GuardOrTargetsNull";
                return false;
            }
            if (IlGuardHelper.MethodEquals(expectedTryReplace, expectedTryOverride)) {
                reason = "GuardTargetsIdentical";
                return false;
            }
            List<CodeInstruction> il;
            try {
                il = instructionReader != null ? instructionReader(guardMethod) : PatchProcessor.GetOriginalInstructions(guardMethod);
            } catch (Exception ex) {
                reason = "IlReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (il == null || il.Count == 0 || il.Count > 120) {
                reason = "GuardIlCountUnexpected(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            // Pass 1: Build exact exception-handler map, label target map, and whole-method call audit.
            bool[] inHandler = new bool[il.Count];
            List<bool> blockStack = new List<bool>(4);
            Dictionary<System.Reflection.Emit.Label, int> labelToIndex = new Dictionary<System.Reflection.Emit.Label, int>();
            int replaceCount = 0;
            int overrideCount = 0;

            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null) {
                    reason = "NullInstructionInGuard";
                    return false;
                }

                int endCount = 0;
                if (ci.blocks != null) {
                    for (int b = 0; b < ci.blocks.Count; b++) {
                        ExceptionBlock blk = ci.blocks[b];
                        if (blk == null) continue;
                        ExceptionBlockType bt = blk.blockType;
                        if (bt == ExceptionBlockType.BeginFinallyBlock ||
                            bt == ExceptionBlockType.BeginFaultBlock ||
                            bt == ExceptionBlockType.BeginExceptFilterBlock) {
                            reason = "GuardDisallowedExceptionBlock:" + bt;
                            return false;
                        }
                        if (bt == ExceptionBlockType.BeginExceptionBlock) {
                            blockStack.Add(false);
                        } else if (bt == ExceptionBlockType.BeginCatchBlock) {
                            if (blockStack.Count == 0) {
                                reason = "MalformedExceptionBlocksInGuard";
                                return false;
                            }
                            blockStack[blockStack.Count - 1] = true;
                        } else if (bt == ExceptionBlockType.EndExceptionBlock) {
                            endCount++;
                        }
                    }
                }

                bool curInHandler = false;
                for (int s = 0; s < blockStack.Count; s++) {
                    if (blockStack[s]) {
                        curInHandler = true;
                        break;
                    }
                }
                inHandler[i] = curInHandler;

                if (endCount > 0) {
                    if (endCount > blockStack.Count) {
                        reason = "MalformedExceptionBlocksInGuard";
                        return false;
                    }
                    blockStack.RemoveRange(blockStack.Count - endCount, endCount);
                }

                if (ci.labels != null) {
                    for (int l = 0; l < ci.labels.Count; l++) {
                        System.Reflection.Emit.Label lbl = ci.labels[l];
                        if (labelToIndex.ContainsKey(lbl)) {
                            reason = "DuplicateLabelInGuard";
                            return false;
                        }
                        labelToIndex[lbl] = i;
                    }
                }

                if (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) {
                    MethodInfo callee = ci.operand as MethodInfo;
                    if (callee == null) {
                        if (!curInHandler) {
                            reason = "UnexpectedNullCalleeInGuard";
                            return false;
                        }
                    } else if (IlGuardHelper.MethodEquals(callee, expectedTryReplace)) {
                        if (curInHandler) {
                            reason = "GuardTargetInsideHandler:" + callee.Name;
                            return false;
                        }
                        replaceCount++;
                    } else if (IlGuardHelper.MethodEquals(callee, expectedTryOverride)) {
                        if (curInHandler) {
                            reason = "GuardTargetInsideHandler:" + callee.Name;
                            return false;
                        }
                        overrideCount++;
                    } else if (callee.DeclaringType == guardMethod.DeclaringType) {
                        reason = "UnexpectedSameTypeCallInGuard:" + callee.Name;
                        return false;
                    } else if (!curInHandler) {
                        reason = "UnexpectedCallOutsideCatchInGuard:" + (callee.DeclaringType != null ? callee.DeclaringType.Name + "." : "") + callee.Name;
                        return false;
                    }
                } else if ((ci.opcode == OpCodes.Newobj || ci.opcode == OpCodes.Calli || ci.opcode == OpCodes.Jmp) && !curInHandler) {
                    reason = "UnexpectedOpOutsideCatchInGuard:" + ci.opcode.Name;
                    return false;
                }
            }

            if (blockStack.Count != 0) {
                reason = "UnclosedExceptionBlockInGuard";
                return false;
            }
            if (replaceCount != 1 || overrideCount != 1) {
                reason = string.Format("UnexpectedGuardPattern(rep={0},ovr={1})", replaceCount, overrideCount);
                return false;
            }

            // Pass 2: Trace exact control-flow & symbolic stack along both normal execution paths (inspectOverride = true/false).
            return TraceGuardNormalPath(il, labelToIndex, inHandler, expectedTryReplace, expectedTryOverride, true, out reason) &&
                   TraceGuardNormalPath(il, labelToIndex, inHandler, expectedTryReplace, expectedTryOverride, false, out reason);
        }

        private static bool TraceGuardNormalPath(
            List<CodeInstruction> il,
            Dictionary<System.Reflection.Emit.Label, int> labelToIndex,
            bool[] inHandler,
            MethodInfo expectedTryReplace,
            MethodInfo expectedTryOverride,
            bool arg1Value,
            out string reason
        ) {
            reason = null;
            bool[] visited = new bool[il.Count];
            List<GuardSymValue> stack = new List<GuardSymValue>(4);
            Dictionary<int, GuardSymValue> locals = new Dictionary<int, GuardSymValue>();
            MethodInfo calledTarget = null;
            int pc = 0;

            while (true) {
                if (pc < 0 || pc >= il.Count) {
                    reason = "GuardControlFlowOutOfRange";
                    return false;
                }
                if (inHandler[pc]) {
                    reason = "GuardNormalFlowEnteredHandler";
                    return false;
                }
                if (visited[pc]) {
                    reason = "GuardControlFlowCycle";
                    return false;
                }
                visited[pc] = true;

                CodeInstruction ci = il[pc];
                OpCode op = ci.opcode;
                if (op == OpCodes.Nop) {
                    pc++;
                    continue;
                }
                if (IsLdarg0(ci)) {
                    if (stack.Count >= 4) {
                        reason = "GuardStackOverflow";
                        return false;
                    }
                    stack.Add(GuardSymValue.Arg0);
                    pc++;
                    continue;
                }
                if (IsLdarg1(ci)) {
                    if (stack.Count >= 4) {
                        reason = "GuardStackOverflow";
                        return false;
                    }
                    stack.Add(GuardSymValue.Arg1);
                    pc++;
                    continue;
                }

                int stlocIdx = IlGuardHelper.GetStlocIndex(ci);
                if (stlocIdx >= 0) {
                    if (stack.Count < 1) {
                        reason = "GuardStackUnderflowOnStloc";
                        return false;
                    }
                    locals[stlocIdx] = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);
                    pc++;
                    continue;
                }

                int ldlocIdx = IlGuardHelper.GetLdlocIndex(ci);
                if (ldlocIdx >= 0) {
                    GuardSymValue localVal;
                    if (!locals.TryGetValue(ldlocIdx, out localVal)) {
                        reason = "GuardReadUninitializedLocal";
                        return false;
                    }
                    if (stack.Count >= 4) {
                        reason = "GuardStackOverflow";
                        return false;
                    }
                    stack.Add(localVal);
                    pc++;
                    continue;
                }

                if (op == OpCodes.Brfalse_S || op == OpCodes.Brfalse ||
                    op == OpCodes.Brtrue_S || op == OpCodes.Brtrue) {
                    if (stack.Count != 1 || stack[0] != GuardSymValue.Arg1) {
                        reason = "GuardUnexpectedBranchCondition";
                        return false;
                    }
                    stack.Clear();
                    if (!(ci.operand is System.Reflection.Emit.Label)) {
                        reason = "InvalidBranchTargetInGuard";
                        return false;
                    }
                    int targetPc;
                    if (!labelToIndex.TryGetValue((System.Reflection.Emit.Label)ci.operand, out targetPc)) {
                        reason = "UnresolvedBranchTargetInGuard";
                        return false;
                    }
                    bool branchOnTrue = (op == OpCodes.Brtrue_S || op == OpCodes.Brtrue);
                    bool takeBranch = branchOnTrue ? arg1Value : !arg1Value;
                    pc = takeBranch ? targetPc : (pc + 1);
                    continue;
                }

                if (op == OpCodes.Br_S || op == OpCodes.Br ||
                    op == OpCodes.Leave_S || op == OpCodes.Leave) {
                    if (stack.Count != 0) {
                        reason = "GuardNonEmptyStackOnUnconditionalJump";
                        return false;
                    }
                    if (!(ci.operand is System.Reflection.Emit.Label)) {
                        reason = "InvalidBranchTargetInGuard";
                        return false;
                    }
                    int jumpPc;
                    if (!labelToIndex.TryGetValue((System.Reflection.Emit.Label)ci.operand, out jumpPc)) {
                        reason = "UnresolvedBranchTargetInGuard";
                        return false;
                    }
                    pc = jumpPc;
                    continue;
                }

                if (op == OpCodes.Call || op == OpCodes.Callvirt) {
                    MethodInfo callee = ci.operand as MethodInfo;
                    bool isReplace = callee != null && IlGuardHelper.MethodEquals(callee, expectedTryReplace);
                    bool isOverride = callee != null && IlGuardHelper.MethodEquals(callee, expectedTryOverride);
                    if (!isReplace && !isOverride) {
                        reason = "GuardPathUnexpectedCall:" + (callee != null ? callee.Name : "null");
                        return false;
                    }
                    if (stack.Count != 1 || stack[0] != GuardSymValue.Arg0) {
                        reason = "GuardTargetMissingArg0:" + callee.Name;
                        return false;
                    }
                    stack.Clear();
                    if (calledTarget != null) {
                        reason = "GuardPathInvokedMultipleCalls";
                        return false;
                    }
                    calledTarget = callee;
                    pc++;
                    continue;
                }

                if (op == OpCodes.Ret) {
                    if (stack.Count != 0) {
                        reason = "GuardNonEmptyStackOnRet";
                        return false;
                    }
                    if (calledTarget == null) {
                        reason = "GuardPathMissingTargetCall";
                        return false;
                    }
                    MethodInfo expectedTarget = arg1Value ? expectedTryOverride : expectedTryReplace;
                    if (!IlGuardHelper.MethodEquals(calledTarget, expectedTarget)) {
                        reason = "GuardBranchSemanticsMismatch";
                        return false;
                    }
                    return true;
                }

                reason = "UnexpectedInstructionOnGuardPath:" + op.Name;
                return false;
            }
        }
    }
}
