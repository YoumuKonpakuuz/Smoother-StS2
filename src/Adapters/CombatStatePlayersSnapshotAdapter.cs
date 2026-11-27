using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;

namespace Sts2PerfCompatFix {
    internal struct CombatPlayersSnapshotStats {
        public bool Installed;
        public string StatusTag;
        public long TranspilerApplyCount;
        public string FailureReason;
    }

    internal static class CombatStatePlayersSnapshotBridge {
        /// <summary>
        /// Builds a fresh List&lt;Player&gt; snapshot from CombatState.Allies and CombatState.Enemies
        /// while preserving vanilla evaluation stages (creature snapshot -> IsPlayer filtering ->
        /// Player projection), order, duplicates, enemy-side players, inactive players, and
        /// NullReferenceException when any element in Allies or Enemies is null.
        /// </summary>
        public static IReadOnlyList<Player> BuildPlayersSnapshot(CombatState state) {
            IReadOnlyList<Creature> allies = state.Allies;
            IReadOnlyList<Creature> enemies = state.Enemies;
            if (allies == null) throw new ArgumentNullException("first");
            if (enemies == null) throw new ArgumentNullException("second");

            int allyCount = allies.Count;
            int enemyCount = enemies.Count;
            List<Creature> snapshot = new List<Creature>(checked(allyCount + enemyCount));
            for (int i = 0; i < allyCount; i++) {
                snapshot.Add(allies[i]);
            }
            for (int i = 0; i < enemyCount; i++) {
                snapshot.Add(enemies[i]);
            }

            int count = snapshot.Count;
            int kept = 0;
            for (int i = 0; i < count; i++) {
                Creature c = snapshot[i];
                if (c.IsPlayer) {
                    if (kept != i) {
                        snapshot[kept] = c;
                    }
                    kept++;
                }
            }
            if (kept < count) {
                snapshot.RemoveRange(kept, count - kept);
            }

            List<Player> result = new List<Player>(kept);
            for (int i = 0; i < kept; i++) {
                result.Add(snapshot[i].Player);
            }

            return result;
        }
    }

    /// <summary>
    /// Replaces CombatState.Players getter body with a two-stage snapshot builder over
    /// Allies/Enemies after verifying vanilla getter IL morphology and ensuring none of
    /// the bypassed/newly-called getters or compiler-generated lambdas carry external
    /// Harmony patches (while allowing external patches on retained Creature.IsPlayer/Player
    /// getters whose stage ordering and calls are preserved).
    /// </summary>
    internal static class CombatStatePlayersSnapshotAdapter {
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
            if (!CompatConfig.EnableCombatPlayersSnapshot || registry == null) return;

            string adapterKey = "CombatPlayersSnapshot:" + PatchRegistry.BuildModuleKey("sts2", typeof(CombatState).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            string sideEffectReason;
            if (DetectExternalPatchesOnFixedChain(checker, out sideEffectReason)) {
                _statusTag = "Skipped(" + sideEffectReason + ")";
                _failureReason = sideEffectReason;
                registry.Record(adapterKey, "CombatState.get_Players", HookInstallStatus.Unsupported, sideEffectReason);
                EmitWarn("[Sts2PerfCompatFix] Combat Players snapshot optimization skipped (" + sideEffectReason + "); vanilla CombatState.Players preserved.");
                return;
            }

            MethodInfo playersGetter;
            MethodInfo playersLambda;
            MethodInfo playerCreaturesLambda;
            string morphReason;
            if (!VerifyAllVanillaMorphologies(instructionReader, out playersGetter, out playersLambda, out playerCreaturesLambda, out morphReason)) {
                _statusTag = "Unsupported(" + morphReason + ")";
                _failureReason = morphReason;
                registry.Record(adapterKey, "CombatState.get_Players", HookInstallStatus.Unsupported, morphReason);
                EmitWarn("[Sts2PerfCompatFix] Combat Players snapshot optimization skipped (" + morphReason + "); vanilla CombatState.Players preserved.");
                return;
            }

            if (DetectExternalPatchesOnBypassedLambdas(checker, playersLambda, playerCreaturesLambda, out sideEffectReason)) {
                _statusTag = "Skipped(" + sideEffectReason + ")";
                _failureReason = sideEffectReason;
                registry.Record(adapterKey, "CombatState.get_Players", HookInstallStatus.Unsupported, sideEffectReason);
                EmitWarn("[Sts2PerfCompatFix] Combat Players snapshot optimization skipped (" + sideEffectReason + "); vanilla CombatState.Players preserved.");
                return;
            }

            bool hasRetainedCreatureExt = HasRetainedCreatureExternalPatch(checker);

            MethodInfo transpiler = typeof(CombatStatePlayersSnapshotAdapter).GetMethod(
                "CombatStatePlayersTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "CombatState.get_Players", HookInstallStatus.Failed, _failureReason);
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "CombatState.get_Players", playersGetter, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "PatchFailed";
                        }
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "TranspilerDidNotApplyCleanly(count=" + _initialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "CombatState.get_Players", HookInstallStatus.Unsupported, _failureReason);
                        return AdapterInstallResult.Failed;
                    }

