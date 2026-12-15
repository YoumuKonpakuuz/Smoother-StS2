using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace Sts2PerfCompatFix {
    internal struct CombatHookCapacityStats {
        public bool Installed;
        public string StatusTag;
        public string StateMachineTypeName;
        public long TranspilerApplyCount;
        public string FailureReason;
    }

    internal static class CombatStateHookCapacityBridge {
        /// <summary>
        /// Computes CombatState.Players.Count without allocating intermediate lists or LINQ enumerators.
        /// Mirrors vanilla semantics verbatim: scans public Allies and Enemies on both sides and counts
        /// every non-null creature with IsPlayer == true (preserving duplicates and without filtering
        /// by Player.IsActiveForHooks).
        /// </summary>
        public static int CountPlayersZeroAlloc(CombatState state) {
            if (state == null) return 0;

            int count = 0;
            IReadOnlyList<Creature> allies = state.Allies;
            if (allies != null) {
                int allyCount = allies.Count;
                for (int i = 0; i < allyCount; i++) {
                    Creature c = allies[i];
                    if (c != null && c.IsPlayer) {
                        count++;
                    }
                }
            }

            IReadOnlyList<Creature> enemies = state.Enemies;
            if (enemies != null) {
                int enemyCount = enemies.Count;
                for (int i = 0; i < enemyCount; i++) {
                    Creature c = enemies[i];
                    if (c != null && c.IsPlayer) {
                        count++;
                    }
                }
            }

            return count;
        }
    }

    /// <summary>
    /// Narrow G3 capacity-expression optimization for CombatState.IterateHookListeners().
    /// Resolves the compiler-generated iterator state machine dynamically via
    /// IteratorStateMachineAttribute and replaces only the initial List&lt;AbstractModel&gt;
    /// capacity expression (Players.Count * 50) inside MoveNext with a zero-allocation
    /// count over public Allies/Enemies, preserving all vanilla ordering, side rules,
    /// and external IterateHookListeners patches.
    /// </summary>
    internal static class CombatStateHookCapacityAdapter {
        private static readonly object LifecycleSync = new object();

        private static bool _installAttempted;
        private static bool _installed;
        private static bool _inInitialInstall;
        private static string _statusTag = "NotInstalled";
        private static string _stateMachineTypeName = "none";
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
            TryInstall(registry, null, GodotInfoLog, GodotWarnLog);
        }

        internal static void TryInstall(
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableCombatHookCapacity || registry == null) return;

            string adapterKey = "CombatHookCapacity:" + PatchRegistry.BuildModuleKey("sts2", typeof(CombatState).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            // Conservative pre-check: if any existing mod has patched the omitted getters
            // (Players / PlayerCreatures / Creatures), decline installation rather than
            // assuming those getters have zero side effects.
            Func<MethodBase, bool> checker = externalPatchChecker != null ? externalPatchChecker : HasAnyHarmonyPatch;
            string sideEffectReason;
            if (DetectSideEffectPatches(checker, out sideEffectReason)) {
                _statusTag = "Skipped(" + sideEffectReason + ")";
                _failureReason = sideEffectReason;
                registry.Record(adapterKey, "CombatState.IterateHookListeners.MoveNext", HookInstallStatus.Unsupported, sideEffectReason);
                EmitWarn("[Sts2PerfCompatFix] Combat hook capacity optimization skipped (" + sideEffectReason + "); vanilla Players.Count preserved.");
                return;
            }

            MethodInfo moveNextTarget;
            string smTypeName;
            string smError;
            if (!TryResolveIterateHookListenersMoveNext(out moveNextTarget, out smTypeName, out smError)) {
                _statusTag = "Unsupported(" + smError + ")";
                _failureReason = smError;
                registry.Record(adapterKey, "CombatState.IterateHookListeners.MoveNext", HookInstallStatus.Unsupported, smError);
                EmitWarn("[Sts2PerfCompatFix] Combat hook capacity optimization skipped (" + smError + "); vanilla Players.Count preserved.");
                return;
            }

            _stateMachineTypeName = smTypeName;
            MethodInfo transpiler = typeof(CombatStateHookCapacityAdapter).GetMethod(
                "IterateHookListenersMoveNextTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "CombatState.IterateHookListeners.MoveNext", HookInstallStatus.Failed, _failureReason);
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "CombatState.IterateHookListeners.MoveNext", moveNextTarget, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "PatchFailed";
                        }
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "TranspilerDidNotApplyCleanly(count=" + _initialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "CombatState.IterateHookListeners.MoveNext", HookInstallStatus.Unsupported, _failureReason);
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

            if (!ok) {
                _installed = false;
                _statusTag = "Skipped(" + (_failureReason ?? "Rollback") + ")";
                EmitWarn("[Sts2PerfCompatFix] Combat hook capacity optimization skipped (" + (_failureReason ?? "rollback") + "); vanilla Players.Count preserved.");
                return;
            }

            EmitInfo(
                "[Sts2PerfCompatFix] Combat hook capacity optimization installed (stateMachine=" +
                _stateMachineTypeName + ", transpiles=" + Interlocked.Read(ref _transpilerApplyCount) + ")."
            );
        }

        internal static bool TryResolveIterateHookListenersMoveNext(
            out MethodInfo moveNextMethod,
            out string stateMachineTypeName,
            out string failureReason
        ) {
            moveNextMethod = null;
            stateMachineTypeName = "none";
            failureReason = null;

            string lookupFailure;
            MethodInfo iterMethod = MethodLookup.ResolveNonGenericMethodExact(
                typeof(CombatState),
                "IterateHookListeners",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                false,
                typeof(IEnumerable<AbstractModel>),
                Type.EmptyTypes,
                out lookupFailure
            );
            if (iterMethod == null) {
                failureReason = lookupFailure ?? "IterateHookListenersNotFound";
                return false;
            }

            IteratorStateMachineAttribute attr = Attribute.GetCustomAttribute(
                iterMethod,
                typeof(IteratorStateMachineAttribute),
                false
            ) as IteratorStateMachineAttribute;
            if (attr == null || attr.StateMachineType == null) {
                failureReason = "IteratorStateMachineAttributeMissing";
                return false;
            }

            Type smType = attr.StateMachineType;
            stateMachineTypeName = smType.Name;
            MethodInfo moveNext = smType.GetMethod(
                "MoveNext",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                null,
                Type.EmptyTypes,
                null
            );
            if (moveNext == null || moveNext.ReturnType != typeof(bool)) {
                failureReason = "StateMachineMoveNextMissing";
                return false;
            }

            moveNextMethod = moveNext;
            return true;
        }

        internal static bool DetectSideEffectPatches(Func<MethodBase, bool> hasPatch, out string reason) {
            reason = null;
            if (hasPatch == null) return false;

            if (CheckGetterPatched(typeof(CombatState), "Players", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(CombatState), "PlayerCreatures", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(CombatState), "Creatures", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(CombatState), "Allies", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(CombatState), "Enemies", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(ICombatState), "Players", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(ICombatState), "Allies", hasPatch, out reason)) return true;
            if (CheckGetterPatched(typeof(ICombatState), "Enemies", hasPatch, out reason)) return true;
            return false;
        }

        private static bool CheckGetterPatched(
            Type type,
            string propName,
            Func<MethodBase, bool> hasPatch,
            out string reason
        ) {
            reason = null;
            PropertyInfo prop = type.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (prop == null) return false;
            MethodInfo getter = prop.GetGetMethod(true);
            if (getter == null) return false;
            if (hasPatch(getter)) {
                reason = "ExternalPatchOn:" + type.Name + "." + propName;
                return true;
            }
            return false;
        }

        internal static bool HasAnyPatchInInfo(Patches info) {
            if (info == null) return false;
            if (info.Prefixes != null && info.Prefixes.Count > 0) return true;
            if (info.Postfixes != null && info.Postfixes.Count > 0) return true;
            if (info.Transpilers != null && info.Transpilers.Count > 0) return true;
            if (info.Finalizers != null && info.Finalizers.Count > 0) return true;
            if (info.InnerPrefixes != null && info.InnerPrefixes.Count > 0) return true;
            if (info.InnerPostfixes != null && info.InnerPostfixes.Count > 0) return true;
            if (info.Owners != null && info.Owners.Count > 0) return true;
            return false;
        }

        internal static bool HasAnyHarmonyPatch(MethodBase method) {
            if (method == null) return false;
            try {
                return HasAnyPatchInInfo(Harmony.GetPatchInfo(method));
            } catch {
                // If patch inspection itself throws, fail closed conservatively.
                return true;
            }
        }

        [HarmonyPriority(Priority.Last)]
        private static IEnumerable<CodeInstruction> IterateHookListenersMoveNextTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod) {
            ListenerSnapshotPool.Enabled = false;
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);

            MethodInfo countPlayersMethod = typeof(CombatStateHookCapacityBridge).GetMethod(
                "CountPlayersZeroAlloc",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(CombatState) },
                null
            );

            PropertyInfo csPlayersProp = typeof(CombatState).GetProperty("Players", BindingFlags.Instance | BindingFlags.Public);
            PropertyInfo icsPlayersProp = typeof(ICombatState).GetProperty("Players", BindingFlags.Instance | BindingFlags.Public);
            MethodInfo csPlayersGetter = csPlayersProp != null ? csPlayersProp.GetGetMethod(true) : null;
            MethodInfo icsPlayersGetter = icsPlayersProp != null ? icsPlayersProp.GetGetMethod(true) : null;
            ConstructorInfo listCtor = typeof(List<AbstractModel>).GetConstructor(new Type[] { typeof(int) });

            List<CodeInstruction> rewritten;
            string failReason;
            if (!TryRewriteCapacityExpression(
                original,
                csPlayersGetter,
                icsPlayersGetter,
                listCtor,
                countPlayersMethod,
                out rewritten,
                out failReason
            )) {
                if (_inInitialInstall) {
                    _failureReason = failReason;
                } else {
                    _installed = false;
                    _failureReason = failReason;
                    _statusTag = "Deactivated(" + failReason + ")";
                    EmitWarn("[Sts2PerfCompatFix] Combat hook capacity optimization deactivated on subsequent re-transpile: " + failReason);
                    Diagnostics.EnqueueNote("COMBAT_HOOK_CAPACITY_DEACTIVATED reason=" + failReason);
                }
                return original;
            }

            ListenerSnapshotPool.Enabled = ListenerSnapshotPool.TryApply(original, __originalMethod, rewritten);
            if (_inInitialInstall) {
                _initialApplyCount++;
            } else if (_installAttempted && !_installed) {
                // Another mod can remove an incompatible patch later in the same session.
                _installed = true;
                _failureReason = null;
                _statusTag = "Active(Patched)";
            }
            Interlocked.Increment(ref _transpilerApplyCount);
            return rewritten;
        }

        internal static bool TryRewriteCapacityExpression(
            IList<CodeInstruction> original,
            MethodInfo csPlayersGetter,
            MethodInfo icsPlayersGetter,
            ConstructorInfo listCapacityCtor,
            MethodInfo countPlayersZeroAlloc,
            out List<CodeInstruction> rewritten,
            out string failureReason
        ) {
            rewritten = null;
            failureReason = null;

            if (original == null || original.Count < 8) {
                failureReason = "InstructionCountTooSmall";
                return false;
            }
            if (csPlayersGetter == null || listCapacityCtor == null || countPlayersZeroAlloc == null) {
                failureReason = "MissingReflectionTargets";
                return false;
            }
            if (countPlayersZeroAlloc.ReturnType != typeof(int)) {
                failureReason = "BadHelperReturnType";
                return false;
            }
            ParameterInfo[] helperParams = countPlayersZeroAlloc.GetParameters();
            if (!countPlayersZeroAlloc.IsStatic || helperParams.Length != 1 || helperParams[0].ParameterType != typeof(CombatState)) {
                failureReason = "BadHelperSignature";
                return false;
            }

            int matchIdx = -1;
            int matchCount = 0;

            for (int i = 1; i <= original.Count - 5; i++) {
                CodeInstruction ciCallPlayers = original[i];
                if (!IsCallOpcode(ciCallPlayers.opcode)) continue;
                MethodInfo mPlayers = ciCallPlayers.operand as MethodInfo;
                if (!IsPlayersGetterMethod(mPlayers, csPlayersGetter, icsPlayersGetter)) continue;

                CodeInstruction ciCallCount = original[i + 1];
                if (!IsCallOpcode(ciCallCount.opcode)) continue;
                MethodInfo mCount = ciCallCount.operand as MethodInfo;
                if (!IsPlayerCountGetterMethod(mCount)) continue;

                int factor;
                if (!TryGetLdcI4Value(original[i + 2], out factor) || factor <= 0) continue;
                if (original[i + 3].opcode != OpCodes.Mul) continue;
                if (HasControlFlowAnnotations(original[i + 2]) || HasControlFlowAnnotations(original[i + 3])) continue;
                if (!ConsumesCapacity(original, i + 4, listCapacityCtor)) continue;

                matchIdx = i;
                matchCount++;
            }

            if (matchCount == 0) {
                failureReason = "CapacityPatternNotFound";
                return false;
            }
            if (matchCount != 1) {
                failureReason = "MultipleCapacityPatternMatches(" + matchCount + ")";
                return false;
            }

            if (HasControlFlowAnnotations(original[matchIdx]) || HasControlFlowAnnotations(original[matchIdx + 1])) {
                failureReason = "TargetInstructionsHaveLabelsOrBlocks";
                return false;
            }

            List<CodeInstruction> outList = new List<CodeInstruction>(original.Count - 1);
            for (int i = 0; i < matchIdx; i++) {
                outList.Add(CloneInstruction(original[i]));
            }
            outList.Add(new CodeInstruction(OpCodes.Call, countPlayersZeroAlloc));
            for (int i = matchIdx + 2; i < original.Count; i++) {
                outList.Add(CloneInstruction(original[i]));
            }

            rewritten = outList;
            return true;
        }

        private static bool HasControlFlowAnnotations(CodeInstruction ci) {
            if (ci == null) return false;
            if (ci.labels != null && ci.labels.Count > 0) return true;
            if (ci.blocks != null && ci.blocks.Count > 0) return true;
            return false;
        }

        // Some frameworks replace the constructor with a pool rent. Optimize only
        // the count that feeds it, leaving its call, iterator and lifetime untouched.
        private static bool ConsumesCapacity(IList<CodeInstruction> il, int at, ConstructorInfo ctor) {
            CodeInstruction next = il[at];
            if (next == null || HasControlFlowAnnotations(next)) return false;
            if (next.opcode == OpCodes.Newobj) return object.Equals(next.operand, ctor);
            bool iterator = next.opcode == OpCodes.Ldarg_0;
            if (iterator) {
                if (++at >= il.Count) return false;
                next = il[at];
            }
            if (next == null || next.opcode != OpCodes.Call || HasControlFlowAnnotations(next)) return false;
            MethodInfo factory = next.operand as MethodInfo;
            if (factory == null || !factory.IsStatic || factory.ContainsGenericParameters ||
                factory.ReturnType != typeof(List<AbstractModel>) ||
                (factory.CallingConvention & CallingConventions.VarArgs) != 0) return false;
            ParameterInfo[] args = factory.GetParameters();
            return args.Length == (iterator ? 2 : 1) && args[0].ParameterType == typeof(int) &&
                (!iterator || args[1].ParameterType == typeof(object));
        }

        private static bool IsCallOpcode(OpCode op) {
            return op == OpCodes.Call || op == OpCodes.Callvirt;
        }

        private static bool IsPlayersGetterMethod(MethodInfo m, MethodInfo csPlayersGetter, MethodInfo icsPlayersGetter) {
            if (m == null) return false;
            if (object.Equals(m, csPlayersGetter)) return true;
            if (icsPlayersGetter != null && object.Equals(m, icsPlayersGetter)) return true;
            return false;
        }

        private static bool IsPlayerCountGetterMethod(MethodInfo m) {
            if (m == null || !string.Equals(m.Name, "get_Count", StringComparison.Ordinal)) return false;
            if (m.ReturnType != typeof(int) || m.GetParameters().Length != 0) return false;
            Type decl = m.DeclaringType;
            if (decl == null) return false;
            return decl == typeof(IReadOnlyCollection<Player>) ||
                   decl == typeof(ICollection<Player>) ||
                   decl == typeof(IReadOnlyList<Player>) ||
                   decl == typeof(IList<Player>) ||
                   decl == typeof(List<Player>);
        }

        private static bool TryGetLdcI4Value(CodeInstruction ci, out int val) {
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
            if (op == OpCodes.Ldc_I4_M1) { val = -1; return true; }
            if (op == OpCodes.Ldc_I4_S) {
                if (ci.operand is sbyte) { val = (sbyte)ci.operand; return true; }
                if (ci.operand is byte) { val = (sbyte)(byte)ci.operand; return true; }
                if (ci.operand is int) { val = (int)ci.operand; return true; }
                return false;
            }
            if (op == OpCodes.Ldc_I4) {
                if (ci.operand is int) { val = (int)ci.operand; return true; }
                return false;
            }
            return false;
        }

        private static CodeInstruction CloneInstruction(CodeInstruction src) {
            CodeInstruction copy = new CodeInstruction(src.opcode, src.operand);
            if (src.labels != null && src.labels.Count > 0) {
                copy.labels.AddRange(src.labels);
            }
            if (src.blocks != null && src.blocks.Count > 0) {
                copy.blocks.AddRange(src.blocks);
            }
            return copy;
        }

        public static CombatHookCapacityStats GetStatsSnapshot() {
            CombatHookCapacityStats st = new CombatHookCapacityStats();
            st.Installed = _installed;
            if (_installed || _installAttempted) {
                st.StatusTag = _statusTag;
            } else {
                st.StatusTag = CompatConfig.EnableCombatHookCapacity ? _statusTag : CompatConfig.CombatHookCapacityDisabledReason;
            }
            st.StateMachineTypeName = _stateMachineTypeName;
            st.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);
            st.FailureReason = _failureReason;
            return st;
        }

        internal static void ResetForTest() {
            lock (LifecycleSync) {
                _installAttempted = false;
                _installed = false;
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _stateMachineTypeName = "none";
                _failureReason = null;
                _initialApplyCount = 0;
                Interlocked.Exchange(ref _transpilerApplyCount, 0L);
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }
    }
}
