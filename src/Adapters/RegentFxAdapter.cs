using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    internal struct RegentFxDemandGateStats {
        public bool Installed;
        public string StatusTag;
        public long OmittedCalls;
        public long AllowedCreateCalls;
        public long TranspilerApplyCount;
        public string FailureReason;
    }

    /// <summary>
    /// On-demand gate for RegentFX's SupermassivePatch.EnsureController(Player).
    /// Defers allocating and initializing SupermassiveController in singleplayer until
    /// Supermassive actually appears in Hand, DrawPile, DiscardPile, or PlayPile, avoiding
    /// unneeded combat-entry and mid-combat JIT/node instantiation spikes.
    /// </summary>
    internal static class RegentFxAdapter {
        private const string AdapterName = "RegentFxDemandGate";

        private static readonly object LifecycleSync = new object();

        private static bool _terminal;
        private static int _active;
        private static bool _inInitialInstall;
        private static string _statusTag = "NotInstalled";
        private static string _failureReason;

        private static long _omittedCalls;
        private static long _allowedCreateCalls;
        private static long _transpilerApplyCount;

        private static Type _targetRoomType;
        private static Type _targetPlayerType;
        private static Type _targetCreatureNodeType;
        private static Type _targetControllerType;
        private static MethodInfo _targetVfxGetter;
        private static MethodInfo _targetIsMe;
        private static MethodInfo _targetGetController;

        internal static Func<Player, bool> _testCanOmitOverride;

        public static RegentFxDemandGateStats GetStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentFxDemandGateStats {
                    Installed = Volatile.Read(ref _active) != 0,
                    StatusTag = _statusTag,
                    OmittedCalls = Interlocked.Read(ref _omittedCalls),
                    AllowedCreateCalls = Interlocked.Read(ref _allowedCreateCalls),
                    TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount),
                    FailureReason = _failureReason
                };
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _terminal = false;
                Volatile.Write(ref _active, 0);
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _failureReason = null;
                _targetRoomType = null;
                _targetPlayerType = null;
                _targetCreatureNodeType = null;
                _targetControllerType = null;
                _targetVfxGetter = null;
                _targetIsMe = null;
                _targetGetController = null;
                _testCanOmitOverride = null;
            }
            Interlocked.Exchange(ref _omittedCalls, 0L);
            Interlocked.Exchange(ref _allowedCreateCalls, 0L);
            Interlocked.Exchange(ref _transpilerApplyCount, 0L);
        }

        public static bool TryInstall(Assembly regentFxAssembly, PatchRegistry registry) {
            return TryInstallInternal(
                regentFxAssembly,
                registry,
                "RegentFX.Scripts.Patches.SupermassivePatch",
                "RegentFX.Scripts.Vfx.SupermassiveController",
                "RegentFX.Scripts.Entry",
                typeof(NCombatRoom),
                typeof(Player),
                typeof(NCreature),
                null
            );
        }

        internal static bool TryInstallInternal(
            Assembly regentFxAssembly,
            PatchRegistry registry,
            string patchTypeName,
            string controllerTypeName,
            string entryTypeName,
            Type roomType,
            Type playerType,
            Type creatureNodeType,
            Func<MethodBase, List<CodeInstruction>> instructionReader
        ) {
            if (regentFxAssembly == null || registry == null || roomType == null || playerType == null || creatureNodeType == null) {
                return false;
            }

            if (!CompatConfig.EnableRegentFxDemandGate) {
                lock (LifecycleSync) {
                    if (!_terminal) {
                        _terminal = true;
                        Volatile.Write(ref _active, 0);
                        _statusTag = "Disabled";
                        _failureReason = null;
                    }
                }
                return false;
            }

            lock (LifecycleSync) {
                if (_terminal) return false;
            }

            if (registry.CheckRestartRequiredForModReload(AdapterName, regentFxAssembly)) {
                MarkTerminal(false, "RestartRequired", "Mod reload requires restart");
                return false;
            }

            string adapterKey = PatchRegistry.BuildModuleKey(AdapterName, regentFxAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type patchType = regentFxAssembly.GetType(patchTypeName, false);
            Type controllerType = regentFxAssembly.GetType(controllerTypeName, false);
            Type entryType = !string.IsNullOrEmpty(entryTypeName) ? regentFxAssembly.GetType(entryTypeName, false) : null;
            if (patchType == null || controllerType == null) {
                RecordUnsupported(registry, adapterKey, "SupermassivePatch", "SupermassivePatch or SupermassiveController missing");
                return false;
            }

            MethodInfo mEnsure = RegentCommon.ResolveStaticMethod(patchType, "EnsureController", controllerType, new Type[] { playerType });
            if (mEnsure == null) {
                RecordUnsupported(registry, adapterKey, "SupermassivePatch.EnsureController", "EnsureController(Player) method missing");
                return false;
            }

            if (RegentCommon.HasAnyHarmonyPatchOnMethod(mEnsure)) {
                RecordUnsupported(registry, adapterKey, "SupermassivePatch.EnsureController", "ExternalPatchPresent");
                return false;
            }

            PropertyInfo pVfxContainer = roomType.GetProperty("CombatVfxContainer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo mVfxGetter = pVfxContainer != null ? pVfxContainer.GetGetMethod(true) : null;
            MethodInfo mIsMe = null;
            if (roomType == typeof(NCombatRoom) && playerType == typeof(Player)) {
                mIsMe = typeof(LocalContext).GetMethod("IsMe", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(Player) }, null);
            }
            PropertyInfo pEntryController = entryType != null ? entryType.GetProperty("SupermassiveController", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) : null;
            MethodInfo mGetController = pEntryController != null ? pEntryController.GetGetMethod(true) : null;

            // Older releases store a single controller on Entry. Newer ones keep
            // a player-keyed cache in the patch. A missing getter alone is never proof.
            if (mVfxGetter == null || (roomType == typeof(NCombatRoom) &&
                (entryType == null || (mGetController != null && mIsMe == null)))) {
                RecordUnsupported(registry, adapterKey, "SupermassivePatch.Dependencies", "Missing VFX, Entry or local-player metadata");
                return false;
            }

            List<CodeInstruction> originalIl;
            try {
                originalIl = instructionReader != null ? instructionReader(mEnsure) : PatchProcessor.GetOriginalInstructions(mEnsure);
            } catch (Exception ex) {
                RecordUnsupported(registry, adapterKey, "SupermassivePatch.EnsureController", "IlReadFailed:" + ex.GetType().Name);
                return false;
            }

            int createIdx;
            string ilReason;
            if (!VerifyEnsureControllerIl(
                mEnsure,
                roomType,
                playerType,
                creatureNodeType,
                controllerType,
                mVfxGetter,
                mIsMe,
                mGetController,
                originalIl,
                out createIdx,
                out ilReason)) {
                RecordUnsupported(registry, adapterKey, "SupermassivePatch.EnsureController", ilReason ?? "IlMismatch");
                return false;
            }

            MethodInfo transpiler = typeof(RegentFxAdapter).GetMethod("EnsureControllerTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            if (transpiler == null) {
                RecordUnsupported(registry, adapterKey, "RegentFxTranspiler", "Internal transpiler missing");
                return false;
            }

            lock (LifecycleSync) {
                _targetRoomType = roomType;
                _targetPlayerType = playerType;
                _targetCreatureNodeType = creatureNodeType;
                _targetControllerType = controllerType;
                _targetVfxGetter = mVfxGetter;
                _targetIsMe = mIsMe;
                _targetGetController = mGetController;
                _inInitialInstall = true;
                Volatile.Write(ref _active, 1);
            }

            bool ok = false;
            try {
                ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                    if (!registry.TryTranspile(adapterKey, "SupermassivePatch.EnsureController(DemandGate)", mEnsure, transpiler, applied)) {
                        return AdapterInstallResult.Failed;
                    }
                    return AdapterInstallResult.Completed;
                });
            } finally {
                lock (LifecycleSync) {
                    _inInitialInstall = false;
                }
            }

            if (ok && Interlocked.Read(ref _transpilerApplyCount) > 0) {
                MarkTerminal(true, "Active(Transpiled)", null);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] RegentFX Supermassive on-demand gate installed.");
                return true;
            }

            Volatile.Write(ref _active, 0);
            AdapterState st = registry.GetAdapterState(adapterKey);
            string failDetail = _failureReason ?? ("Install failed; state=" + st);
            MarkTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", failDetail);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] RegentFX Supermassive demand gate inactive (" + failDetail + ").");
            return false;
        }

        internal static bool VerifyEnsureControllerIl(
            MethodBase ensureMethod,
            Type roomType,
            Type playerType,
            Type creatureNodeType,
            Type controllerType,
            MethodInfo expectedVfxGetter,
            MethodInfo expectedIsMe,
            MethodInfo expectedGetController,
            List<CodeInstruction> instructions,
            out int createIdx,
            out string reason
        ) {
            createIdx = -1;
            reason = null;

            if (ensureMethod == null || roomType == null || playerType == null || creatureNodeType == null || controllerType == null) {
                reason = "NullMetadata";
                return false;
            }

            MethodInfo ensureMi = ensureMethod as MethodInfo;
            if (!ensureMethod.IsStatic || ensureMethod.IsAbstract || ensureMethod.IsGenericMethodDefinition ||
                ensureMi == null || ensureMi.ReturnType != controllerType) {
                reason = "SignatureMismatch";
                return false;
            }

            ParameterInfo[] ps = ensureMethod.GetParameters();
            if (ps == null || ps.Length != 1 || ps[0].ParameterType != playerType) {
                reason = "ParamMismatch";
                return false;
            }

            MethodBody body = null;
            try { body = ensureMethod.GetMethodBody(); } catch { body = null; }
            IList<LocalVariableInfo> locals = body != null ? body.LocalVariables : null;
            bool perPlayer = UsesPlayerArgument(roomType, expectedGetController);
            if (locals == null || locals.Count != 4 ||
                locals[0].LocalType != roomType ||
                locals[1].LocalType != (perPlayer ? controllerType : playerType) ||
                locals[2].LocalType != creatureNodeType ||
                locals[3].LocalType != controllerType) {
                reason = "LocalLayoutMismatch";
                return false;
            }

            if (instructions == null || instructions.Count < 10) {
                reason = "EmptyOrShortIl";
                return false;
            }

            if (IlGuardHelper.CountAllExceptionBlocks(instructions) != 0) {
                reason = "UnexpectedExceptionBlock";
                return false;
            }

            int newobjCount = 0;
            for (int i = 0; i < instructions.Count; i++) {
                CodeInstruction ci = instructions[i];
                if (ci != null && ci.opcode == OpCodes.Newobj) {
                    ConstructorInfo ctor = ci.operand as ConstructorInfo;
                    if (ctor == null || ctor.DeclaringType != controllerType || ctor.GetParameters().Length != 0) {
                        reason = "UnexpectedNewobjTarget";
                        return false;
                    }
                    createIdx = i;
                    newobjCount++;
                }
            }

            if (newobjCount != 1 || createIdx < 5 || createIdx + 1 >= instructions.Count) {
                reason = "UnexpectedNewobjCount(" + newobjCount + ")";
                return false;
            }

            if (perPlayer) {
                if (!VerifyPlayerCache(ensureMi, playerType, controllerType, expectedVfxGetter, instructions, createIdx)) {
                    reason = "PlayerCacheLayoutMismatch";
                    return false;
                }
                return true;
            }

            bool seenGetController = expectedGetController == null;
            bool seenIsMe = expectedIsMe == null;
            for (int i = 0; i < createIdx; i++) {
                CodeInstruction ci = instructions[i];
                if (ci == null || (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt)) continue;
                MethodInfo callee = ci.operand as MethodInfo;
                if (callee == null) continue;
                if (!seenGetController && IlGuardHelper.MethodEquals(callee, expectedGetController)) {
                    seenGetController = true;
                }
                if (!seenIsMe && IlGuardHelper.MethodEquals(callee, expectedIsMe)) {
                    seenIsMe = true;
                }
            }

            if (!seenGetController || !seenIsMe) {
                reason = string.Format("MissingExpectedPreChecks(ctrl={0},isMe={1})", seenGetController, seenIsMe);
                return false;
            }

            if (!IlGuardHelper.IsStlocIndex(instructions[createIdx + 1], 3)) {
                reason = "MissingStloc3AfterNewobj";
                return false;
            }

            bool preCreateGuardOk =
                IlGuardHelper.IsLdlocIndex(instructions[createIdx - 5], 0) &&
                (expectedVfxGetter == null ||
                 IlGuardHelper.IsCallTo(instructions[createIdx - 4], OpCodes.Callvirt, expectedVfxGetter) ||
                 IlGuardHelper.IsCallTo(instructions[createIdx - 4], OpCodes.Call, expectedVfxGetter)) &&
                IlGuardHelper.IsBranchTo(instructions, createIdx - 3, OpCodes.Brtrue_S, OpCodes.Brtrue, createIdx) &&
                instructions[createIdx - 2] != null && instructions[createIdx - 2].opcode == OpCodes.Ldnull &&
                instructions[createIdx - 1] != null && instructions[createIdx - 1].opcode == OpCodes.Ret;

            if (!preCreateGuardOk) {
                reason = "PreCreateBranchMorphologyMismatch";
                return false;
            }

            if (CountBranchesTargeting(instructions, createIdx) != 1) {
                reason = "UnexpectedAdditionalBranchToCreate";
                return false;
            }

            return true;
        }

        private static bool UsesPlayerArgument(Type room, MethodInfo getter) {
            return room == typeof(NCombatRoom) && getter == null;
        }

        // Confirm the owner, the cache-hit return and the guarded allocation
        // together. Never read local 1 as a Player in the player-keyed layout.
        private static bool VerifyPlayerCache(MethodInfo ensure, Type player, Type controller,
            MethodInfo vfx, List<CodeInstruction> il, int i) {
            if (i < 19 || i + 16 != il.Count || player != typeof(Player) || ensure.DeclaringType == null ||
                vfx == null || CountBranchesTargeting(il, i) != 1) return false;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type patch = ensure.DeclaringType;
            Type dict = typeof(Dictionary<,>).MakeGenericType(player, controller);
            FieldInfo cache = patch.GetField("Controllers", flags);
            if (cache == null || !cache.IsInitOnly || cache.FieldType != dict) return false;
            Type settings = patch.Assembly.GetType("RegentFX.Scripts.Setting", false);
            MethodInfo show = settings == null ? null : settings.GetMethod("CanShowEffects", flags, null, new[] { player }, null);
            if (show == null || show.ReturnType != typeof(bool)) return false;
            int check = il.FindIndex(x => IlGuardHelper.IsCallTo(x, OpCodes.Call, show));
            if (check < 1 || check >= i - 18 || !IlGuardHelper.IsLdargIndex(il[check - 1], 0) ||
                !IlGuardHelper.IsBranchTo(il, check + 1, OpCodes.Brfalse_S, OpCodes.Brfalse, i - 18) ||
                il[i - 18].opcode != OpCodes.Ldnull || il[i - 17].opcode != OpCodes.Ret) return false;

            MethodInfo lookup = dict.GetMethod("TryGetValue", new[] { player, controller.MakeByRefType() });
            MethodInfo add = dict.GetMethod("Add", new[] { player, controller });
            MethodInfo init = controller.GetMethod("Initialize", BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic, null, new[] { typeof(NCreature), player }, null);
            return IlGuardHelper.IsFieldAccess(il[i - 16], OpCodes.Ldsfld, cache) &&
                IlGuardHelper.IsLdargIndex(il[i - 15], 0) && IlGuardHelper.IsLdlocaIndex(il[i - 14], 1) &&
                IlGuardHelper.IsCallTo(il[i - 13], OpCodes.Callvirt, lookup) &&
                IlGuardHelper.IsBranchTo(il, i - 12, OpCodes.Brfalse_S, OpCodes.Brfalse, i - 9) &&
                IlGuardHelper.IsLdlocIndex(il[i - 11], 1) && il[i - 10].opcode == OpCodes.Ret &&
                IlGuardHelper.IsLdlocIndex(il[i - 9], 0) && IlGuardHelper.IsLdargIndex(il[i - 8], 0) &&
                IlGuardHelper.IsStlocIndex(il[i - 5], 2) && IlGuardHelper.IsLdlocIndex(il[i - 4], 2) &&
                IlGuardHelper.IsBranchTo(il, i - 3, OpCodes.Brtrue_S, OpCodes.Brtrue, i) &&
                il[i - 2].opcode == OpCodes.Ldnull && il[i - 1].opcode == OpCodes.Ret &&
                IlGuardHelper.IsStlocIndex(il[i + 1], 3) && IlGuardHelper.IsLdlocIndex(il[i + 2], 0) &&
                IlGuardHelper.IsCallTo(il[i + 3], OpCodes.Callvirt, vfx) &&
                IlGuardHelper.IsLdlocIndex(il[i + 6], 3) && IlGuardHelper.IsLdlocIndex(il[i + 7], 2) &&
                IlGuardHelper.IsLdargIndex(il[i + 8], 0) && IlGuardHelper.IsCallTo(il[i + 9], OpCodes.Callvirt, init) &&
                IlGuardHelper.IsFieldAccess(il[i + 10], OpCodes.Ldsfld, cache) &&
                IlGuardHelper.IsLdargIndex(il[i + 11], 0) && IlGuardHelper.IsLdlocIndex(il[i + 12], 3) &&
                IlGuardHelper.IsCallTo(il[i + 13], OpCodes.Callvirt, add) &&
                IlGuardHelper.IsLdlocIndex(il[i + 14], 3) && il[i + 15].opcode == OpCodes.Ret;
        }

        private static int CountBranchesTargeting(List<CodeInstruction> il, int targetIdx) {
            if (il == null || targetIdx < 0 || targetIdx >= il.Count) return 0;
            List<Label> labels = il[targetIdx].labels;
            if (labels == null || labels.Count == 0) return 0;
            int count = 0;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || !(ci.operand is Label)) continue;
                if (labels.Contains((Label)ci.operand)) {
                    count++;
                }
            }
            return count;
        }

        private static IEnumerable<CodeInstruction> EnsureControllerTranspiler(
            IEnumerable<CodeInstruction> instructions,
            MethodBase original,
            ILGenerator ilGen
        ) {
            List<CodeInstruction> src = new List<CodeInstruction>(instructions);
            MethodInfo gateMethod = typeof(RegentFxAdapter).GetMethod("CanOmitSupermassiveController", BindingFlags.Public | BindingFlags.Static);
            if (gateMethod == null || ilGen == null) {
                HandleTranspilerFailure("GateOrIlGenMissing");
                return src;
            }

            int createIdx;
            string ilReason;
            if (!VerifyEnsureControllerIl(
                original,
                _targetRoomType,
                _targetPlayerType,
                _targetCreatureNodeType,
                _targetControllerType,
                _targetVfxGetter,
                _targetIsMe,
                _targetGetController,
                src,
                out createIdx,
                out ilReason)) {
                HandleTranspilerFailure(ilReason ?? "ReTranspileMismatch");
                return src;
            }

            List<CodeInstruction> dst = new List<CodeInstruction>(src.Count + 5);
            for (int i = 0; i < src.Count; i++) {
                if (i == createIdx) {
                    Label createLabel = ilGen.DefineLabel();
                    CodeInstruction loadPlayer = new CodeInstruction(UsesPlayerArgument(_targetRoomType, _targetGetController)
                        ? OpCodes.Ldarg_0 : OpCodes.Ldloc_1);
                    if (src[i].labels != null && src[i].labels.Count > 0) {
                        loadPlayer.labels.AddRange(src[i].labels);
                    }
                    CodeInstruction createCi = new CodeInstruction(src[i]);
                    createCi.labels.Clear();
                    createCi.labels.Add(createLabel);

                    dst.Add(loadPlayer);
                    dst.Add(new CodeInstruction(OpCodes.Call, gateMethod));
                    dst.Add(new CodeInstruction(OpCodes.Brfalse_S, createLabel));
                    dst.Add(new CodeInstruction(OpCodes.Ldnull));
                    dst.Add(new CodeInstruction(OpCodes.Ret));
                    dst.Add(createCi);
                } else {
                    dst.Add(new CodeInstruction(src[i]));
                }
            }

            Interlocked.Increment(ref _transpilerApplyCount);
            return dst;
        }

        public static bool CanOmitSupermassiveController(Player player) {
            if (!CompatConfig.EnableRegentFxDemandGate || Volatile.Read(ref _active) == 0) {
                return false;
            }

            Func<Player, bool> testOverride = _testCanOmitOverride;
            bool omit = testOverride != null ? testOverride(player) : ShouldOmitLive(player);

            if (omit) {
                if (CompatConfig.EnableBasicDiagnostics || testOverride != null) {
                    Interlocked.Increment(ref _omittedCalls);
                }
                return true;
            }

            if (CompatConfig.EnableBasicDiagnostics || testOverride != null) {
                Interlocked.Increment(ref _allowedCreateCalls);
            }
            return false;
        }

        private static bool ShouldOmitLive(Player player) {
            if (player == null) return false;
            RunManager runManager = RunManager.Instance;
            if (runManager == null || !runManager.IsSingleplayerOrFakeMultiplayer) {
                return false;
            }
            PlayerCombatState combat = player.PlayerCombatState;
            if (combat == null) return false;
            return IsSupermassiveKnownAbsent(combat.Hand) &&
                   IsSupermassiveKnownAbsent(combat.DrawPile) &&
                   IsSupermassiveKnownAbsent(combat.DiscardPile) &&
                   IsSupermassiveKnownAbsent(combat.PlayPile);
        }

        internal static bool IsSupermassiveKnownAbsent(CardPile pile) {
            if (pile == null) return false;
            List<CardModel> cards = pile.Cards as List<CardModel>;
            if (cards == null) return false;
            int count = cards.Count;
            for (int i = 0; i < count; i++) {
                if (cards[i] is Supermassive) {
                    return false;
                }
            }
            return true;
        }

        private static void HandleTranspilerFailure(string reason) {
            lock (LifecycleSync) {
                _failureReason = reason;
                if (!_inInitialInstall) {
                    Volatile.Write(ref _active, 0);
                    _statusTag = "Deactivated(" + reason + ")";
                }
            }
            if (!_inInitialInstall) {
                RegentCommon.EmitWarn("[Sts2PerfCompatFix] RegentFX Supermassive demand gate deactivated on re-transpile: " + reason);
                Diagnostics.EnqueueNote("REGENT_FX_GATE_DEACTIVATED reason=" + reason);
            }
        }

        private static void RecordUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkTerminal(false, "Unsupported", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkTerminal(bool active, string statusTag, string reason) {
            lock (LifecycleSync) {
                _terminal = true;
                Volatile.Write(ref _active, active ? 1 : 0);
                _statusTag = statusTag;
                _failureReason = reason;
            }
        }
    }
}
