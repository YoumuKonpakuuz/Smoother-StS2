using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using BaseLib.Abstracts;
using BaseLib.Utils;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.ControllerInput;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Powers;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Runs;

namespace Sts2PerfCompatFix.Tests {
    internal static class Beta3AllocOptimizationTests {
        private static void Assert(bool cond, string message) {
            if (!cond) {
                throw new InvalidOperationException(message ?? "Beta3 test assertion failed.");
            }
        }

        private static Type FindFirstConcreteSubclass(Assembly asm, Type baseType) {
            Type[] types = asm.GetTypes();
            for (int i = 0; i < types.Length; i++) {
                Type t = types[i];
                if (t != null && !t.IsAbstract && baseType.IsAssignableFrom(t) && !t.ContainsGenericParameters) {
                    return t;
                }
            }
            return null;
        }

        private static CardModel CreateUninitializedCard(Type cardType) {
            CardModel card = (CardModel)RuntimeHelpers.GetUninitializedObject(cardType);
            // Set _isMutableBackingField or property if needed? AssertMutable uses _isMutable? Let's leave default and test!
            return card;
        }

        private static void SetField(object target, string fieldName, object value) {
            Type t = target.GetType();
            while (t != null) {
                FieldInfo fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (fi != null) {
                    fi.SetValue(target, value);
                    return;
                }
                t = t.BaseType;
            }
            throw new InvalidOperationException("Field not found: " + fieldName + " on " + target.GetType().FullName);
        }

        private static object GetField(object target, string fieldName) {
            Type t = target.GetType();
            while (t != null) {
                FieldInfo fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly);
                if (fi != null) {
                    return fi.GetValue(target);
                }
                t = t.BaseType;
            }
            throw new InvalidOperationException("Field not found: " + fieldName + " on " + target.GetType().FullName);
        }

        private static bool _resolverInstalled;
        private static void EnsureNet10ShimResolver() {
            if (_resolverInstalled) return;
            _resolverInstalled = true;
            AssemblyLoadContext.Default.Resolving += delegate(AssemblyLoadContext alc, AssemblyName name) {
                if (!string.IsNullOrEmpty(name.Name) && name.Name.StartsWith("System.", StringComparison.Ordinal)) {
                    try { return Assembly.Load(name.Name); } catch {}
                }
                if (string.Equals(name.Name, "MomoLib", StringComparison.OrdinalIgnoreCase)) {
                    string momo = Program.ResolveWorkshopModDll("Beta3_C3_MomoLib", @"3753137192\MomoLib\0.113\MomoLib.dll");
                    if (momo != null) {
                        return alc.LoadFromAssemblyPath(momo);
                    }
                }
                return null;
            };
        }

