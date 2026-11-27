using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;

namespace Sts2PerfCompatFix {
    internal struct CardModelPileFastStats {
        public bool Installed;
        public string StatusTag;
        public long TranspilerApplyCount;
        public string FailureReason;
    }

    internal static class CardModelPileFastPathBridge {
        /// <summary>
        /// Searches the owner's combat piles and deck without allocating LINQ Concat/FirstOrDefault
        /// iterators or delegate closures, while retaining Enumerable.Contains(pile.Cards, card)
        /// on public CardPile.Cards to preserve custom collection lookup semantics and CardPile.Cards patches.
        /// </summary>
        public static CardPile FindPileFast(Player owner, CardModel card) {
            if (owner == null || card == null) return null;

            PlayerCombatState pcs = owner.PlayerCombatState;
            if (pcs != null) {
                IReadOnlyList<CardPile> allPiles = pcs.AllPiles;
                if (allPiles != null) {
                    int count = allPiles.Count;
                    for (int i = 0; i < count; i++) {
                        CardPile pile = allPiles[i];
                        if (pile != null) {
                            IReadOnlyList<CardModel> cards = pile.Cards;
                            if (cards != null && Enumerable.Contains(cards, card)) {
                                return pile;
                            }
                        }
                    }
                }
            }

            CardPile deck = owner.Deck;
            if (deck != null) {
                IReadOnlyList<CardModel> deckCards = deck.Cards;
                if (deckCards != null && Enumerable.Contains(deckCards, card)) {
                    return deck;
                }
            }

            return null;
        }
    }

    /// <summary>
    /// Optimizes CardModel.get_Pile by replacing its Player.Piles + FirstOrDefault LINQ chain
    /// with a direct load of CardModel._owner (avoiding CardModel.Owner's AssertMutable check on
    /// canonical cards) and indexed outer pile iteration, while explicitly allowing pure Postfix
    /// patches (such as GensokyoSpire's FusedCardPilePatch) and failing closed on unsupported patches.
    /// </summary>
    internal static class CardModelPileFastPathAdapter {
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
            TryInstall(registry, null, null, null, GodotInfoLog, GodotWarnLog);
        }

        internal static void TryInstall(
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, Patches> patchInfoReader,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableCardModelPileFastPath || registry == null) return;