                    _installed = true;
                    _statusTag = hasRetainedCreatureExt ? "Active(Patched+ExtCreature)" : "Active(Patched)";
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] Combat Players snapshot optimization installed on CombatState.get_Players.");
            } else {
                if (!_statusTag.StartsWith("Unsupported(") && !_statusTag.StartsWith("Skipped(")) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] Combat Players snapshot optimization failed (" + (_failureReason ?? "InstallFailed") + "); vanilla CombatState.Players preserved.");
            }
        }

        private static MethodInfo ResolveGetter(Type type, string propertyName) {
            if (type == null || string.IsNullOrEmpty(propertyName)) return null;
            PropertyInfo prop = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return prop != null ? prop.GetGetMethod(true) : null;
        }

        internal static bool DetectExternalPatchesOnFixedChain(Func<MethodBase, bool> checker, out string reason) {
            reason = null;
            if (checker == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            MethodBase[] targets = new MethodBase[] {
                ResolveGetter(typeof(CombatState), "Players"),
                ResolveGetter(typeof(CombatState), "PlayerCreatures"),
                ResolveGetter(typeof(CombatState), "Creatures"),
                ResolveGetter(typeof(CombatState), "Allies"),
                ResolveGetter(typeof(CombatState), "Enemies"),
                ResolveGetter(typeof(ICombatState), "Players"),
                ResolveGetter(typeof(ICombatState), "Allies"),
                ResolveGetter(typeof(ICombatState), "Enemies")
            };
            string[] names = new string[] {
                "CombatState.Players",
                "CombatState.PlayerCreatures",
                "CombatState.Creatures",
                "CombatState.Allies",
                "CombatState.Enemies",
                "ICombatState.Players",
                "ICombatState.Allies",
                "ICombatState.Enemies"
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

        internal static bool DetectExternalPatchesOnBypassedLambdas(
            Func<MethodBase, bool> checker,
            MethodInfo playersLambda,
            MethodInfo playerCreaturesLambda,
            out string reason
        ) {
            reason = null;
            if (checker == null) {
                reason = "PatchCheckerMissing";
                return true;
            }
            if (playersLambda == null) {
                reason = "TargetMissing:CombatState.Players.Lambda";
                return true;
            }
            if (checker(playersLambda)) {
                reason = "ExternalPatch:CombatState.Players.Lambda";
                return true;
            }
            if (playerCreaturesLambda == null) {
                reason = "TargetMissing:CombatState.PlayerCreatures.Lambda";
                return true;
            }
            if (checker(playerCreaturesLambda)) {
                reason = "ExternalPatch:CombatState.PlayerCreatures.Lambda";
                return true;
            }
            return false;
        }

        private static bool HasRetainedCreatureExternalPatch(Func<MethodBase, bool> checker) {
            if (checker == null) return false;
            MethodInfo crPlayer = ResolveGetter(typeof(Creature), "Player");
            MethodInfo crIsPlayer = ResolveGetter(typeof(Creature), "IsPlayer");
            return (crPlayer != null && checker(crPlayer)) || (crIsPlayer != null && checker(crIsPlayer));
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        internal static bool VerifyAllVanillaMorphologies(
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out MethodInfo playersGetter,
            out MethodInfo playersLambdaMethod,
            out MethodInfo playerCreaturesLambdaMethod,
            out string reason
        ) {
            playersGetter = null;
            playersLambdaMethod = null;
            playerCreaturesLambdaMethod = null;
            reason = null;

            MethodInfo csPlayers = ResolveGetter(typeof(CombatState), "Players");
            MethodInfo csPlayerCreatures = ResolveGetter(typeof(CombatState), "PlayerCreatures");
            MethodInfo csCreatures = ResolveGetter(typeof(CombatState), "Creatures");
            MethodInfo csAllies = ResolveGetter(typeof(CombatState), "Allies");
            MethodInfo csEnemies = ResolveGetter(typeof(CombatState), "Enemies");
            MethodInfo crPlayer = ResolveGetter(typeof(Creature), "Player");
            MethodInfo crIsPlayer = ResolveGetter(typeof(Creature), "IsPlayer");

            if (csPlayers == null || csPlayerCreatures == null || csCreatures == null
                || csAllies == null || csEnemies == null || crPlayer == null || crIsPlayer == null) {
                reason = "TargetGetterMissing";
                return false;
            }
            if (csPlayers.ReturnType != typeof(IReadOnlyList<Player>) || csPlayers.GetParameters().Length != 0) {
                reason = "PlayersSignatureMismatch";
                return false;
            }

            try {
                List<CodeInstruction> playersIl = ReadOriginalInstructions(csPlayers, instructionReader);
                if (!VerifyPlayersGetterMorphology(playersIl, csPlayerCreatures, crPlayer, instructionReader, out playersLambdaMethod, out reason)) {
                    return false;
                }

                List<CodeInstruction> playerCreaturesIl = ReadOriginalInstructions(csPlayerCreatures, instructionReader);
                if (!VerifyPlayerCreaturesGetterMorphology(playerCreaturesIl, csCreatures, crIsPlayer, instructionReader, out playerCreaturesLambdaMethod, out reason)) {
                    return false;
                }

                List<CodeInstruction> creaturesIl = ReadOriginalInstructions(csCreatures, instructionReader);
                if (!VerifyCreaturesGetterMorphology(creaturesIl, out reason)) {
                    return false;
                }

                List<CodeInstruction> alliesIl = ReadOriginalInstructions(csAllies, instructionReader);
                if (!VerifyListFieldGetterMorphology(alliesIl, "_allies", "Allies", out reason)) {
                    return false;
                }

                List<CodeInstruction> enemiesIl = ReadOriginalInstructions(csEnemies, instructionReader);
                if (!VerifyListFieldGetterMorphology(enemiesIl, "_enemies", "Enemies", out reason)) {
                    return false;
                }

                List<CodeInstruction> crPlayerIl = ReadOriginalInstructions(crPlayer, instructionReader);
                if (!VerifyCreaturePlayerGetterMorphology(crPlayerIl, out reason)) {
                    return false;
                }

                List<CodeInstruction> crIsPlayerIl = ReadOriginalInstructions(crIsPlayer, instructionReader);
                if (!VerifyCreatureIsPlayerGetterMorphology(crIsPlayerIl, crPlayer, out reason)) {
                    return false;
                }
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }

            playersGetter = csPlayers;
            return true;
        }

        private static bool IsGenericEnumerableCall(MethodInfo called, string methodName, Type declaringType) {
            if (called == null) return false;
            if (called.DeclaringType != declaringType) return false;
            if (!string.Equals(called.Name, methodName, StringComparison.Ordinal)) return false;
            return called.IsGenericMethod;
        }

        private static bool VerifyCachedLambdaHeader(
            List<CodeInstruction> il,
            int startIndex,
            out MethodInfo lambdaMethod
        ) {
            lambdaMethod = null;
            if (il == null || il.Count < startIndex + 9) return false;
            if (il[startIndex].opcode != OpCodes.Ldsfld) return false;
            if (il[startIndex + 1].opcode != OpCodes.Dup) return false;
            if (il[startIndex + 2].opcode != OpCodes.Brtrue_S && il[startIndex + 2].opcode != OpCodes.Brtrue) return false;
            if (il[startIndex + 3].opcode != OpCodes.Pop) return false;
            if (il[startIndex + 4].opcode != OpCodes.Ldsfld) return false;
            if (il[startIndex + 5].opcode != OpCodes.Ldftn) return false;
            lambdaMethod = il[startIndex + 5].operand as MethodInfo;
            if (lambdaMethod == null) return false;
            if (il[startIndex + 6].opcode != OpCodes.Newobj) return false;
            if (il[startIndex + 7].opcode != OpCodes.Dup) return false;
            if (il[startIndex + 8].opcode != OpCodes.Stsfld) return false;
            return true;
        }

        internal static bool VerifyPlayersGetterMorphology(
            List<CodeInstruction> il,
            MethodInfo expectedPlayerCreaturesGetter,
            MethodInfo expectedCreaturePlayerGetter,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out MethodInfo lambdaMethod,
            out string reason
        ) {
            lambdaMethod = null;
            reason = null;
            if (il == null || il.Count != 14) {
                reason = "PlayersIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            if (il[0].opcode != OpCodes.Ldarg_0
                || il[1].opcode != OpCodes.Call
                || !MethodEquals(il[1].operand as MethodInfo, expectedPlayerCreaturesGetter)) {
                reason = "PlayersCallPlayerCreaturesMismatch";
                return false;
            }

            if (!VerifyCachedLambdaHeader(il, 2, out lambdaMethod)) {
                reason = "PlayersLambdaHeaderMismatch";
                return false;
            }

            Type linqType = typeof(System.Linq.Enumerable);
            MethodInfo selectCall = il[11].opcode == OpCodes.Call ? il[11].operand as MethodInfo : null;
            MethodInfo toListCall = il[12].opcode == OpCodes.Call ? il[12].operand as MethodInfo : null;
            if (!IsGenericEnumerableCall(selectCall, "Select", linqType)
                || !IsGenericEnumerableCall(toListCall, "ToList", linqType)
                || il[13].opcode != OpCodes.Ret) {
                reason = "PlayersLinqChainMismatch";
                return false;
            }

            List<CodeInstruction> lambdaIl = ReadOriginalInstructions(lambdaMethod, instructionReader);
            if (lambdaIl == null || lambdaIl.Count != 3
                || lambdaIl[0].opcode != OpCodes.Ldarg_1
                || (lambdaIl[1].opcode != OpCodes.Callvirt && lambdaIl[1].opcode != OpCodes.Call)
                || !MethodEquals(lambdaIl[1].operand as MethodInfo, expectedCreaturePlayerGetter)
                || lambdaIl[2].opcode != OpCodes.Ret) {
                reason = "PlayersLambdaBodyMismatch";
                return false;
            }

            return true;
        }

        private static bool VerifyPlayerCreaturesGetterMorphology(
            List<CodeInstruction> il,
            MethodInfo expectedCreaturesGetter,
            MethodInfo expectedCreatureIsPlayerGetter,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out MethodInfo lambdaMethod,
            out string reason
        ) {
            lambdaMethod = null;
            reason = null;
            if (il == null || il.Count != 14) {
                reason = "PlayerCreaturesIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            if (il[0].opcode != OpCodes.Ldarg_0
                || il[1].opcode != OpCodes.Call
                || !MethodEquals(il[1].operand as MethodInfo, expectedCreaturesGetter)) {
                reason = "PlayerCreaturesCallCreaturesMismatch";
                return false;
            }

            if (!VerifyCachedLambdaHeader(il, 2, out lambdaMethod)) {
                reason = "PlayerCreaturesLambdaHeaderMismatch";
                return false;
            }

            Type linqType = typeof(System.Linq.Enumerable);
            MethodInfo whereCall = il[11].opcode == OpCodes.Call ? il[11].operand as MethodInfo : null;
            MethodInfo toListCall = il[12].opcode == OpCodes.Call ? il[12].operand as MethodInfo : null;
            if (!IsGenericEnumerableCall(whereCall, "Where", linqType)
                || !IsGenericEnumerableCall(toListCall, "ToList", linqType)
                || il[13].opcode != OpCodes.Ret) {
                reason = "PlayerCreaturesLinqChainMismatch";
                return false;
            }

            List<CodeInstruction> lambdaIl = ReadOriginalInstructions(lambdaMethod, instructionReader);
            if (lambdaIl == null || lambdaIl.Count != 3
                || lambdaIl[0].opcode != OpCodes.Ldarg_1
                || (lambdaIl[1].opcode != OpCodes.Callvirt && lambdaIl[1].opcode != OpCodes.Call)
                || !MethodEquals(lambdaIl[1].operand as MethodInfo, expectedCreatureIsPlayerGetter)
                || lambdaIl[2].opcode != OpCodes.Ret) {
                reason = "PlayerCreaturesLambdaBodyMismatch";
                return false;
            }

            return true;
        }

        private static bool VerifyCreaturesGetterMorphology(List<CodeInstruction> il, out string reason) {
            reason = null;
            if (il == null || il.Count != 7) {
                reason = "CreaturesIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            FieldInfo f1 = il[1].opcode == OpCodes.Ldfld ? il[1].operand as FieldInfo : null;
            FieldInfo f2 = il[3].opcode == OpCodes.Ldfld ? il[3].operand as FieldInfo : null;
            Type linqType = typeof(System.Linq.Enumerable);
            MethodInfo concatCall = il[4].opcode == OpCodes.Call ? il[4].operand as MethodInfo : null;
            MethodInfo toListCall = il[5].opcode == OpCodes.Call ? il[5].operand as MethodInfo : null;
            if (il[0].opcode != OpCodes.Ldarg_0
                || f1 == null || f1.DeclaringType != typeof(CombatState) || !string.Equals(f1.Name, "_allies", StringComparison.Ordinal)
                || il[2].opcode != OpCodes.Ldarg_0
                || f2 == null || f2.DeclaringType != typeof(CombatState) || !string.Equals(f2.Name, "_enemies", StringComparison.Ordinal)
                || !IsGenericEnumerableCall(concatCall, "Concat", linqType)
                || !IsGenericEnumerableCall(toListCall, "ToList", linqType)
                || il[6].opcode != OpCodes.Ret) {
                reason = "CreaturesMorphologyMismatch";
                return false;
            }
            return true;
        }

        private static bool VerifyListFieldGetterMorphology(
            List<CodeInstruction> il,
            string expectedFieldName,
            string propName,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 3) {
                reason = propName + "IlCountMismatch";
                return false;
            }
            FieldInfo f = il[1].opcode == OpCodes.Ldfld ? il[1].operand as FieldInfo : null;
            if (il[0].opcode != OpCodes.Ldarg_0
                || f == null
                || f.DeclaringType != typeof(CombatState)
                || !string.Equals(f.Name, expectedFieldName, StringComparison.Ordinal)
                || il[2].opcode != OpCodes.Ret) {
                reason = propName + "FieldGetterMismatch";
                return false;
            }
            return true;
        }

        private static bool VerifyCreaturePlayerGetterMorphology(List<CodeInstruction> il, out string reason) {
            reason = null;
            if (il == null || il.Count != 3) {
                reason = "CreaturePlayerIlCountMismatch";
                return false;
            }
            FieldInfo f = il[1].opcode == OpCodes.Ldfld ? il[1].operand as FieldInfo : null;
            if (il[0].opcode != OpCodes.Ldarg_0
                || f == null
                || f.DeclaringType != typeof(Creature)
                || f.FieldType != typeof(Player)
                || il[2].opcode != OpCodes.Ret) {
                reason = "CreaturePlayerMorphologyMismatch";
                return false;
            }
            return true;
        }

        private static bool VerifyCreatureIsPlayerGetterMorphology(
            List<CodeInstruction> il,
            MethodInfo expectedCreaturePlayerGetter,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 5) {
                reason = "CreatureIsPlayerIlCountMismatch";
                return false;
            }
            if (il[0].opcode != OpCodes.Ldarg_0
                || (il[1].opcode != OpCodes.Call && il[1].opcode != OpCodes.Callvirt)
                || !MethodEquals(il[1].operand as MethodInfo, expectedCreaturePlayerGetter)
                || il[2].opcode != OpCodes.Ldnull
                || il[3].opcode != OpCodes.Cgt_Un
                || il[4].opcode != OpCodes.Ret) {
                reason = "CreatureIsPlayerMorphologyMismatch";
                return false;
            }
            return true;
        }

        private static bool MethodEquals(MethodInfo a, MethodInfo b) {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.MetadataToken == b.MetadataToken && a.Module == b.Module;
        }

        private static IEnumerable<CodeInstruction> CombatStatePlayersTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            MethodInfo buildSnapshot = typeof(CombatStatePlayersSnapshotBridge).GetMethod(
                "BuildPlayersSnapshot",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(CombatState) },
                null
            );

            MethodInfo csPlayerCreatures = ResolveGetter(typeof(CombatState), "PlayerCreatures");
            MethodInfo crPlayer = ResolveGetter(typeof(Creature), "Player");
            MethodInfo unused;
            MethodInfo unusedLambda0;
            MethodInfo unusedLambda1;
            MethodInfo unusedLambda2;
            string failReason = null;
            if (buildSnapshot == null
                || !VerifyPlayersGetterMorphology(original, csPlayerCreatures, crPlayer, null, out unusedLambda0, out failReason)
                || !VerifyAllVanillaMorphologies(null, out unused, out unusedLambda1, out unusedLambda2, out failReason)) {
                string reason = buildSnapshot == null ? "BridgeMethodMissing" : (failReason ?? "MorphologyChanged");
                if (_inInitialInstall) {
                    _failureReason = reason;
                } else {
                    _installed = false;
                    _failureReason = reason;
                    _statusTag = "Deactivated(" + reason + ")";
                    EmitWarn("[Sts2PerfCompatFix] Combat Players snapshot optimization deactivated on re-transpile: " + reason);
                    Diagnostics.EnqueueNote("COMBAT_PLAYERS_SNAPSHOT_DEACTIVATED reason=" + reason);
                }
                return original;
            }

            if (_inInitialInstall) {
                _initialApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);

            List<CodeInstruction> rewritten = new List<CodeInstruction>(3);
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
            rewritten.Add(new CodeInstruction(OpCodes.Call, buildSnapshot));
            rewritten.Add(new CodeInstruction(OpCodes.Ret));
            return rewritten;
        }

        public static CombatPlayersSnapshotStats GetStatsSnapshot() {
            CombatPlayersSnapshotStats stats = new CombatPlayersSnapshotStats();
            stats.Installed = _installed;
            if (_installed || _installAttempted) {
                stats.StatusTag = _statusTag;
            } else {
                stats.StatusTag = CompatConfig.EnableCombatPlayersSnapshot ? _statusTag : CompatConfig.CombatPlayersSnapshotDisabledReason;
            }
            stats.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);
            stats.FailureReason = _failureReason;
            return stats;
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _installAttempted = false;
                _installed = false;
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _failureReason = null;
                Interlocked.Exchange(ref _transpilerApplyCount, 0);
                _initialApplyCount = 0;
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }
    }
}
