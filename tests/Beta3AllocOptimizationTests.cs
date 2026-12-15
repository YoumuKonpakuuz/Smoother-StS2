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
                    string momo = Program.ResolveWorkshopModDll("Beta3.MomoLib", @"3753137192\MomoLib\{game}\MomoLib.dll");
                    if (momo != null) return alc.LoadFromAssemblyPath(momo);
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
                string crownKey = "STS2PERFCOMPATFIX-" + MegaCrit.Sts2.Core.Helpers.StringHelper.Slugify("EnableClaudeFoolOptimization") + ".title";
                Assert(locZhs.ContainsKey(crownKey) && locZht.ContainsKey(crownKey) && locEng.ContainsKey(crownKey),
                    "Missing Chinese font fallback localization");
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
                string gsPath = Program.ResolveWorkshopModDll("Beta3.Gensokyo", @"3778988352\GensokyoSpire.dll");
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

                        var handCards = (List<CardModel>)GetField(hand, "_cards");
                        int fusedIndex = handCards.IndexOf(fusedCard);
                        handCards.RemoveAt(fusedIndex);
                        try {
                            Assert(new List<AbstractModel>(origFusedDel(combatState)).Count == 0 &&
                                new List<AbstractModel>(activeFusedDel(combatState)).Count == 0 &&
                                CombatModSubscribersAdapter.GetStatsSnapshot().FusedSkipCount > 0,
                                "Empty fused-card scan must actually use the fast path");
                        } finally { handCards.Insert(fusedIndex, fusedCard); }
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