            string adapterKey = "CardModelPileFastPath:" + PatchRegistry.BuildModuleKey("sts2", typeof(CardModel).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            Func<MethodBase, Patches> infoReader = patchInfoReader != null
                ? patchInfoReader
                : ReadHarmonyPatchInfoSafe;

            MethodInfo pileGetter;
            FieldInfo ownerField;
            MethodInfo pileLambda;
            string morphReason;
            if (!VerifyVanillaMorphologies(instructionReader, out pileGetter, out ownerField, out pileLambda, out morphReason)) {
                _statusTag = "Unsupported(" + morphReason + ")";
                _failureReason = morphReason;
                registry.Record(adapterKey, "CardModel.get_Pile", HookInstallStatus.Unsupported, morphReason);
                EmitWarn("[Sts2PerfCompatFix] CardModel.Pile fast path skipped (" + morphReason + "); vanilla CardModel.Pile preserved.");
                return;
            }

            bool hasExtPostfix;
            bool hasExtRetained;
            string conflictReason;
            if (DetectExternalPatchConflicts(checker, infoReader, pileGetter, pileLambda, out hasExtPostfix, out hasExtRetained, out conflictReason)) {
                _statusTag = "Skipped(" + conflictReason + ")";
                _failureReason = conflictReason;
                registry.Record(adapterKey, "CardModel.get_Pile", HookInstallStatus.Unsupported, conflictReason);
                EmitWarn("[Sts2PerfCompatFix] CardModel.Pile fast path skipped (" + conflictReason + "); vanilla CardModel.Pile preserved.");
                return;
            }

            MethodInfo transpiler = typeof(CardModelPileFastPathAdapter).GetMethod(
                "CardModelPileTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "CardModel.get_Pile", HookInstallStatus.Failed, _failureReason);
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "CardModel.get_Pile", pileGetter, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "PatchFailed";
                        }
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "TranspilerDidNotApplyCleanly(count=" + _initialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "CardModel.get_Pile", HookInstallStatus.Unsupported, _failureReason);
                        return AdapterInstallResult.Failed;
                    }

                    _installed = true;
                    if (hasExtPostfix && hasExtRetained) {
                        _statusTag = "Active(Patched+ExtPostfix+ExtRetained)";
                    } else if (hasExtPostfix) {
                        _statusTag = "Active(Patched+ExtPostfix)";
                    } else if (hasExtRetained) {
                        _statusTag = "Active(Patched+ExtRetained)";
                    } else {
                        _statusTag = "Active(Patched)";
                    }
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] CardModel.Pile fast path installed (extPostfix=" + hasExtPostfix + ", extRetained=" + hasExtRetained + ").");
            } else {
                if (!_statusTag.StartsWith("Unsupported(") && !_statusTag.StartsWith("Skipped(")) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] CardModel.Pile fast path failed (" + (_failureReason ?? "InstallFailed") + "); vanilla CardModel.Pile preserved.");
            }
        }

        private static Patches ReadHarmonyPatchInfoSafe(MethodBase method) {
            if (method == null) return null;
            return Harmony.GetPatchInfo(method);
        }

        private static MethodInfo ResolveGetter(Type type, string propertyName) {
            if (type == null || string.IsNullOrEmpty(propertyName)) return null;
            PropertyInfo prop = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return prop != null ? prop.GetGetMethod(true) : null;
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        internal static bool DetectExternalPatchConflicts(
            Func<MethodBase, bool> checker,
            Func<MethodBase, Patches> infoReader,
            MethodInfo pileGetter,
            MethodInfo pileLambda,
            out bool hasExtPostfix,
            out string reason
        ) {
            bool unusedRetained;
            return DetectExternalPatchConflicts(checker, infoReader, pileGetter, pileLambda, out hasExtPostfix, out unusedRetained, out reason);
        }

        internal static bool DetectExternalPatchConflicts(
            Func<MethodBase, bool> checker,
            Func<MethodBase, Patches> infoReader,
            MethodInfo pileGetter,
            MethodInfo pileLambda,
            out bool hasExtPostfix,
            out bool hasExtRetained,
            out string reason
        ) {
            hasExtPostfix = false;
            hasExtRetained = false;
            reason = null;

            if (checker == null || infoReader == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            // Fail closed on bypassed targets (Player.Piles, Player.Deck, and vanilla lambda);
            // retained getters (Player.PlayerCombatState, PlayerCombatState.AllPiles) are still
            // invoked directly in vanilla order by CardModelPileFastPathBridge.FindPileFast.
            MethodBase[] bypassTargets = new MethodBase[] {
                ResolveGetter(typeof(Player), "Piles"),
                ResolveGetter(typeof(Player), "Deck"),
                pileLambda
            };
            string[] bypassNames = new string[] {
                "Player.Piles",
                "Player.Deck",
                "CardModel.Pile.Lambda"
            };

            for (int i = 0; i < bypassTargets.Length; i++) {
                if (bypassTargets[i] == null) {
                    reason = "TargetMissing:" + bypassNames[i];
                    return true;
                }
                if (checker(bypassTargets[i])) {
                    reason = "ExternalPatch:" + bypassNames[i];
                    return true;
                }
            }

            MethodBase[] retainedTargets = new MethodBase[] {
                ResolveGetter(typeof(Player), "PlayerCombatState"),
                ResolveGetter(typeof(PlayerCombatState), "AllPiles")
            };
            string[] retainedNames = new string[] {
                "Player.PlayerCombatState",
                "PlayerCombatState.AllPiles"
            };

            for (int i = 0; i < retainedTargets.Length; i++) {
                if (retainedTargets[i] == null) {
                    reason = "TargetMissing:" + retainedNames[i];
                    return true;
                }
                if (checker(retainedTargets[i])) {
                    hasExtRetained = true;
                }
            }

            try {
                Patches info = infoReader(pileGetter);
                if (info != null) {
                    if (info.Prefixes != null && info.Prefixes.Count > 0) {
                        reason = "ExternalPrefix:CardModel.Pile";
                        return true;
                    }
                    if (info.Transpilers != null && info.Transpilers.Count > 0) {
                        reason = "ExternalTranspiler:CardModel.Pile";
                        return true;
                    }
                    if (info.Finalizers != null && info.Finalizers.Count > 0) {
                        reason = "ExternalFinalizer:CardModel.Pile";
                        return true;
                    }
                    if (info.InnerPrefixes != null && info.InnerPrefixes.Count > 0) {
                        reason = "ExternalInnerPrefix:CardModel.Pile";
                        return true;
                    }
                    if (info.InnerPostfixes != null && info.InnerPostfixes.Count > 0) {
                        reason = "ExternalInnerPostfix:CardModel.Pile";
                        return true;
                    }
                    if (info.Postfixes != null && info.Postfixes.Count > 0) {
                        hasExtPostfix = true;
                    }
                }
            } catch (Exception ex) {
                reason = "PatchInspectException:" + ex.GetType().Name;
                return true;
            }

            return false;
        }

        internal static bool VerifyVanillaMorphologies(
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out MethodInfo pileGetter,
            out FieldInfo ownerField,
            out MethodInfo pileLambda,
            out string reason
        ) {
            pileGetter = null;
            ownerField = null;
            pileLambda = null;
            reason = null;

            MethodInfo csPile = ResolveGetter(typeof(CardModel), "Pile");
            MethodInfo playerPiles = ResolveGetter(typeof(Player), "Piles");
            MethodInfo playerDeck = ResolveGetter(typeof(Player), "Deck");
            MethodInfo playerCombatState = ResolveGetter(typeof(Player), "PlayerCombatState");
            MethodInfo pcsAllPiles = ResolveGetter(typeof(PlayerCombatState), "AllPiles");
            MethodInfo pileCards = ResolveGetter(typeof(CardPile), "Cards");

            if (csPile == null || playerPiles == null || playerDeck == null || playerCombatState == null || pcsAllPiles == null || pileCards == null) {
                reason = "TargetMethodMissing";
                return false;
            }
            if (csPile.ReturnType != typeof(CardPile) || csPile.GetParameters().Length != 0) {
                reason = "PileSignatureMismatch";
                return false;
            }

            FieldInfo cardOwnerField = typeof(CardModel).GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic);
            if (cardOwnerField == null || cardOwnerField.FieldType != typeof(Player)) {
                reason = "OwnerFieldMissing";
                return false;
            }

            try {
                List<CodeInstruction> pileIl = ReadOriginalInstructions(csPile, instructionReader);
                if (!VerifyCardPileGetterMorphology(pileIl, cardOwnerField, playerPiles, pileCards, instructionReader, out pileLambda, out reason)) {
                    return false;
                }

                List<CodeInstruction> playerPilesIl = ReadOriginalInstructions(playerPiles, instructionReader);
                if (!VerifyPlayerPilesMorphology(playerPilesIl, playerDeck, playerCombatState, pcsAllPiles, out reason)) {
                    return false;
                }
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }

            pileGetter = csPile;
            ownerField = cardOwnerField;
            return true;
        }

        internal static bool VerifyCardPileGetterMorphology(
            List<CodeInstruction> il,
            FieldInfo expectedOwnerField,
            MethodInfo expectedPlayerPilesGetter,
            MethodInfo expectedPileCardsGetter,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out MethodInfo lambdaMethod,
            out string reason
        ) {
            lambdaMethod = null;
            reason = null;

            if (il == null || il.Count != 13) {
                reason = "PileIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            if (il[0].opcode != OpCodes.Ldarg_0
                || !IlGuardHelper.IsFieldAccess(il[1], OpCodes.Ldfld, expectedOwnerField)
                || il[2].opcode != OpCodes.Dup
                || (il[3].opcode != OpCodes.Brtrue_S && il[3].opcode != OpCodes.Brtrue)
                || il[4].opcode != OpCodes.Pop
                || il[5].opcode != OpCodes.Ldnull
                || il[6].opcode != OpCodes.Ret
                || (il[7].opcode != OpCodes.Call && il[7].opcode != OpCodes.Callvirt)
                || !IlGuardHelper.MethodEquals(il[7].operand as MethodInfo, expectedPlayerPilesGetter)
                || il[8].opcode != OpCodes.Ldarg_0
                || il[9].opcode != OpCodes.Ldftn
                || il[10].opcode != OpCodes.Newobj
                || il[11].opcode != OpCodes.Call
                || il[12].opcode != OpCodes.Ret) {
                reason = "PileGetterMorphologyMismatch";
                return false;
            }

            MethodInfo firstOrDefaultCall = il[11].operand as MethodInfo;
            if (firstOrDefaultCall == null || firstOrDefaultCall.DeclaringType != typeof(Enumerable)
                || !string.Equals(firstOrDefaultCall.Name, "FirstOrDefault", StringComparison.Ordinal)
                || !firstOrDefaultCall.IsGenericMethod) {
                reason = "PileFirstOrDefaultMismatch";
                return false;
            }

            lambdaMethod = il[9].operand as MethodInfo;
            if (lambdaMethod == null) {
                reason = "PileLambdaMissing";
                return false;
            }

            List<CodeInstruction> lambdaIl = ReadOriginalInstructions(lambdaMethod, instructionReader);
            if (lambdaIl == null || lambdaIl.Count != 5
                || !IlGuardHelper.IsLdargIndex(lambdaIl[0], 1)
                || (lambdaIl[1].opcode != OpCodes.Call && lambdaIl[1].opcode != OpCodes.Callvirt)
                || !IlGuardHelper.MethodEquals(lambdaIl[1].operand as MethodInfo, expectedPileCardsGetter)
                || !IlGuardHelper.IsLdargIndex(lambdaIl[2], 0)
                || lambdaIl[3].opcode != OpCodes.Call
                || lambdaIl[4].opcode != OpCodes.Ret) {
                reason = "PileLambdaBodyMismatch";
                return false;
            }

            MethodInfo containsCall = lambdaIl[3].operand as MethodInfo;
            if (containsCall == null || containsCall.DeclaringType != typeof(Enumerable)
                || !string.Equals(containsCall.Name, "Contains", StringComparison.Ordinal)
                || !containsCall.IsGenericMethod) {
                reason = "PileLambdaContainsMismatch";
                return false;
            }

            return true;
        }

        private static bool VerifyPlayerPilesMorphology(
            List<CodeInstruction> il,
            MethodInfo expectedPlayerDeckGetter,
            MethodInfo expectedPlayerCombatStateGetter,
            MethodInfo expectedAllPilesGetter,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 28) {
                reason = "PlayerPilesIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            FieldInfo runPilesField = typeof(Player).GetField("_runPiles", BindingFlags.Instance | BindingFlags.NonPublic);
            if (runPilesField == null) {
                reason = "RunPilesFieldMissing";
                return false;
            }

            bool hasDeck = false;
            bool hasPcs = false;
            bool hasAllPiles = false;
            bool hasConcat = false;
            bool hasRunPilesLoad = false;
            bool hasRunPilesStore = false;

            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (IlGuardHelper.IsFieldAccess(ci, OpCodes.Ldfld, runPilesField)) hasRunPilesLoad = true;
                else if (IlGuardHelper.IsFieldAccess(ci, OpCodes.Stfld, runPilesField)) hasRunPilesStore = true;
                else if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo) {
                    MethodInfo m = (MethodInfo)ci.operand;
                    if (IlGuardHelper.MethodEquals(m, expectedPlayerDeckGetter)) hasDeck = true;
                    else if (IlGuardHelper.MethodEquals(m, expectedPlayerCombatStateGetter)) hasPcs = true;
                    else if (IlGuardHelper.MethodEquals(m, expectedAllPilesGetter)) hasAllPiles = true;
                    else if (m.DeclaringType == typeof(Enumerable) && string.Equals(m.Name, "Concat", StringComparison.Ordinal)) hasConcat = true;
                }
            }

            if (!hasRunPilesLoad || !hasRunPilesStore || !hasDeck || !hasPcs || !hasAllPiles || !hasConcat) {
                reason = "PlayerPilesMorphologyMismatch";
                return false;
            }
            return true;
        }

        private static IEnumerable<CodeInstruction> CardModelPileTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            MethodInfo findPileFast = typeof(CardModelPileFastPathBridge).GetMethod(
                "FindPileFast",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Player), typeof(CardModel) },
                null
            );

            FieldInfo ownerField = typeof(CardModel).GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo playerPiles = ResolveGetter(typeof(Player), "Piles");
            MethodInfo pileCards = ResolveGetter(typeof(CardPile), "Cards");
            MethodInfo unusedLambda;
            string failReason = null;

            if (findPileFast == null
                || ownerField == null
                || !VerifyCardPileGetterMorphology(original, ownerField, playerPiles, pileCards, null, out unusedLambda, out failReason)) {
                string reason = findPileFast == null ? "BridgeMethodMissing" : (failReason ?? "MorphologyChanged");
                if (_inInitialInstall) {
                    _failureReason = reason;
                } else {
                    _installed = false;
                    _failureReason = reason;
                    _statusTag = "Deactivated(" + reason + ")";
                    EmitWarn("[Sts2PerfCompatFix] CardModel.Pile fast path deactivated on re-transpile: " + reason);
                    Diagnostics.EnqueueNote("CARD_MODEL_PILE_FAST_PATH_DEACTIVATED reason=" + reason);
                }
                return original;
            }

            if (_inInitialInstall) {
                _initialApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);

            List<CodeInstruction> rewritten = new List<CodeInstruction>(4);
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
            rewritten.Add(new CodeInstruction(OpCodes.Ldfld, ownerField));
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
            rewritten.Add(new CodeInstruction(OpCodes.Call, findPileFast));
            rewritten.Add(new CodeInstruction(OpCodes.Ret));
            return rewritten;
        }

        public static CardModelPileFastStats GetStatsSnapshot() {
            CardModelPileFastStats st = new CardModelPileFastStats();
            st.Installed = _installed;
            if (_installed || _installAttempted) {
                st.StatusTag = _statusTag;
            } else {
                st.StatusTag = CompatConfig.EnableCardModelPileFastPath ? _statusTag : CompatConfig.CardModelPileDisabledReason;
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
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }
    }
}