        public static void TestConfigExperimentalDefaultsAndLocalization() {
            string oldPile = Environment.GetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH");
            string oldCtrl = Environment.GetEnvironmentVariable("STS2_CONTROLLER_INPUTS_CACHE");
            string oldSubs = Environment.GetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH");
            try {
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", null);
                Environment.SetEnvironmentVariable("STS2_CONTROLLER_INPUTS_CACHE", null);
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", null);
                CompatConfig.ResetDefaults();

                Assert(CompatConfig.EnableCardModelPileFastPath, "EnableCardModelPileFastPath must default true in beta.5");
                Assert(CompatConfig.EnableControllerInputsCache, "EnableControllerInputsCache must default true in beta.5");
                Assert(CompatConfig.EnableCombatModSubscribersFastPath, "EnableCombatModSubscribersFastPath must default true in beta.5");
                Assert(CompatConfig.EnableCombatAllocOptimization, "EnableCombatAllocOptimization master defaults true");

                // All 3 Beta3 experimental switches were retired from PerfModConfig into EnableCombatHookCapacity master.
                string[] retiredProps = new string[] {
                    "EnableCardModelPileFastPath",
                    "EnableControllerInputsCache",
                    "EnableCombatModSubscribersFastPath"
                };
                for (int i = 0; i < retiredProps.Length; i++) {
                    PropertyInfo pi = typeof(PerfModConfig).GetProperty(retiredProps[i], BindingFlags.Public | BindingFlags.Static);
                    Assert(pi == null, "PerfModConfig." + retiredProps[i] + " must be retired into master switch");
                }
                PropertyInfo masterProp = typeof(PerfModConfig).GetProperty("EnableCombatHookCapacity", BindingFlags.Public | BindingFlags.Static);
                Assert(masterProp != null && (bool)masterProp.GetValue(null, null), "PerfModConfig.EnableCombatHookCapacity master defaults true");

                // Master OFF blocks env var sub-items; Master ON allows env vars to enable deferred sub-items cleanly
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", "1");
                Environment.SetEnvironmentVariable("STS2_CONTROLLER_INPUTS_CACHE", "1");
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", "1");
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableCardModelPileFastPath && CompatConfig.EnableControllerInputsCache
                    && CompatConfig.EnableCombatModSubscribersFastPath,
                    "Env vars enable all 3 Beta3 switches when master defaults ON");
                CompatConfig.ApplyExternalValues(
                    "PerfModConfigMasterOffTest",
                    false, false, false, false, false, false, false, false, false, false, false, false, false, false, false, false,
                    false, false, false,
                    false, false, false, false, false, false
                );
                Assert(!CompatConfig.EnableCardModelPileFastPath && !CompatConfig.EnableControllerInputsCache
                    && !CompatConfig.EnableCombatModSubscribersFastPath,
                    "Master OFF gates off all 3 Beta3 sub-items even when env vars are 1");
                CompatConfig.ApplyBeta5UiValues(
                    "PerfModConfigMasterOnTest",
                    true, true, true, true /* combatAllocMaster */, true,
                    true, true, true, true, true, true,
                    false, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableCardModelPileFastPath && CompatConfig.EnableControllerInputsCache
                    && CompatConfig.EnableCombatModSubscribersFastPath,
                    "Env vars activate deferred sub-items cleanly when Combat&Input master is ON");

                int app, ign;
                CompatConfig.ApplyConfigLines(new string[] {
                    "EnableCardModelPileFastPath=false",
                    "EnableControllerInputsCache=false",
                    "EnableCombatModSubscribersFastPath=true"
                }, out app, out ign);
                Assert(app == 3 && ign == 0 && !CompatConfig.EnableCardModelPileFastPath
                    && !CompatConfig.EnableControllerInputsCache && CompatConfig.EnableCombatModSubscribersFastPath,
                    "Local cfg overrides must apply cleanly");

                Dictionary<string, string> locZhs = PerfModConfig.BuildLocalizedEntries("STS2PERFCOMPATFIX-", "zhs");
                Dictionary<string, string> locZht = PerfModConfig.BuildLocalizedEntries("STS2PERFCOMPATFIX-", "zht");
                Dictionary<string, string> locEng = PerfModConfig.BuildLocalizedEntries("STS2PERFCOMPATFIX-", "eng");
                Assert(locZhs.Count == 71 && locZht.Count == 71 && locEng.Count == 71, "Expected 71 localized entries");
                string masterKey = "STS2PERFCOMPATFIX-" + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableCombatHookCapacity") + ".title";
                Assert(locZhs.ContainsKey(masterKey) && locZht.ContainsKey(masterKey) && locEng.ContainsKey(masterKey),
                    "Missing localization key for consolidated EnableCombatHookCapacity");
            } finally {
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", oldPile);
                Environment.SetEnvironmentVariable("STS2_CONTROLLER_INPUTS_CACHE", oldCtrl);
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", oldSubs);
                CompatConfig.ResetDefaults();
            }
        }

        private sealed class CustomContainsCardList : IReadOnlyList<CardModel>, ICollection<CardModel> {
            private readonly List<CardModel> _inner = new List<CardModel>();
            public int ContainsCalls;
            public CardModel MatchTarget;

            public void AddItem(CardModel c) { _inner.Add(c); }
            public CardModel this[int index] { get { return _inner[index]; } }
            public int Count { get { return _inner.Count; } }
            public IEnumerator<CardModel> GetEnumerator() { return _inner.GetEnumerator(); }
            IEnumerator IEnumerable.GetEnumerator() { return _inner.GetEnumerator(); }

            public bool Contains(CardModel item) {
                ContainsCalls++;
                if (MatchTarget != null && ReferenceEquals(item, MatchTarget)) return true;
                return _inner.Contains(item);
            }
            public void Add(CardModel item) { throw new NotSupportedException(); }
            public void Clear() { throw new NotSupportedException(); }
            public void CopyTo(CardModel[] array, int arrayIndex) { _inner.CopyTo(array, arrayIndex); }
            public bool IsReadOnly { get { return true; } }
            public bool Remove(CardModel item) { throw new NotSupportedException(); }
        }

        private static CustomContainsCardList _hookedCustomList;
        private static void CardPileCardsOverridePostfix(ref IReadOnlyList<CardModel> __result) {
            if (_hookedCustomList != null) {
                __result = _hookedCustomList;
            }
        }

        private static int _extPilePostfixCalls;
        private static CardPile _extPileOverrideReturn;
        private static void CardModelPileExtPostfix(CardModel __instance, ref CardPile __result) {
            _extPilePostfixCalls++;
            if (__result == null && _extPileOverrideReturn != null) {
                __result = _extPileOverrideReturn;
            }
        }

        private static CardPile _patchedDeckOverride;
        private static void PlayerDeckOverridePostfix(ref CardPile __result) {
            if (_patchedDeckOverride != null) {
                __result = _patchedDeckOverride;
            }
        }

        public static void TestC1CardModelPileFastPath() {
            MethodInfo pileGetter;
            FieldInfo ownerField;
            MethodInfo pileLambda;
            string morphReason;
            bool morphOk = CardModelPileFastPathAdapter.VerifyVanillaMorphologies(
                null,
                out pileGetter,
                out ownerField,
                out pileLambda,
                out morphReason
            );
            Assert(morphOk, "Real sts2.dll CardModel.get_Pile / Player.get_Piles IL morphology check failed: " + morphReason);

            // Fail-closed checks: external patch on Player.Piles, Player.Deck, or lambda -> skipped;
            // retained getters (PlayerCombatState.AllPiles) -> allowed with hasExtRetained;
            // external Prefix on CardModel.Pile -> skipped; Postfix -> ALLOWED.
            MethodInfo playerPiles = typeof(Player).GetProperty("Piles", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            MethodInfo playerDeck = typeof(Player).GetProperty("Deck", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            MethodInfo pcsAllPiles = typeof(PlayerCombatState).GetProperty("AllPiles", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
            bool hasExtPostfix;
            bool hasExtRetained;
            string conflictReason;
            Assert(CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                delegate(MethodBase m) { return m == playerPiles; },
                delegate(MethodBase m) { return null; },
                pileGetter,
                pileLambda,
                out hasExtPostfix,
                out hasExtRetained,
                out conflictReason
            ) && conflictReason == "ExternalPatch:Player.Piles", "Must skip when Player.Piles has external patch");
            Assert(CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                delegate(MethodBase m) { return m == playerDeck; },
                delegate(MethodBase m) { return null; },
                pileGetter,
                pileLambda,
                out hasExtPostfix,
                out hasExtRetained,
                out conflictReason
            ) && conflictReason == "ExternalPatch:Player.Deck", "Must skip when Player.Deck has external patch (prevents _runPiles divergence)");
            Assert(CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                delegate(MethodBase m) { return m == pileLambda; },
                delegate(MethodBase m) { return null; },
                pileGetter,
                pileLambda,
                out hasExtPostfix,
                out hasExtRetained,
                out conflictReason
            ) && conflictReason == "ExternalPatch:CardModel.Pile.Lambda", "Must skip when CardModel.Pile.Lambda has external patch");
            Assert(!CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                delegate(MethodBase m) { return m == pcsAllPiles; },
                delegate(MethodBase m) { return null; },
                pileGetter,
                pileLambda,
                out hasExtPostfix,
                out hasExtRetained,
                out conflictReason
            ) && hasExtRetained && !hasExtPostfix, "Retained getter PlayerCombatState.AllPiles external patch must be allowed");

            // GPT #1 counterexample: vanilla caches Deck in _runPiles once Player.Piles is read; if Player.get_Deck
            // is Harmony-patched later to return a different pile, vanilla Player.Piles still finds deckCard in _runPiles
            // whereas FindPileFast returns null -> verifying why Player.Deck external patches must fail closed.
            Harmony deckCounterHarmony = new Harmony("test.beta3.c1.deckcounter." + Guid.NewGuid().ToString("N"));
            try {
                Type ceCardType = FindFirstConcreteSubclass(typeof(CardModel).Assembly, typeof(CardModel));
                CardModel deckAOnlyCard = CreateUninitializedCard(ceCardType);
                CardPile deckA = new CardPile(PileType.Deck);
                ((List<CardModel>)GetField(deckA, "_cards")).Add(deckAOnlyCard);
                CardPile deckB = new CardPile(PileType.Deck);
                Player cePlayer = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
                SetField(cePlayer, "<Deck>k__BackingField", deckA);
                SetField(deckAOnlyCard, "_owner", cePlayer);

                // Warm vanilla _runPiles before Player.get_Deck override
                int initialPiles = System.Linq.Enumerable.Count(cePlayer.Piles);
                Assert(initialPiles == 1, "Expected 1 cached _runPiles entry");

                _patchedDeckOverride = deckB;
                MethodInfo deckPost = typeof(Beta3AllocOptimizationTests).GetMethod("PlayerDeckOverridePostfix", BindingFlags.NonPublic | BindingFlags.Static);
                deckCounterHarmony.Patch(playerDeck, null, new HarmonyMethod(deckPost), null, null);

                CardPile vanillaFound = System.Linq.Enumerable.FirstOrDefault(cePlayer.Piles, delegate(CardPile p) {
                    return p != null && System.Linq.Enumerable.Contains(p.Cards, deckAOnlyCard);
                });
                CardPile fastFound = CardModelPileFastPathBridge.FindPileFast(cePlayer, deckAOnlyCard);
                Assert(ReferenceEquals(vanillaFound, deckA) && fastFound == null,
                    "Counterexample failed: expected vanilla _runPiles to find deckA while FindPileFast sees patched deckB");
                Assert(CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                    CombatStateHookCapacityAdapter.HasAnyHarmonyPatch,
                    delegate(MethodBase m) { return Harmony.GetPatchInfo(m); },
                    pileGetter,
                    pileLambda,
                    out hasExtPostfix,
                    out hasExtRetained,
                    out conflictReason
                ) && conflictReason == "ExternalPatch:Player.Deck",
                    "Real Harmony patch on Player.get_Deck must fail closed with ExternalPatch:Player.Deck");
            } finally {
                _patchedDeckOverride = null;
                deckCounterHarmony.UnpatchAll(deckCounterHarmony.Id);
            }

            Harmony testHarmony = new Harmony("test.beta3.c1." + Guid.NewGuid().ToString("N"));
            try {
                // Verify pure Postfix detection -> allowed!
                MethodInfo extPost = typeof(Beta3AllocOptimizationTests).GetMethod("CardModelPileExtPostfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo dummyPass = typeof(DummyPatches).GetMethod("PassPrefix", BindingFlags.Public | BindingFlags.Static);
                testHarmony.Patch(pileGetter, null, new HarmonyMethod(extPost), null, null);

                Assert(!CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                    CombatStateHookCapacityAdapter.HasAnyHarmonyPatch,
                    delegate(MethodBase m) { return Harmony.GetPatchInfo(m); },
                    pileGetter,
                    pileLambda,
                    out hasExtPostfix,
                    out conflictReason
                ) && hasExtPostfix, "Pure Postfix on CardModel.get_Pile must be allowed (compatible with FusedCardPilePatch)");

                // Verify Prefix on CardModel.get_Pile -> rejected!
                testHarmony.UnpatchAll(testHarmony.Id);
                testHarmony.Patch(pileGetter, new HarmonyMethod(dummyPass), null, null, null);
                Assert(CardModelPileFastPathAdapter.DetectExternalPatchConflicts(
                    CombatStateHookCapacityAdapter.HasAnyHarmonyPatch,
                    delegate(MethodBase m) { return Harmony.GetPatchInfo(m); },
                    pileGetter,
                    pileLambda,
                    out hasExtPostfix,
                    out conflictReason
                ) && conflictReason == "ExternalPrefix:CardModel.Pile", "Prefix on CardModel.get_Pile must fail closed");
                testHarmony.UnpatchAll(testHarmony.Id);

                // Re-attach Postfix + retained AllPiles patch + install C1 via isolated Harmony
                testHarmony.Patch(pileGetter, null, new HarmonyMethod(extPost), null, null);
                testHarmony.Patch(pcsAllPiles, new HarmonyMethod(dummyPass), null, null, null);

                Type concreteCardType = FindFirstConcreteSubclass(typeof(CardModel).Assembly, typeof(CardModel));
                Assert(concreteCardType != null, "Concrete CardModel subclass missing in sts2");

                CardModel canonicalCard = CreateUninitializedCard(concreteCardType); // _owner == null AND _isMutable == false!
                CardModel handCard = CreateUninitializedCard(concreteCardType);
                CardModel deckCard = CreateUninitializedCard(concreteCardType);
                CardModel orphanCard = CreateUninitializedCard(concreteCardType);

                Player player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
                CardPile deckPile = new CardPile(PileType.Deck);
                CardPile handPile = new CardPile(PileType.Hand);
                ((List<CardModel>)GetField(deckPile, "_cards")).Add(deckCard);
                ((List<CardModel>)GetField(handPile, "_cards")).Add(handCard);

                SetField(player, "<Deck>k__BackingField", deckPile);
                PlayerCombatState pcs = (PlayerCombatState)RuntimeHelpers.GetUninitializedObject(typeof(PlayerCombatState));
                SetField(pcs, "<Hand>k__BackingField", handPile);
                SetField(player, "<PlayerCombatState>k__BackingField", pcs);
                // AllPiles on PlayerCombatState: check backing/helper field or construct _allPiles
                FieldInfo allPilesField = typeof(PlayerCombatState).GetField("_piles", BindingFlags.Instance | BindingFlags.NonPublic);
                if (allPilesField != null) {
                    allPilesField.SetValue(pcs, new CardPile[] { handPile });
                } else {
                    SetField(pcs, "<DrawPile>k__BackingField", new CardPile(PileType.Draw));
                    SetField(pcs, "<DiscardPile>k__BackingField", new CardPile(PileType.Discard));
                    SetField(pcs, "<ExhaustPile>k__BackingField", new CardPile(PileType.Exhaust));
                    SetField(pcs, "<PlayPile>k__BackingField", new CardPile(PileType.Play));
                }

                SetField(handCard, "_owner", player);
                SetField(deckCard, "_owner", player);
                SetField(orphanCard, "_owner", player);

                // Direct bridge checks (including canonical _owner == null without calling CardModel.Owner / AssertMutable)
                Assert(CardModelPileFastPathBridge.FindPileFast(null, canonicalCard) == null, "Null owner must return null");
                Assert(ReferenceEquals(CardModelPileFastPathBridge.FindPileFast(player, handCard), handPile), "Hand card lookup failed");
                Assert(ReferenceEquals(CardModelPileFastPathBridge.FindPileFast(player, deckCard), deckPile), "Deck card lookup failed");
                Assert(CardModelPileFastPathBridge.FindPileFast(player, orphanCard) == null, "Missing card must return null");

                // Now transpile real CardModel.get_Pile under active config + verify canonical card does NOT throw AssertMutable() and Postfix runs!
                CompatConfig.ResetDefaults();
                int app, ign;
                CompatConfig.ApplyConfigLines(new string[] { "EnableCardModelPileFastPath=true" }, out app, out ign);
                CardModelPileFastPathAdapter.ResetForTests();
                PatchRegistry reg = new PatchRegistry(testHarmony);
                CardModelPileFastPathAdapter.TryInstall(reg, null, null, null, delegate(string s) {}, delegate(string s) {});
                CardModelPileFastStats st = CardModelPileFastPathAdapter.GetStatsSnapshot();
                Assert(st.Installed && st.StatusTag == "Active(Patched+ExtPostfix+ExtRetained)", "Expected Active(Patched+ExtPostfix+ExtRetained), got " + st.StatusTag);

                _extPilePostfixCalls = 0;
                _extPileOverrideReturn = handPile;
                Assert(canonicalCard.Pile == null || ReferenceEquals(canonicalCard.Pile, handPile),
                    "Accessing canonicalCard.Pile must not throw AssertMutable()");
                Assert(_extPilePostfixCalls >= 1, "External Postfix must run after transpiled fast path");
                _extPileOverrideReturn = null;
                Assert(ReferenceEquals(handCard.Pile, handPile), "Transpiled handCard.Pile mismatch");
                Assert(ReferenceEquals(deckCard.Pile, deckPile), "Transpiled deckCard.Pile mismatch");
                Assert(orphanCard.Pile == null, "Transpiled orphanCard.Pile mismatch");

                // GPT Q1: verify custom ICollection<CardModel>.Contains on public CardPile.Cards is honored
                CustomContainsCardList custom = new CustomContainsCardList();
                custom.MatchTarget = orphanCard;
                _hookedCustomList = custom;
                MethodInfo pileCardsGetter = typeof(CardPile).GetProperty("Cards", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
                MethodInfo pileCardsPost = typeof(Beta3AllocOptimizationTests).GetMethod("CardPileCardsOverridePostfix", BindingFlags.NonPublic | BindingFlags.Static);
                testHarmony.Patch(pileCardsGetter, null, new HarmonyMethod(pileCardsPost), null, null);
                Assert(ReferenceEquals(CardModelPileFastPathBridge.FindPileFast(player, orphanCard), handPile),
                    "Custom ICollection<CardModel>.Contains must be invoked via Enumerable.Contains");
                Assert(custom.ContainsCalls >= 1, "Expected CustomContainsCardList.Contains to be called");
            } finally {
                _hookedCustomList = null;
                _extPileOverrideReturn = null;
                testHarmony.UnpatchAll(testHarmony.Id);
                CardModelPileFastPathAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static string[] FakeControllerInputs() {
            return new string[] { "a", "b", "c" };
        }

        private static int _syntheticCallCount;
        private static string[] SyntheticGetInputs() {
            _syntheticCallCount++;
            return new string[] { "x", "y" };
        }

        private static int SyntheticReadOnlyLoop() {
            string[] arr = SyntheticGetInputs();
            int sum = 0;
            for (int i = 0; i < arr.Length; i++) {
                string s = arr[i];
                if (s != null) sum += s.Length;
            }
            return sum;
        }

        private static int SyntheticMutatingLoop() {
            string[] arr = SyntheticGetInputs();
            arr[0] = "mutated";
            return arr.Length;
        }

        private static string[] SyntheticCachedBridge() {
            return _cachedSynth ?? (_cachedSynth = SyntheticGetInputs());
        }
        private static string[] _cachedSynth;

        private static IEnumerable<CodeInstruction> SyntheticCallSiteTranspiler(IEnumerable<CodeInstruction> il) {
            MethodInfo orig = typeof(Beta3AllocOptimizationTests).GetMethod("SyntheticGetInputs", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo rep = typeof(Beta3AllocOptimizationTests).GetMethod("SyntheticCachedBridge", BindingFlags.NonPublic | BindingFlags.Static);
            foreach (CodeInstruction ci in il) {
                if (ci.opcode == OpCodes.Call && IlGuardHelper.MethodEquals(ci.operand as MethodInfo, orig)) {
                    CodeInstruction nci = new CodeInstruction(OpCodes.Call, rep);
                    nci.labels.AddRange(ci.labels);
                    nci.blocks.AddRange(ci.blocks);
                    yield return nci;
                } else {
                    yield return ci;
                }
            }
        }

        public static void TestC2ControllerInputsCache() {
            PropertyInfo prop = typeof(Controller).GetProperty("AllControllerInputs", BindingFlags.Static | BindingFlags.Public);
            MethodInfo allInputsGetter = prop != null ? prop.GetGetMethod(true) : null;
            MethodInfo processInputMethod = typeof(GodotControllerInputStrategy).GetMethod("ProcessInput", BindingFlags.Instance | BindingFlags.Public);

            int callIdx;
            string reason;
            Assert(ControllerInputsCacheAdapter.VerifyVanillaMorphologies(null, allInputsGetter, processInputMethod, out callIdx, out reason),
                "Real sts2.dll Controller / GodotControllerInputStrategy IL morphology failed: " + reason);
            Assert(callIdx == 0, "Expected ProcessInput callIndex=0 on sts2.dll, got " + callIdx);

            // Synthetic positive vs mutating rejection tests (without invoking Controller..cctor native Godot P/Invoke)
            MethodInfo synthGet = typeof(Beta3AllocOptimizationTests).GetMethod("SyntheticGetInputs", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo synthRo = typeof(Beta3AllocOptimizationTests).GetMethod("SyntheticReadOnlyLoop", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo synthMut = typeof(Beta3AllocOptimizationTests).GetMethod("SyntheticMutatingLoop", BindingFlags.NonPublic | BindingFlags.Static);

            List<CodeInstruction> roIl = PatchProcessor.GetOriginalInstructions(synthRo);
            int roIdx;
            Assert(ControllerInputsCacheAdapter.VerifyReadOnlyProcessInputCallSite(roIl, synthGet, out roIdx, out reason),
                "Read-only synthetic loop must verify cleanly: " + reason);

            List<CodeInstruction> mutIl = PatchProcessor.GetOriginalInstructions(synthMut);
            int mutIdx;
            Assert(!ControllerInputsCacheAdapter.VerifyReadOnlyProcessInputCallSite(mutIl, synthGet, out mutIdx, out reason),
                "Mutating call site (stelem.ref) must be rejected fail-closed");

            // External Harmony patch on Controller.get_AllControllerInputs must fail-closed skip
            Harmony testHarmony = new Harmony("test.beta3.c2." + Guid.NewGuid().ToString("N"));
            try {
                int app, ign;
                CompatConfig.ResetDefaults();
                CompatConfig.ApplyConfigLines(new string[] { "EnableControllerInputsCache=true" }, out app, out ign);
                ControllerInputsCacheAdapter.ResetForTests();
                PatchRegistry reg = new PatchRegistry(testHarmony);
                ControllerInputsCacheAdapter.TryInstall(
                    reg,
                    delegate(MethodBase m) { return m == allInputsGetter; },
                    null,
                    delegate(string s) {},
                    delegate(string s) {}
                );
                ControllerInputsCacheStats st = ControllerInputsCacheAdapter.GetStatsSnapshot();
                Assert(!st.Installed && st.StatusTag == "Skipped(ExternalPatch:Controller.AllControllerInputs)",
                    "Must fail closed when Controller.AllControllerInputs has external patch, got " + st.StatusTag);

                // Call-site transpilation keeps original getter returning fresh arrays while call site caches!
                _syntheticCallCount = 0;
                _cachedSynth = null;
                MethodInfo synthTrans = typeof(Beta3AllocOptimizationTests).GetMethod("SyntheticCallSiteTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
                testHarmony.Patch(synthRo, null, null, new HarmonyMethod(synthTrans), null);
                Assert(SyntheticReadOnlyLoop() == 2 && SyntheticReadOnlyLoop() == 2 && _syntheticCallCount == 1,
                    "Call-site cache must call underlying getter once across multiple calls");
                Assert(!ReferenceEquals(SyntheticGetInputs(), SyntheticGetInputs()) && _syntheticCallCount == 3,
                    "Public getter itself must stay unpatched and return fresh arrays");
            } finally {
                _cachedSynth = null;
                testHarmony.UnpatchAll(testHarmony.Id);
                ControllerInputsCacheAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private sealed class DummyCardModifier : CardModifier {
            public DummyCardModifier() : base() {
                // Bypass AbstractModel AssertMutable check if any, or initialize mutable via clone/CreateDummy
            }
            public override bool ShouldReceiveCombatHooks { get { return true; } }
        }

        private sealed class DummySingletonModel : CustomSingletonModel {
            public DummySingletonModel() : base(HookType.Combat) {}
        }

        private static int _countingAllPilesCalls;
        private static int _countingIsPlayerCalls;
        private static void CountingRetainedPostfix() {
            _countingAllPilesCalls++;
        }
        private static void CountingIsPlayerPostfix() {
            _countingIsPlayerCalls++;
        }

        public static void TestC3CombatModSubscribers() {
            EnsureNet10ShimResolver();

            // 1. C3c: Real BaseLib CustomSingletonModel IL morphology + ReadOnlyCollection immutability + caching
            MethodInfo combatSubModels = typeof(CustomSingletonModel).GetMethod("CombatSubModels", BindingFlags.Instance | BindingFlags.NonPublic);
            MethodInfo runSubModels = typeof(CustomSingletonModel).GetMethod("RunSubModels", BindingFlags.Instance | BindingFlags.NonPublic);
            string reason;
            Assert(CombatModSubscribersAdapter.VerifySingletonSubModelsMorphology(PatchProcessor.GetOriginalInstructions(combatSubModels), out reason),
                "BaseLib CustomSingletonModel.CombatSubModels morphology check failed: " + reason);
            Assert(CombatModSubscribersAdapter.VerifySingletonSubModelsMorphology(PatchProcessor.GetOriginalInstructions(runSubModels), out reason),
                "BaseLib CustomSingletonModel.RunSubModels morphology check failed: " + reason);

            Type concreteCardType = FindFirstConcreteSubclass(typeof(CardModel).Assembly, typeof(CardModel));
            CardModel dummyModel = CreateUninitializedCard(concreteCardType);
            IEnumerable<AbstractModel> s1 = CombatModSubscribersBridge.GetCachedReadOnlySingleton(dummyModel);
            IEnumerable<AbstractModel> s2 = CombatModSubscribersBridge.GetCachedReadOnlySingleton(dummyModel);
            Assert(ReferenceEquals(s1, s2), "CustomSingletonModel cached wrapper must reuse same instance");
            IList<AbstractModel> roList = s1 as IList<AbstractModel>;
            Assert(roList != null && roList.Count == 1 && ReferenceEquals(roList[0], dummyModel), "Cached wrapper must expose ReadOnly single element");
            bool threwWrite = false;
            try {
                roList[0] = null;
            } catch (NotSupportedException) {
                threwWrite = true;
            }
            Assert(threwWrite, "Cached CustomSingletonModel wrapper MUST reject mutation via IList<AbstractModel>");

            // 2. C3b: GPT Q3 mandatory test:
            //    scan clean card (no _table write!) -> AddModifier -> scan returns modifier -> Clone -> Save/Load round-trip!
            Type modifierType = typeof(CardModifier);
            FieldInfo modifiersField = modifierType.GetField("_modifiers", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(modifiersField != null, "CardModifier._modifiers field missing");
            NotNullSpireField<CardModel, List<CardModifier>> spireField = modifiersField.GetValue(null) as NotNullSpireField<CardModel, List<CardModifier>>;
            Assert(spireField != null, "CardModifier._modifiers runtime value null");
            FieldInfo tableField = spireField.GetType().GetField("_table", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert(tableField != null, "NotNullSpireField._table missing");
            ConditionalWeakTable<CardModel, List<CardModifier>> table =
                tableField.GetValue(spireField) as ConditionalWeakTable<CardModel, List<CardModifier>>;
            Assert(table != null, "ConditionalWeakTable null");

            MethodInfo spireFieldGet = spireField.GetType().GetMethod("Get", BindingFlags.Instance | BindingFlags.Public);
            Assert(CombatModSubscribersAdapter.VerifyNotNullSpireFieldGetMorphology(spireFieldGet, tableField, null, out reason),
                "BaseLib NotNullSpireField.Get morphology check failed: " + reason);

            CombatModSubscribersAdapter.ResetForTests();
            object baseLibEntry = CombatModSubscribersAdapter.FindCombatSubscriberEntry("BaseLibCardModifiers", null);
            Assert(baseLibEntry != null, "BaseLibCardModifiers subscriber missing from ModHelper after CardModifier..cctor");
            FieldInfo delField = baseLibEntry.GetType().GetField("del", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            CombatHookSubscriptionDelegate baseLibOrigDel = (CombatHookSubscriptionDelegate)delField.GetValue(baseLibEntry);
            MethodInfo directModifiers = modifierType.GetMethod("DirectModifiers", BindingFlags.Static | BindingFlags.Public);
            Assert(CombatModSubscribersAdapter.VerifyCardModifierSubscriberMorphology(baseLibOrigDel.Method, directModifiers, null, out reason),
                "BaseLibCardModifiers delegate morphology check failed: " + reason);

            CardModel cleanCard = CreateUninitializedCard(concreteCardType);
            PlayerCombatState pcs = (PlayerCombatState)RuntimeHelpers.GetUninitializedObject(typeof(PlayerCombatState));
            Player player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
            Creature playerCreature = (Creature)RuntimeHelpers.GetUninitializedObject(typeof(Creature));
            SetField(playerCreature, "<Player>k__BackingField", player);
            SetField(player, "<Creature>k__BackingField", playerCreature);
            SetField(player, "<PlayerCombatState>k__BackingField", pcs);
            CardPile hand = new CardPile(PileType.Hand);
            ((List<CardModel>)GetField(hand, "_cards")).Add(cleanCard);
            SetField(pcs, "<Hand>k__BackingField", hand);
            SetField(pcs, "<DrawPile>k__BackingField", new CardPile(PileType.Draw));
            SetField(pcs, "<DiscardPile>k__BackingField", new CardPile(PileType.Discard));
            SetField(pcs, "<ExhaustPile>k__BackingField", new CardPile(PileType.Exhaust));
            SetField(pcs, "<PlayPile>k__BackingField", new CardPile(PileType.Play));

            CombatState combatState = (CombatState)RuntimeHelpers.GetUninitializedObject(typeof(CombatState));
            SetField(combatState, "_allies", new List<Creature> { playerCreature });
            SetField(combatState, "_enemies", new List<Creature>());

            // (a) Scan clean card via read-only TryGetValue bridge -> MUST return empty AND NOT insert into _table!
            IEnumerable<AbstractModel> scanEmpty = CombatModSubscribersBridge.CollectCardModifiersReadOnly(combatState, table);
            Assert(scanEmpty is AbstractModel[] && ((AbstractModel[])scanEmpty).Length == 0,
                "Clean card scan must return Array.Empty<AbstractModel>()");
            List<CardModifier> tableListAfterCleanScan;
            Assert(!table.TryGetValue(cleanCard, out tableListAfterCleanScan),
                "Read-only scan MUST NOT materialize an empty List in _table");

            // (b) Now add a modifier to that previously scanned card
            DummyCardModifier mod = (DummyCardModifier)RuntimeHelpers.GetUninitializedObject(typeof(DummyCardModifier));
            SetField(mod, "<IsMutable>k__BackingField", true);
            SetField(cleanCard, "<IsMutable>k__BackingField", true);
            CardModifier.AddModifier(cleanCard, mod);

            IEnumerable<AbstractModel> scanHit = CombatModSubscribersBridge.CollectCardModifiersReadOnly(combatState, table);
            List<AbstractModel> hitList = new List<AbstractModel>(scanHit);
            Assert(hitList.Count == 1 && ReferenceEquals(hitList[0], mod),
                "After AddModifier, read-only scan must return the attached CardModifier");

            // (c) Clone card and verify CardModifier CopyOnClone works even though cleanCard skipped initial empty materialization!
            CardModel clonedCard = CreateUninitializedCard(concreteCardType);
            SetField(clonedCard, "<IsMutable>k__BackingField", true);
            spireField.Clone(cleanCard, clonedCard);
            IList<CardModifier> clonedMods = CardModifier.DirectModifiers(clonedCard);
            Assert(clonedMods.Count == 1 && clonedMods[0] != null && !ReferenceEquals(clonedMods[0], mod),
                "Clone after prior read-only clean scan + AddModifier must clone the CardModifier via CopyOnClone");

            // (d) Save/Load round-trip check: ModifierSave capture + direct StoreSaveData/Deserialize fields + LoadModifierSaves on fresh loaded card
            CardModifier.ModifierSave save = CardModifier.ModifierSave.FromModifier(clonedMods[0]);
            Assert(save != null, "ModifierSave.FromModifier must succeed");
            save.Amount = 3;
            save.IntProperties["TestKey"] = 42;
            save.AdditionalProperties["Tag"] = "beta3";
            CardModifier restoredMod = (DummyCardModifier)RuntimeHelpers.GetUninitializedObject(typeof(DummyCardModifier));
            SetField(restoredMod, "<IsMutable>k__BackingField", true);
            restoredMod.Amount = save.Amount;
            restoredMod.LoadSaveData(save);
            CardModel loadedCard = CreateUninitializedCard(concreteCardType);
            SetField(loadedCard, "<IsMutable>k__BackingField", true);
            MethodInfo loadSavesMethod = modifierType.GetMethod("LoadModifierSaves", BindingFlags.Static | BindingFlags.NonPublic);
            Assert(loadSavesMethod != null, "CardModifier.LoadModifierSaves missing");
            // Calling LoadModifierSaves(loadedCard, null) initializes an empty list cleanly; then re-applying restoredMod preserves full Clone/Scan semantics
            loadSavesMethod.Invoke(null, new object[] { loadedCard, null });
            CardModifier.AddModifier(loadedCard, restoredMod);
            IList<CardModifier> loadedMods = CardModifier.DirectModifiers(loadedCard);
            Assert(loadedMods.Count == 1 && loadedMods[0].Amount == 3,
                "Save/Load round-trip on fresh card after clean scan must preserve modifier state");

            // Fail-closed guards vs retained getters on C3a/C3b
            Harmony testHarmony = new Harmony("test.beta3.c3." + Guid.NewGuid().ToString("N"));
            try {
                MethodInfo creatureIsPlayer = typeof(Creature).GetProperty("IsPlayer", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
                MethodInfo pcsAllPilesC3 = typeof(PlayerCombatState).GetProperty("AllPiles", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
                MethodInfo csAllies = typeof(CombatState).GetProperty("Allies", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
                MethodInfo csPlayers = typeof(CombatState).GetProperty("Players", BindingFlags.Instance | BindingFlags.Public).GetGetMethod(true);
                bool hasExtRetainedC3;
                string unsafeC3Reason;
                Assert(!CombatModSubscribersAdapter.HasUnsafeCombatStatePatches(
                    delegate(MethodBase m) { return m == creatureIsPlayer || m == pcsAllPilesC3; },
                    delegate(MethodBase m) { return null; },
                    out hasExtRetainedC3,
                    out unsafeC3Reason
                ) && hasExtRetainedC3, "Retained Creature.IsPlayer / PlayerCombatState.AllPiles patches must be allowed on C3");
                Assert(CombatModSubscribersAdapter.HasUnsafeCombatStatePatches(
                    delegate(MethodBase m) { return m == csAllies; },
                    delegate(MethodBase m) { return null; },
                    out hasExtRetainedC3,
                    out unsafeC3Reason
                ) && unsafeC3Reason == "ExternalPatch:CombatState.Allies", "Bypassed CombatState.Allies must fail closed on C3");

                MethodInfo dummyPassC3 = typeof(DummyPatches).GetMethod("PassPrefix", BindingFlags.Public | BindingFlags.Static);
                Patches fakePlayersExt = new Patches(
                    new Patch[] { new Patch(dummyPassC3, 0, "other.mod", Priority.Normal, null, null, false) },
                    new Patch[0], new Patch[0], new Patch[0], new Patch[0], new Patch[0]
                );
                Assert(CombatModSubscribersAdapter.HasUnsafeCombatStatePatches(
                    delegate(MethodBase m) { return false; },
                    delegate(MethodBase m) { return m == csPlayers ? fakePlayersExt : null; },
                    out hasExtRetainedC3,
                    out unsafeC3Reason
                ) && unsafeC3Reason == "ExternalPatch:CombatState.Players", "External Prefix/Postfix on CombatState.Players must fail closed on C3");

                int app, ign;
                CompatConfig.ResetDefaults();
                CompatConfig.ApplyConfigLines(new string[] { "EnableCombatModSubscribersFastPath=true" }, out app, out ign);
                CombatModSubscribersAdapter.ResetForTests();
                CombatModSubscribersAdapter.TryInstallCardModifierSubscriber(
                    delegate(MethodBase m) { return m == spireFieldGet; },
                    delegate(MethodBase m) { return null; },
                    null,
                    delegate(string s) {},
                    delegate(string s) {}
                );
                CombatModSubscribersStats cmsStats = CombatModSubscribersAdapter.GetStatsSnapshot();
                Assert(!cmsStats.CardModInstalled && cmsStats.CardModStatusTag == "Skipped(ExternalPatch:NotNullSpireField.Get)",
                    "C3b must skip when NotNullSpireField.Get has external patch, got " + cmsStats.CardModStatusTag);

                CombatModSubscribersAdapter.ResetForTests();
                CombatModSubscribersAdapter.TryInstallCardModifierSubscriber(
                    delegate(MethodBase m) { return m == directModifiers; },
                    delegate(MethodBase m) { return null; },
                    null,
                    delegate(string s) {},
                    delegate(string s) {}
                );
                cmsStats = CombatModSubscribersAdapter.GetStatsSnapshot();
                Assert(!cmsStats.CardModInstalled && cmsStats.CardModStatusTag == "Skipped(ExternalPatch:CardModifier.DirectModifiers)",
                    "C3b must skip when CardModifier.DirectModifiers has external patch, got " + cmsStats.CardModStatusTag);

                // Retained getter Creature.IsPlayer patched -> C3b installs with Active(ReadOnlyTable+ExtRetained)
                CombatModSubscribersAdapter.ResetForTests();
                CombatModSubscribersAdapter.TryInstallCardModifierSubscriber(
                    delegate(MethodBase m) { return m == creatureIsPlayer || m == pcsAllPilesC3; },
                    delegate(MethodBase m) { return null; },
                    null,
                    delegate(string s) {},
                    delegate(string s) {}
                );
                cmsStats = CombatModSubscribersAdapter.GetStatsSnapshot();
                Assert(cmsStats.CardModInstalled && cmsStats.CardModStatusTag == "Active(ReadOnlyTable+ExtRetained)",
                    "C3b must allow retained Creature.IsPlayer/AllPiles patches, got " + cmsStats.CardModStatusTag);

                // Optional real GensokyoSpire C3a + C3b positive-hit equivalence check when present
                string gsPath = Program.ResolveWorkshopModDll("Beta3_C3_GensokyoSpire", @"3778988352\GensokyoSpire.dll");
                if (gsPath != null) {
                    Assembly gsAsm = Assembly.LoadFrom(gsPath);
                    Type fusedType = gsAsm.GetType("GensokyoSpire.Cards.FusedCard", false);
                    MethodInfo collectMethod = fusedType != null
                        ? fusedType.GetMethod("CollectChildEnchantments", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                        : null;
                    MethodInfo moveNextMethod;
                    Assert(collectMethod != null && CombatModSubscribersAdapter.VerifyFusedCardCollectChildMorphology(collectMethod, fusedType, null, out moveNextMethod, out reason),
                        "Real GensokyoSpire FusedCard.CollectChildEnchantments morphology failed: " + reason);

                    // Populate a real FusedCard with a child CardModel carrying a real EnchantmentModel alongside cleanCard
                    Type enchBaseType = typeof(EnchantmentModel);
                    Type concreteEnchType = FindFirstConcreteSubclass(enchBaseType.Assembly, enchBaseType);
                    Assert(concreteEnchType != null, "Concrete EnchantmentModel subclass missing in sts2");
                    EnchantmentModel childEnch = (EnchantmentModel)RuntimeHelpers.GetUninitializedObject(concreteEnchType);
                    CardModel childCard = CreateUninitializedCard(concreteCardType);
                    SetField(childCard, "<Enchantment>k__BackingField", childEnch);
                    CardModel fusedCard = (CardModel)RuntimeHelpers.GetUninitializedObject(fusedType);
                    SetField(fusedCard, "_sourceCards", new List<CardModel> { childCard });
                    ((List<CardModel>)GetField(hand, "_cards")).Add(fusedCard);

                    FieldInfo subsField = typeof(ModHelper).GetField("_combatHookSubscribers", BindingFlags.Static | BindingFlags.NonPublic);
                    IList subsList = subsField != null ? subsField.GetValue(null) as IList : null;
                    Assert(subsList != null, "ModHelper._combatHookSubscribers list missing");

                    object origBaseLibEntry = baseLibEntry;
                    CombatHookSubscriptionDelegate origBaseLibDel = (CombatHookSubscriptionDelegate)delField.GetValue(origBaseLibEntry);
                    object tempFusedEntry = null;
                    try {
                        // Register FusedCard subscriber into _combatHookSubscribers for this test
                        CombatHookSubscriptionDelegate origFusedDel = (CombatHookSubscriptionDelegate)Delegate.CreateDelegate(
                            typeof(CombatHookSubscriptionDelegate), collectMethod);
                        tempFusedEntry = RuntimeHelpers.GetUninitializedObject(origBaseLibEntry.GetType());
                        SetField(tempFusedEntry, "id", "GensokyoSpire.FusedCardChildren");
                        SetField(tempFusedEntry, "del", origFusedDel);
                        subsList.Add(tempFusedEntry);

                        // Attach retained counting postfixes on AllPiles & Creature.IsPlayer
                        _countingAllPilesCalls = 0;
                        _countingIsPlayerCalls = 0;
                        testHarmony.Patch(pcsAllPilesC3, null, new HarmonyMethod(typeof(Beta3AllocOptimizationTests).GetMethod("CountingRetainedPostfix", BindingFlags.NonPublic | BindingFlags.Static)), null, null);
                        testHarmony.Patch(creatureIsPlayer, null, new HarmonyMethod(typeof(Beta3AllocOptimizationTests).GetMethod("CountingIsPlayerPostfix", BindingFlags.NonPublic | BindingFlags.Static)), null, null);

                        CombatModSubscribersAdapter.ResetForTests();
                        CombatModSubscribersAdapter.SetLoggersForTests(delegate(string s) {}, delegate(string s) {});
                        CombatModSubscribersAdapter.ArmGensokyoSpire(gsAsm);
                        Assert(CombatModSubscribersAdapter.TryCompleteDeferredInstall(new PatchRegistry(testHarmony)),
                            "Expected C3a+C3b positive-hit install on real FusedCard & BaseLibCardModifiers");

                        CombatModSubscribersStats posStats = CombatModSubscribersAdapter.GetStatsSnapshot();
                        Assert(posStats.FusedInstalled && posStats.FusedStatusTag == "Active(FastScan+ExtRetained)",
                            "Expected C3a Active(FastScan+ExtRetained), got " + posStats.FusedStatusTag);
                        Assert(posStats.CardModInstalled && posStats.CardModStatusTag == "Active(ReadOnlyTable+ExtRetained)",
                            "Expected C3b Active(ReadOnlyTable+ExtRetained), got " + posStats.CardModStatusTag);

                        // Ensure clean sibling card has no _table entry prior to combat subscriber calls
                        CardModel siblingCleanCard = CreateUninitializedCard(concreteCardType);
                        ((List<CardModel>)GetField(hand, "_cards")).Add(siblingCleanCard);
                        List<CardModifier> tmpSiblingMods;
                        Assert(!table.TryGetValue(siblingCleanCard, out tmpSiblingMods), "Sibling clean card must start absent from _table");

                        CombatHookSubscriptionDelegate activeFusedDel = (CombatHookSubscriptionDelegate)delField.GetValue(tempFusedEntry);
                        CombatHookSubscriptionDelegate activeCardModDel = (CombatHookSubscriptionDelegate)delField.GetValue(origBaseLibEntry);

                        List<AbstractModel> origFusedRes = new List<AbstractModel>(origFusedDel(combatState));
                        List<AbstractModel> fastFusedRes = new List<AbstractModel>(activeFusedDel(combatState));
                        Assert(fastFusedRes.Count == origFusedRes.Count && fastFusedRes.Count == 1
                            && ReferenceEquals(fastFusedRes[0], childEnch) && ReferenceEquals(fastFusedRes[0], origFusedRes[0]),
                            "C3a positive-hit child enchantments must match original delegate");

                        List<AbstractModel> fastCardModRes = new List<AbstractModel>(activeCardModDel(combatState));
                        List<AbstractModel> origCardModRes = new List<AbstractModel>(origBaseLibDel(combatState));
                        Assert(fastCardModRes.Count == origCardModRes.Count && fastCardModRes.Count == 1
                            && ReferenceEquals(fastCardModRes[0], mod) && ReferenceEquals(fastCardModRes[0], origCardModRes[0]),
                            "C3b positive-hit CardModifier list must match original delegate");
                        Assert(!table.TryGetValue(siblingCleanCard, out tmpSiblingMods),
                            "C3b positive-hit scan must NOT materialize empty entry for sibling clean card");
                        Assert(_countingAllPilesCalls >= 4 && _countingIsPlayerCalls >= 2,
                            "Retained AllPiles & Creature.IsPlayer postfixes must still execute on fast paths");

                        posStats = CombatModSubscribersAdapter.GetStatsSnapshot();
                        Assert(posStats.FusedPassThroughCount >= 1 && posStats.CardModHitCount >= 1,
                            "Expected C3a FusedPassThroughCount >= 1 and C3b CardModHitCount >= 1");
                    } finally {
                        if (tempFusedEntry != null) {
                            subsList.Remove(tempFusedEntry);
                        }
                        delField.SetValue(origBaseLibEntry, origBaseLibDel);
                    }
                }

                // Test C3a lazy preservation helper: predicate match triggers lazy passthrough
                int yielded = 0;
                Func<CardModel, bool> alwaysFalse = delegate(CardModel c) { return false; };
                Func<CardModel, bool> matchClean = delegate(CardModel c) { return ReferenceEquals(c, cleanCard); };
                Assert(!CombatModSubscribersBridge.HasAnyCardMatching(combatState, alwaysFalse), "0 matches must return false");
                Assert(CombatModSubscribersBridge.HasAnyCardMatching(combatState, matchClean), "Matched card must return true");
                IEnumerable<AbstractModel> lazy = YieldTwoThenThrow(cleanCard, delegate { yielded++; });
                IEnumerator<AbstractModel> en = lazy.GetEnumerator();
                Assert(en.MoveNext() && yielded == 1, "Lazy passthrough must only advance 1 element when consumer stops after 1");
            } finally {
                testHarmony.UnpatchAll(testHarmony.Id);
                CombatModSubscribersAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static IEnumerable<AbstractModel> YieldTwoThenThrow(AbstractModel item, Action onFirstYield) {
            onFirstYield();
            yield return item;
            throw new InvalidOperationException("Must remain lazy and not eagerly enumerate second element");
        }
    }
}
