using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using BaseLib.Abstracts;
using BaseLib.Utils;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    internal struct CombatModSubscribersStats {
        public bool FusedInstalled;
        public string FusedStatusTag;
        public long FusedSkipCount;
        public long FusedPassThroughCount;

        public bool CardModInstalled;
        public string CardModStatusTag;
        public long CardModSkipCount;
        public long CardModHitCount;

        public bool SingletonInstalled;
        public string SingletonStatusTag;
        public long SingletonTranspilerApplyCount;
    }

    internal static class CombatModSubscribersBridge {
        private static readonly ConditionalWeakTable<AbstractModel, ReadOnlyCollection<AbstractModel>> SingletonCache =
            new ConditionalWeakTable<AbstractModel, ReadOnlyCollection<AbstractModel>>();

        private static readonly ConditionalWeakTable<AbstractModel, ReadOnlyCollection<AbstractModel>>.CreateValueCallback CreateReadOnlySingletonCallback =
            CreateReadOnlySingleton;

        private static ReadOnlyCollection<AbstractModel> CreateReadOnlySingleton(AbstractModel model) {
            return Array.AsReadOnly(new AbstractModel[] { model });
        }

        /// <summary>
        /// Returns a cached read-only single-element wrapper per CustomSingletonModel instance.
        /// ReadOnlyCollection throws NotSupportedException on mutation via IList&lt;AbstractModel&gt;,
        /// preventing callers from mutating the shared singleton wrapper.
        /// </summary>
        public static IEnumerable<AbstractModel> GetCachedReadOnlySingleton(AbstractModel instance) {
            if (instance == null) return Array.Empty<AbstractModel>();
            return SingletonCache.GetValue(instance, CreateReadOnlySingletonCallback);
        }

        internal static bool HasAnyCardMatching(CombatState combatState, Func<CardModel, bool> predicate) {
            if (combatState == null || predicate == null) return false;
            if (ScanCreatureListForCard(combatState.Allies, predicate)) return true;
            if (ScanCreatureListForCard(combatState.Enemies, predicate)) return true;
            return false;
        }

        private static bool ScanCreatureListForCard(IReadOnlyList<Creature> creatures, Func<CardModel, bool> predicate) {
            if (creatures == null) return false;
            int creatureCount = creatures.Count;
            for (int i = 0; i < creatureCount; i++) {
                Creature creature = creatures[i];
                if (creature == null || !creature.IsPlayer) continue;
                Player player = creature.Player;
                if (player == null) continue;
                PlayerCombatState pcs = player.PlayerCombatState;
                if (pcs == null) continue;
                IReadOnlyList<CardPile> piles = pcs.AllPiles;
                if (piles == null) continue;
                int pileCount = piles.Count;
                for (int p = 0; p < pileCount; p++) {
                    CardPile pile = piles[p];
                    if (pile == null) continue;
                    IReadOnlyList<CardModel> cards = pile.Cards;
                    if (cards == null) continue;
                    int cardCount = cards.Count;
                    for (int c = 0; c < cardCount; c++) {
                        CardModel card = cards[c];
                        if (card != null && predicate(card)) {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Scans combat piles in CombatState.Players order (Allies then Enemies, IsPlayer)
        /// using read-only ConditionalWeakTable.TryGetValue on BaseLib's modifier storage so cards
        /// without modifiers never allocate or materialize an empty List&lt;CardModifier&gt; entry.
        /// Runs only on the game's combat thread; does not alter Add/Remove/Clone/Save APIs.
        /// </summary>
        internal static IEnumerable<AbstractModel> CollectCardModifiersReadOnly(
            CombatState combatState,
            ConditionalWeakTable<CardModel, List<CardModifier>> table
        ) {
            if (combatState == null || table == null) return Array.Empty<AbstractModel>();

            List<AbstractModel> results = null;
            CollectCardModifiersFromCreatures(combatState.Allies, table, ref results);
            CollectCardModifiersFromCreatures(combatState.Enemies, table, ref results);
            return results != null ? (IEnumerable<AbstractModel>)results : (IEnumerable<AbstractModel>)Array.Empty<AbstractModel>();
        }

        private static void CollectCardModifiersFromCreatures(
            IReadOnlyList<Creature> creatures,
            ConditionalWeakTable<CardModel, List<CardModifier>> table,
            ref List<AbstractModel> results
        ) {
            if (creatures == null) return;
            int creatureCount = creatures.Count;
            for (int i = 0; i < creatureCount; i++) {
                Creature creature = creatures[i];
                if (creature == null || !creature.IsPlayer) continue;
                Player player = creature.Player;
                if (player == null) continue;
                PlayerCombatState pcs = player.PlayerCombatState;
                if (pcs == null) continue;
                IReadOnlyList<CardPile> piles = pcs.AllPiles;
                if (piles == null) continue;
                int pileCount = piles.Count;
                for (int p = 0; p < pileCount; p++) {
                    CardPile pile = piles[p];
                    if (pile == null) continue;
                    IReadOnlyList<CardModel> cards = pile.Cards;
                    if (cards == null) continue;
                    int cardCount = cards.Count;
                    for (int c = 0; c < cardCount; c++) {
                        CardModel card = cards[c];
                        if (card == null) continue;
                        List<CardModifier> mods;
                        if (table.TryGetValue(card, out mods) && mods != null && mods.Count > 0) {
                            if (results == null) {
                                results = new List<AbstractModel>(4);
                            }
                            int modCount = mods.Count;
                            for (int m = 0; m < modCount; m++) {
                                CardModifier mod = mods[m];
                                if (mod != null) {
                                    results.Add(mod);
                                }
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Coordinates three strict, fail-closed combat subscriber optimizations under
    /// EnableCombatModSubscribersFastPath:
    /// - C3a: GensokyoSpire FusedCard.CollectChildEnchantments (0-FusedCard fast-skip; lazy yield preserved when present)
    /// - C3b: BaseLib CardModifier (read-only ConditionalWeakTable.TryGetValue scan; skips empty-list materialization)
    /// - C3c: BaseLib CustomSingletonModel.CombatSubModels / RunSubModels (per-instance cached ReadOnlyCollection)
    /// </summary>
    internal static class CombatModSubscribersAdapter {
        private static readonly object LifecycleSync = new object();

        private static Assembly _gensokyoAsm;
        private static bool _fusedAttempted;
        private static bool _fusedInstalled;
        private static string _fusedStatusTag = "NotInstalled";
        private static Type _fusedCardType;
        private static Func<CardModel, bool> _isFusedCardPredicate;
        private static CombatHookSubscriptionDelegate _originalFusedDelegate;
        private static long _fusedSkipCount;
        private static long _fusedPassThroughCount;

        private static bool _cardModAttempted;
        private static bool _cardModInstalled;
        private static string _cardModStatusTag = "NotInstalled";
        private static ConditionalWeakTable<CardModel, List<CardModifier>> _cardModTable;
        private static CombatHookSubscriptionDelegate _originalCardModDelegate;
        private static long _cardModSkipCount;
        private static long _cardModHitCount;

        private static bool _singletonAttempted;
        private static bool _singletonInstalled;
        private static bool _singletonInInitialInstall;
        private static string _singletonStatusTag = "NotInstalled";
        private static string _singletonFailureReason;
        private static long _singletonTranspilerApplyCount;
        private static int _singletonInitialApplyCount;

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

        public static void TryInstallBaseLib(PatchRegistry registry) {
            if (!CompatConfig.EnableCombatModSubscribersFastPath || registry == null) return;
            TryInstallCustomSingletonModel(registry, null, null, GodotInfoLog, GodotWarnLog);
            TryInstallCardModifierSubscriber(null, null, null, GodotInfoLog, GodotWarnLog);
        }

        public static void ArmGensokyoSpire(Assembly gensokyoAsm) {
            if (gensokyoAsm == null) return;
            lock (LifecycleSync) {
                if (_gensokyoAsm == null) {
                    _gensokyoAsm = gensokyoAsm;
                }
            }
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableCombatModSubscribersFastPath || registry == null) return false;
            if (_cardModAttempted && (_fusedAttempted || Volatile.Read(ref _gensokyoAsm) == null)) return false;
            bool changed = false;
            Action<string> infoLog = Volatile.Read(ref _infoLog);
            Action<string> warnLog = Volatile.Read(ref _warnLog);

            if (!_cardModAttempted && FindCombatSubscriberEntry("BaseLibCardModifiers", null) != null) {
                TryInstallCardModifierSubscriber(null, null, null, infoLog, warnLog);
                changed = true;
            }

            Assembly gsAsm;
            lock (LifecycleSync) {
                gsAsm = _gensokyoAsm;
            }
            if (gsAsm != null && !_fusedAttempted) {
                TryInstallFusedCardSubscriber(gsAsm, null, null, null, infoLog, warnLog);
                changed = true;
            }

            return changed;
        }

        internal static bool HasUnsafeCombatStatePatches(
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, Patches> patchInfoReader,
            out string reason
        ) {
            bool unusedRetained;
            return HasUnsafeCombatStatePatches(externalPatchChecker, patchInfoReader, out unusedRetained, out reason);
        }

        internal static bool HasUnsafeCombatStatePatches(
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, Patches> patchInfoReader,
            out bool hasExtRetained,
            out string reason
        ) {
            hasExtRetained = false;
            reason = null;
            if (externalPatchChecker == null || patchInfoReader == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            // Guard bypassed / critical state getters fail-closed.
            MethodBase[] guardedGetters = new MethodBase[] {
                ResolveGetter(typeof(CombatState), "Allies"),
                ResolveGetter(typeof(CombatState), "Enemies"),
                ResolveGetter(typeof(CombatState), "PlayerCreatures"),
                ResolveGetter(typeof(CombatState), "Creatures"),
                ResolveGetter(typeof(ICombatState), "Players"),
                ResolveGetter(typeof(ICombatState), "Allies"),
                ResolveGetter(typeof(ICombatState), "Enemies")
            };
            string[] guardedNames = new string[] {
                "CombatState.Allies",
                "CombatState.Enemies",
                "CombatState.PlayerCreatures",
                "CombatState.Creatures",
                "ICombatState.Players",
                "ICombatState.Allies",
                "ICombatState.Enemies"
            };

            for (int i = 0; i < guardedGetters.Length; i++) {
                if (guardedGetters[i] == null) {
                    reason = "TargetMissing:" + guardedNames[i];
                    return true;
                }
                if (externalPatchChecker(guardedGetters[i])) {
                    reason = "ExternalPatch:" + guardedNames[i];
                    return true;
                }
            }

            // Retained getters invoked directly in vanilla order (Creature.IsPlayer, Creature.Player,
            // Player.PlayerCombatState, PlayerCombatState.AllPiles) must exist; external patches on them
            // still execute normally on every scan so they are tracked rather than rejected.
            MethodBase[] retainedGetters = new MethodBase[] {
                ResolveGetter(typeof(Creature), "IsPlayer"),
                ResolveGetter(typeof(Creature), "Player"),
                ResolveGetter(typeof(Player), "PlayerCombatState"),
                ResolveGetter(typeof(PlayerCombatState), "AllPiles")
            };
            string[] retainedNames = new string[] {
                "Creature.IsPlayer",
                "Creature.Player",
                "Player.PlayerCombatState",
                "PlayerCombatState.AllPiles"
            };

            for (int i = 0; i < retainedGetters.Length; i++) {
                if (retainedGetters[i] == null) {
                    reason = "TargetMissing:" + retainedNames[i];
                    return true;
                }
                if (externalPatchChecker(retainedGetters[i])) {
                    hasExtRetained = true;
                }
            }

            MethodInfo csPlayers = ResolveGetter(typeof(CombatState), "Players");
            if (csPlayers == null) {
                reason = "TargetMissing:CombatState.Players";
                return true;
            }
            try {
                Patches info = patchInfoReader(csPlayers);
                if (info != null) {
                    if ((info.Prefixes != null && info.Prefixes.Count > 0)
                        || (info.Postfixes != null && info.Postfixes.Count > 0)
                        || (info.Finalizers != null && info.Finalizers.Count > 0)
                        || (info.InnerPrefixes != null && info.InnerPrefixes.Count > 0)
                        || (info.InnerPostfixes != null && info.InnerPostfixes.Count > 0)) {
                        reason = "ExternalPatch:CombatState.Players";
                        return true;
                    }
                    if (info.Owners != null) {
                        for (int i = 0; i < info.Owners.Count; i++) {
                            if (!string.Equals(info.Owners[i], "local.sts2.perfcompatfix", StringComparison.Ordinal)) {
                                reason = "ExternalPatchOwner:CombatState.Players:" + info.Owners[i];
                                return true;
                            }
                        }
                    }
                }
            } catch (Exception ex) {
                reason = "PatchInspectException:CombatState.Players:" + ex.GetType().Name;
                return true;
            }

            return false;
        }

        internal static void TryInstallFusedCardSubscriber(
            Assembly gensokyoAsm,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, Patches> patchInfoReader,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableCombatModSubscribersFastPath || gensokyoAsm == null) return;
            if (_fusedAttempted) return;
            _fusedAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            Func<MethodBase, Patches> infoReader = patchInfoReader != null
                ? patchInfoReader
                : ReadHarmonyPatchInfoSafe;

            bool hasExtRetained;
            string unsafeReason;
            if (HasUnsafeCombatStatePatches(checker, infoReader, out hasExtRetained, out unsafeReason)) {
                _fusedStatusTag = "Skipped(" + unsafeReason + ")";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (" + unsafeReason + "); original kept.");
                return;
            }

            Type fusedType = gensokyoAsm.GetType("GensokyoSpire.Cards.FusedCard", false);
            if (fusedType == null || !typeof(CardModel).IsAssignableFrom(fusedType)) {
                _fusedStatusTag = "Unsupported(FusedCardTypeMissing)";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (FusedCardTypeMissing).");
                return;
            }

            MethodInfo expectedTarget = fusedType.GetMethod("CollectChildEnchantments", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            if (expectedTarget == null) {
                _fusedStatusTag = "Unsupported(CollectChildEnchantmentsMissing)";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (CollectChildEnchantmentsMissing).");
                return;
            }

            if (checker(expectedTarget)) {
                _fusedStatusTag = "Skipped(ExternalPatch:CollectChildEnchantments)";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (ExternalPatch:CollectChildEnchantments).");
                return;
            }

            string morphReason;
            MethodInfo moveNext;
            if (!VerifyFusedCardCollectChildMorphology(expectedTarget, fusedType, instructionReader, out moveNext, out morphReason)) {
                _fusedStatusTag = "Unsupported(" + morphReason + ")";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (" + morphReason + ").");
                return;
            }
            if (moveNext != null && checker(moveNext)) {
                _fusedStatusTag = "Skipped(ExternalPatch:CollectChildEnchantments.MoveNext)";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (ExternalPatch:CollectChildEnchantments.MoveNext).");
                return;
            }

            object subscriberEntry = FindCombatSubscriberEntry("GensokyoSpire.FusedCardChildren", null);
            if (subscriberEntry == null) {
                _fusedStatusTag = "Unsupported(SubscriberEntryMissing)";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (SubscriberEntryMissing).");
                return;
            }

            FieldInfo delField = subscriberEntry.GetType().GetField("del", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (delField == null) {
                _fusedStatusTag = "Unsupported(SubscriberDelFieldMissing)";
                return;
            }

            CombatHookSubscriptionDelegate origDel = delField.GetValue(subscriberEntry) as CombatHookSubscriptionDelegate;
            if (origDel == null || !IlGuardHelper.MethodEquals(origDel.Method, expectedTarget)) {
                _fusedStatusTag = "Skipped(SubscriberDelegateChanged)";
                EmitWarn("[Sts2PerfCompatFix] FusedCard combat subscriber fast path skipped (SubscriberDelegateChanged).");
                return;
            }

            _fusedCardType = fusedType;
            _isFusedCardPredicate = IsFusedCardType;
            _originalFusedDelegate = origDel;
            delField.SetValue(subscriberEntry, new CombatHookSubscriptionDelegate(FusedCardChildrenFastFilter));
            _fusedInstalled = true;
            _fusedStatusTag = hasExtRetained ? "Active(FastScan+ExtRetained)" : "Active(ZeroFusedFastSkip)";
            EmitInfo("[Sts2PerfCompatFix] FusedCard combat subscriber fast-skip installed (original collector retained on match, extRetained=" + hasExtRetained + ").");
        }

        private static bool IsFusedCardType(CardModel card) {
            Type fusedType = _fusedCardType;
            return card != null && fusedType != null && fusedType.IsInstanceOfType(card);
        }

        private static IEnumerable<AbstractModel> FusedCardChildrenFastFilter(CombatState combatState) {
            CombatHookSubscriptionDelegate orig = _originalFusedDelegate;
            if (combatState != null && CombatModSubscribersBridge.HasAnyCardMatching(combatState, _isFusedCardPredicate)) {
                Interlocked.Increment(ref _fusedPassThroughCount);
                return orig != null ? orig(combatState) : Array.Empty<AbstractModel>();
            }
            Interlocked.Increment(ref _fusedSkipCount);
            return Array.Empty<AbstractModel>();
        }

        internal static void TryInstallCardModifierSubscriber(
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, Patches> patchInfoReader,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableCombatModSubscribersFastPath) return;
            if (_cardModAttempted) return;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            object subscriberEntry = FindCombatSubscriberEntry("BaseLibCardModifiers", null);
            if (subscriberEntry == null) {
                return;
            }
            _cardModAttempted = true;

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            Func<MethodBase, Patches> infoReader = patchInfoReader != null
                ? patchInfoReader
                : ReadHarmonyPatchInfoSafe;

            bool hasExtRetained;
            string unsafeReason;
            if (HasUnsafeCombatStatePatches(checker, infoReader, out hasExtRetained, out unsafeReason)) {
                _cardModStatusTag = "Skipped(" + unsafeReason + ")";
                EmitWarn("[Sts2PerfCompatFix] BaseLibCardModifiers fast path skipped (" + unsafeReason + "); original kept.");
                return;
            }

            FieldInfo delField = subscriberEntry.GetType().GetField("del", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (delField == null) {
                _cardModStatusTag = "Unsupported(SubscriberDelFieldMissing)";
                return;
            }
            CombatHookSubscriptionDelegate origDel = delField.GetValue(subscriberEntry) as CombatHookSubscriptionDelegate;
            if (origDel == null || origDel.Method == null) {
                _cardModStatusTag = "Unsupported(SubscriberDelegateMissing)";
                return;
            }

            MethodInfo directModifiers = typeof(CardModifier).GetMethod(
                "DirectModifiers",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new Type[] { typeof(CardModel) },
                null
            );
            Type spireFieldType = typeof(NotNullSpireField<CardModel, List<CardModifier>>);
            MethodInfo spireFieldGet = spireFieldType.GetMethod(
                "Get",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                null,
                new Type[] { typeof(CardModel) },
                null
            );
            PropertyInfo spireItemProp = spireFieldType.GetProperty("Item", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo spireFieldIndexerGet = spireItemProp != null ? spireItemProp.GetGetMethod(true) : null;

            if (directModifiers == null || spireFieldGet == null || spireFieldIndexerGet == null) {
                _cardModStatusTag = "Unsupported(CardModifierMethodsMissing)";
                return;
            }

            // GPT Q3 guard: reject if DirectModifiers, NotNullSpireField.Get/Item, or the subscriber callback itself has external patches.
            if (checker(directModifiers)) {
                _cardModStatusTag = "Skipped(ExternalPatch:CardModifier.DirectModifiers)";
                EmitWarn("[Sts2PerfCompatFix] BaseLibCardModifiers fast path skipped (" + _cardModStatusTag + ").");
                return;
            }
            if (checker(spireFieldGet)) {
                _cardModStatusTag = "Skipped(ExternalPatch:NotNullSpireField.Get)";
                EmitWarn("[Sts2PerfCompatFix] BaseLibCardModifiers fast path skipped (" + _cardModStatusTag + ").");
                return;
            }
            if (checker(spireFieldIndexerGet)) {
                _cardModStatusTag = "Skipped(ExternalPatch:NotNullSpireField.get_Item)";
                EmitWarn("[Sts2PerfCompatFix] BaseLibCardModifiers fast path skipped (" + _cardModStatusTag + ").");
                return;
            }
            if (checker(origDel.Method)) {
                _cardModStatusTag = "Skipped(ExternalPatch:BaseLibCardModifiers.Delegate)";
                EmitWarn("[Sts2PerfCompatFix] BaseLibCardModifiers fast path skipped (" + _cardModStatusTag + ").");
                return;
            }

            FieldInfo modifiersField = typeof(CardModifier).GetField("_modifiers", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            if (modifiersField == null || modifiersField.FieldType != spireFieldType) {
                _cardModStatusTag = "Unsupported(CardModifierModifiersFieldMissing)";
                return;
            }
            FieldInfo tableField = spireFieldType.GetField("_table", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (tableField == null || tableField.FieldType != typeof(ConditionalWeakTable<CardModel, List<CardModifier>>)) {
                _cardModStatusTag = "Unsupported(NotNullSpireFieldTableMissing)";
                return;
            }

            string morphReason;
            if (!VerifyCardModifierSubscriberMorphology(origDel.Method, directModifiers, instructionReader, out morphReason)
                || !VerifyNotNullSpireFieldGetMorphology(spireFieldGet, tableField, instructionReader, out morphReason)) {
                _cardModStatusTag = "Unsupported(" + morphReason + ")";
                EmitWarn("[Sts2PerfCompatFix] BaseLibCardModifiers fast path skipped (" + morphReason + ").");
                return;
            }

            NotNullSpireField<CardModel, List<CardModifier>> modifiersObj = modifiersField.GetValue(null) as NotNullSpireField<CardModel, List<CardModifier>>;
            ConditionalWeakTable<CardModel, List<CardModifier>> table = modifiersObj != null
                ? tableField.GetValue(modifiersObj) as ConditionalWeakTable<CardModel, List<CardModifier>>
                : null;
            if (table == null) {
                _cardModStatusTag = "Unsupported(CardModifierTableNull)";
                return;
            }

            _cardModTable = table;
            _originalCardModDelegate = origDel;
            delField.SetValue(subscriberEntry, new CombatHookSubscriptionDelegate(CollectCardModifiersFast));
            _cardModInstalled = true;
            _cardModStatusTag = hasExtRetained ? "Active(ReadOnlyTable+ExtRetained)" : "Active(TryGetValueReadOnly)";
            EmitInfo("[Sts2PerfCompatFix] BaseLibCardModifiers read-only TryGetValue fast path installed (extRetained=" + hasExtRetained + ").");
        }

        private static IEnumerable<AbstractModel> CollectCardModifiersFast(CombatState combatState) {
            IEnumerable<AbstractModel> result = CombatModSubscribersBridge.CollectCardModifiersReadOnly(combatState, _cardModTable);
            if (result is AbstractModel[]) {
                Interlocked.Increment(ref _cardModSkipCount);
            } else {
                Interlocked.Increment(ref _cardModHitCount);
            }
            return result;
        }

        internal static void TryInstallCustomSingletonModel(
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableCombatModSubscribersFastPath || registry == null) return;

            string adapterKey = "CustomSingletonReadOnlyCache:" + PatchRegistry.BuildModuleKey("BaseLib", typeof(CustomSingletonModel).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _singletonAttempted) return;
            _singletonAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;

            MethodInfo combatSubModels = typeof(CustomSingletonModel).GetMethod(
                "CombatSubModels",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new Type[] { typeof(CombatState) },
                null
            );
            MethodInfo runSubModels = typeof(CustomSingletonModel).GetMethod(
                "RunSubModels",
                BindingFlags.Instance | BindingFlags.NonPublic,
                null,
                new Type[] { typeof(RunState) },
                null
            );

            if (combatSubModels == null || runSubModels == null) {
                _singletonStatusTag = "Unsupported(TargetMissing)";
                _singletonFailureReason = "TargetMissing";
                registry.Record(adapterKey, "CustomSingletonModel", HookInstallStatus.Unsupported, _singletonFailureReason);
                return;
            }

            if (checker(combatSubModels) || checker(runSubModels)) {
                _singletonStatusTag = "Skipped(ExternalPatch:CustomSingletonModel)";
                _singletonFailureReason = "ExternalPatch:CustomSingletonModel";
                registry.Record(adapterKey, "CustomSingletonModel", HookInstallStatus.Unsupported, _singletonFailureReason);
                EmitWarn("[Sts2PerfCompatFix] CustomSingletonModel cache skipped (" + _singletonFailureReason + ").");
                return;
            }

            string morphReason;
            if (!VerifySingletonSubModelsMorphology(ReadOriginalInstructions(combatSubModels, instructionReader), out morphReason)
                || !VerifySingletonSubModelsMorphology(ReadOriginalInstructions(runSubModels, instructionReader), out morphReason)) {
                _singletonStatusTag = "Unsupported(" + morphReason + ")";
                _singletonFailureReason = morphReason;
                registry.Record(adapterKey, "CustomSingletonModel", HookInstallStatus.Unsupported, morphReason);
                EmitWarn("[Sts2PerfCompatFix] CustomSingletonModel cache skipped (" + morphReason + ").");
                return;
            }

            MethodInfo transpiler = typeof(CombatModSubscribersAdapter).GetMethod(
                "CustomSingletonSubModelsTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _singletonStatusTag = "Failed(TranspilerMissing)";
                _singletonFailureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "CustomSingletonModel", HookInstallStatus.Failed, _singletonFailureReason);
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _singletonFailureReason = null;
                    _singletonInitialApplyCount = 0;
                    _singletonInInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "CustomSingletonModel.CombatSubModels", combatSubModels, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_singletonFailureReason)) _singletonFailureReason = "CombatSubModelsPatchFailed";
                        return AdapterInstallResult.Failed;
                    }
                    if (!registry.TryTranspile(adapterKey, "CustomSingletonModel.RunSubModels", runSubModels, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_singletonFailureReason)) _singletonFailureReason = "RunSubModelsPatchFailed";
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_singletonFailureReason) || _singletonInitialApplyCount != 2) {
                        if (string.IsNullOrEmpty(_singletonFailureReason)) {
                            _singletonFailureReason = "TranspilerDidNotApplyCleanly(count=" + _singletonInitialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "CustomSingletonModel", HookInstallStatus.Unsupported, _singletonFailureReason);
                        return AdapterInstallResult.Failed;
                    }

                    _singletonInstalled = true;
                    _singletonStatusTag = "Active(ReadOnlyCached)";
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _singletonInInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] CustomSingletonModel ReadOnlyCollection cache installed.");
            } else {
                if (!_singletonStatusTag.StartsWith("Unsupported(") && !_singletonStatusTag.StartsWith("Skipped(")) {
                    _singletonStatusTag = "Failed(" + (_singletonFailureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] CustomSingletonModel cache failed (" + (_singletonFailureReason ?? "InstallFailed") + ").");
            }
        }

        private static IEnumerable<CodeInstruction> CustomSingletonSubModelsTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            MethodInfo bridgeMethod = typeof(CombatModSubscribersBridge).GetMethod(
                "GetCachedReadOnlySingleton",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(AbstractModel) },
                null
            );

            string failReason = null;
            if (bridgeMethod == null || !VerifySingletonSubModelsMorphology(original, out failReason)) {
                string reason = bridgeMethod == null ? "BridgeMethodMissing" : failReason;
                if (_singletonInInitialInstall) {
                    _singletonFailureReason = reason;
                } else {
                    _singletonInstalled = false;
                    _singletonFailureReason = reason;
                    _singletonStatusTag = "Deactivated(" + reason + ")";
                    EmitWarn("[Sts2PerfCompatFix] CustomSingletonModel cache deactivated on re-transpile: " + reason);
                }
                return original;
            }

            if (_singletonInInitialInstall) {
                _singletonInitialApplyCount++;
            }
            Interlocked.Increment(ref _singletonTranspilerApplyCount);

            List<CodeInstruction> rewritten = new List<CodeInstruction>(3);
            rewritten.Add(new CodeInstruction(OpCodes.Ldarg_0));
            rewritten.Add(new CodeInstruction(OpCodes.Call, bridgeMethod));
            rewritten.Add(new CodeInstruction(OpCodes.Ret));
            return rewritten;
        }

        internal static bool VerifySingletonSubModelsMorphology(List<CodeInstruction> il, out string reason) {
            reason = null;
            if (il == null || il.Count != 3) {
                reason = "SingletonIlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }
            ConstructorInfo ctor = il[1].opcode == OpCodes.Newobj ? il[1].operand as ConstructorInfo : null;
            if (il[0].opcode != OpCodes.Ldarg_0
                || ctor == null
                || ctor.DeclaringType == null
                || ctor.DeclaringType.Name.IndexOf("ReadOnlySingleElementList", StringComparison.Ordinal) < 0
                || il[2].opcode != OpCodes.Ret) {
                reason = "SingletonMorphologyMismatch";
                return false;
            }
            return true;
        }

        // No side effects or unrelated sources may be bypassed on an empty scan.
        private static bool VerifyFusedListBody(List<CodeInstruction> body, Type fused,
            MethodInfo players, MethodInfo piles, MethodInfo cards, MethodInfo enchantment) {
            var ctor = typeof(List<AbstractModel>).GetConstructor(Type.EmptyTypes);
            var add = typeof(List<AbstractModel>).GetMethod("Add", new Type[] { typeof(AbstractModel) });
            var state = ResolveGetter(typeof(Player), "PlayerCombatState");
            int lists = 0, adds = 0;
            bool seenFused = false;
            foreach (CodeInstruction ci in body) {
                if (ci.opcode == OpCodes.Newobj) {
                    if (!object.Equals(ci.operand, ctor)) return false;
                    lists++;
                } else if (ci.opcode == OpCodes.Isinst && object.Equals(ci.operand, fused)) {
                    seenFused = true;
                } else if (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) {
                    MethodInfo m = ci.operand as MethodInfo;
                    if (m == null) return false;
                    if (IlGuardHelper.MethodEquals(m, add)) {
                        if (!seenFused) return false;
                        adds++;
                        continue;
                    }
                    if (IlGuardHelper.MethodEquals(m, players) || IlGuardHelper.MethodEquals(m, state) ||
                        IlGuardHelper.MethodEquals(m, piles) || IlGuardHelper.MethodEquals(m, cards) ||
                        IlGuardHelper.MethodEquals(m, enchantment)) continue;
                    Type owner = m.DeclaringType;
                    if (owner == typeof(IDisposable) || owner == typeof(System.Collections.IEnumerator) ||
                        owner == typeof(List<CardModel>.Enumerator) ||
                        (owner == typeof(List<CardModel>) && m.Name == "GetEnumerator")) continue;
                    if (owner != null && owner.IsGenericType && (owner.GetGenericTypeDefinition() == typeof(IEnumerable<>) ||
                        owner.GetGenericTypeDefinition() == typeof(IEnumerator<>))) continue;
                    return false;
                } else if (ci.opcode == OpCodes.Stfld || ci.opcode == OpCodes.Stsfld ||
                    ci.opcode == OpCodes.Calli || ci.opcode == OpCodes.Newarr) return false;
            }
            return lists == 1 && adds == 1;
        }

        internal static bool VerifyFusedCardCollectChildMorphology(
            MethodInfo method,
            Type fusedCardType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out MethodInfo moveNextMethod,
            out string reason
        ) {
            moveNextMethod = null;
            reason = null;
            IteratorStateMachineAttribute attr = Attribute.GetCustomAttribute(method, typeof(IteratorStateMachineAttribute), false) as IteratorStateMachineAttribute;
            // Older releases yield each enchantment. Newer releases build a
            // concrete list in the subscriber. Inspect the actual body in each case.
            if (attr != null) {
                if (attr.StateMachineType != null)
                    moveNextMethod = attr.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (moveNextMethod == null) {
                    reason = "FusedMoveNextMissing";
                    return false;
                }
            }

            List<CodeInstruction> il = ReadOriginalInstructions(moveNextMethod ?? method, instructionReader);
            if (il == null || il.Count < 30) {
                reason = "FusedMoveNextTooSmall";
                return false;
            }

            MethodInfo csPlayers = ResolveGetter(typeof(CombatState), "Players");
            MethodInfo pcsAllPiles = ResolveGetter(typeof(PlayerCombatState), "AllPiles");
            MethodInfo pileCards = ResolveGetter(typeof(CardPile), "Cards");
            MethodInfo cardEnchantment = ResolveGetter(typeof(CardModel), "Enchantment");
            FieldInfo sourceCardsField = fusedCardType.GetField("_sourceCards", BindingFlags.Instance | BindingFlags.NonPublic);
            if (csPlayers == null || pcsAllPiles == null || pileCards == null || cardEnchantment == null || sourceCardsField == null) {
                reason = "FusedTargetsMissing";
                return false;
            }

            bool hasPlayers = false;
            bool hasAllPiles = false;
            bool hasCards = false;
            bool eager = moveNextMethod == null;
            if (eager && !VerifyFusedListBody(il, fusedCardType, csPlayers, pcsAllPiles, pileCards, cardEnchantment)) {
                reason = "FusedListMorphologyMismatch";
                return false;
            }
            bool hasIsInstFused = false;
            bool hasSourceCards = false;
            bool hasEnchantment = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci.opcode == OpCodes.Isinst && object.Equals(ci.operand as Type, fusedCardType)) hasIsInstFused = true;
                else if (IlGuardHelper.IsFieldAccess(ci, OpCodes.Ldfld, sourceCardsField)) hasSourceCards = true;
                else if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo) {
                    MethodInfo m = (MethodInfo)ci.operand;
                    if (IlGuardHelper.MethodEquals(m, csPlayers)) hasPlayers = true;
                    else if (IlGuardHelper.MethodEquals(m, pcsAllPiles)) hasAllPiles = true;
                    else if (IlGuardHelper.MethodEquals(m, pileCards)) hasCards = true;
                    else if (IlGuardHelper.MethodEquals(m, cardEnchantment)) hasEnchantment = true;
                }
            }

            if (!hasPlayers || !hasAllPiles || !hasCards || !hasIsInstFused || !hasSourceCards || !hasEnchantment) {
                reason = "FusedMoveNextMorphologyMismatch";
                return false;
            }
            return true;
        }

        internal static bool VerifyCardModifierSubscriberMorphology(
            MethodInfo delMethod,
            MethodInfo expectedDirectModifiers,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            List<CodeInstruction> il = ReadOriginalInstructions(delMethod, instructionReader);
            if (il == null || il.Count < 20) {
                reason = "CardModDelIlTooSmall";
                return false;
            }

            MethodInfo csPlayers = ResolveGetter(typeof(CombatState), "Players");
            MethodInfo pileCards = ResolveGetter(typeof(CardPile), "Cards");
            bool hasPlayers = false;
            bool hasCards = false;
            bool hasDirectMods = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo) {
                    MethodInfo m = (MethodInfo)ci.operand;
                    if (IlGuardHelper.MethodEquals(m, csPlayers)) hasPlayers = true;
                    else if (IlGuardHelper.MethodEquals(m, pileCards)) hasCards = true;
                    else if (IlGuardHelper.MethodEquals(m, expectedDirectModifiers)) hasDirectMods = true;
                }
            }
            if (!hasPlayers || !hasCards || !hasDirectMods) {
                reason = "CardModDelMorphologyMismatch";
                return false;
            }
            return true;
        }

        internal static bool VerifyNotNullSpireFieldGetMorphology(
            MethodInfo getMethod,
            FieldInfo expectedTableField,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            List<CodeInstruction> il = ReadOriginalInstructions(getMethod, instructionReader);
            if (il == null || il.Count < 15) {
                reason = "SpireFieldGetIlTooSmall";
                return false;
            }

            int tableLoads = 0;
            bool hasTryGet = false;
            bool hasAdd = false;
            bool hasAddCloned = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (IlGuardHelper.IsFieldAccess(ci, OpCodes.Ldfld, expectedTableField)) tableLoads++;
                else if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo) {
                    MethodInfo m = (MethodInfo)ci.operand;
                    if (m.DeclaringType == typeof(ConditionalWeakTable<CardModel, List<CardModifier>>)) {
                        if (string.Equals(m.Name, "TryGetValue", StringComparison.Ordinal)) hasTryGet = true;
                        else if (string.Equals(m.Name, "Add", StringComparison.Ordinal)) hasAdd = true;
                    } else if (m.DeclaringType != null && m.DeclaringType.Name.IndexOf("ICloneableField", StringComparison.Ordinal) >= 0
                               && string.Equals(m.Name, "AddClonedField", StringComparison.Ordinal)) {
                        hasAddCloned = true;
                    }
                }
            }

            if (tableLoads < 2 || !hasTryGet || !hasAdd || !hasAddCloned) {
                reason = "SpireFieldGetMorphologyMismatch";
                return false;
            }
            return true;
        }

        internal static object FindCombatSubscriberEntry(string id, System.Collections.IList overrideList) {
            if (string.IsNullOrEmpty(id)) return null;
            System.Collections.IList list = overrideList;
            if (list == null) {
                FieldInfo field = typeof(ModHelper).GetField("_combatHookSubscribers", BindingFlags.Static | BindingFlags.NonPublic);
                if (field == null) return null;
                list = field.GetValue(null) as System.Collections.IList;
            }
            if (list == null) return null;

            for (int i = 0; i < list.Count; i++) {
                object entry = list[i];
                if (entry == null) continue;
                FieldInfo idField = entry.GetType().GetField("id", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (idField == null) continue;
                string entryId = idField.GetValue(entry) as string;
                if (string.Equals(entryId, id, StringComparison.Ordinal)) {
                    return entry;
                }
            }
            return null;
        }

        private static MethodInfo ResolveGetter(Type type, string propertyName) {
            if (type == null || string.IsNullOrEmpty(propertyName)) return null;
            PropertyInfo prop = type.GetProperty(propertyName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            return prop != null ? prop.GetGetMethod(true) : null;
        }

        private static Patches ReadHarmonyPatchInfoSafe(MethodBase method) {
            if (method == null) return null;
            return Harmony.GetPatchInfo(method);
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        public static CombatModSubscribersStats GetStatsSnapshot() {
            CombatModSubscribersStats st = new CombatModSubscribersStats();
            bool en = CompatConfig.EnableCombatModSubscribersFastPath;
            string disabledReason = CompatConfig.CombatModSubscribersDisabledReason;
            st.FusedInstalled = _fusedInstalled;
            st.FusedStatusTag = (_fusedInstalled || _fusedAttempted || en) ? _fusedStatusTag : disabledReason;
            st.FusedSkipCount = Interlocked.Read(ref _fusedSkipCount);
            st.FusedPassThroughCount = Interlocked.Read(ref _fusedPassThroughCount);

            st.CardModInstalled = _cardModInstalled;
            st.CardModStatusTag = (_cardModInstalled || _cardModAttempted || en) ? _cardModStatusTag : disabledReason;
            st.CardModSkipCount = Interlocked.Read(ref _cardModSkipCount);
            st.CardModHitCount = Interlocked.Read(ref _cardModHitCount);

            st.SingletonInstalled = _singletonInstalled;
            st.SingletonStatusTag = (_singletonInstalled || _singletonAttempted || en) ? _singletonStatusTag : disabledReason;
            st.SingletonTranspilerApplyCount = Interlocked.Read(ref _singletonTranspilerApplyCount);
            return st;
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                if (_fusedInstalled && _originalFusedDelegate != null) {
                    object entry = FindCombatSubscriberEntry("GensokyoSpire.FusedCardChildren", null);
                    if (entry != null) {
                        FieldInfo delField = entry.GetType().GetField("del", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (delField != null) delField.SetValue(entry, _originalFusedDelegate);
                    }
                }
                if (_cardModInstalled && _originalCardModDelegate != null) {
                    object entry = FindCombatSubscriberEntry("BaseLibCardModifiers", null);
                    if (entry != null) {
                        FieldInfo delField = entry.GetType().GetField("del", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (delField != null) delField.SetValue(entry, _originalCardModDelegate);
                    }
                }

                _gensokyoAsm = null;
                _fusedAttempted = false;
                _fusedInstalled = false;
                _fusedStatusTag = "NotInstalled";
                _fusedCardType = null;
                _isFusedCardPredicate = null;
                _originalFusedDelegate = null;
                Interlocked.Exchange(ref _fusedSkipCount, 0L);
                Interlocked.Exchange(ref _fusedPassThroughCount, 0L);

                _cardModAttempted = false;
                _cardModInstalled = false;
                _cardModStatusTag = "NotInstalled";
                _cardModTable = null;
                _originalCardModDelegate = null;
                Interlocked.Exchange(ref _cardModSkipCount, 0L);
                Interlocked.Exchange(ref _cardModHitCount, 0L);

                _singletonAttempted = false;
                _singletonInstalled = false;
                _singletonInInitialInstall = false;
                _singletonStatusTag = "NotInstalled";
                _singletonFailureReason = null;
                _singletonInitialApplyCount = 0;
                Interlocked.Exchange(ref _singletonTranspilerApplyCount, 0L);

                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }

        internal static void SetLoggersForTests(Action<string> infoLog, Action<string> warnLog) {
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);
        }
    }
}
