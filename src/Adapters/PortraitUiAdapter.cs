using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    internal static class PortraitUiAdapter {
        private sealed class PortraitMeta {
            public string ModName;
            public Type InspectType;
            public IDictionary Attached;
            public FieldInfo ScreenField;
            public FieldInfo AncientRowField;
            public FieldInfo DiffRowField;
            public FieldInfo InnerRowField;
        }

        private static readonly NodePath[] AncientRequiredNodes = new NodePath[] {
            new NodePath("%Portrait"),
            new NodePath("%AncientPortrait"),
            new NodePath("%AncientTextBg"),
            new NodePath("%AncientBorder"),
            new NodePath("%AncientBorderGlassOverlay"),
            new NodePath("%PortraitCanvasGroup"),
            new NodePath("%PortraitBorder"),
            new NodePath("%Frame"),
            new NodePath("%TitleBanner"),
            new NodePath("%AncientBanner")
        };

        private static readonly object MetaSync = new object();
        private static readonly List<PortraitMeta> Metas = new List<PortraitMeta>();

        public static void TryInstallAnimeWaifuSilent(Assembly asm, PatchRegistry registry) {
            if (!CompatConfig.EnableAnimeWaifuSilentAdapter || asm == null || registry == null) return;
            if (registry.CheckRestartRequiredForModReload("AnimeWaifuSilent", asm)) {
                try { GD.PushWarning("[Sts2PerfCompatFix] AnimeWaifuSilent reloaded in-process; Batch A requires game restart."); } catch {}
                return;
            }

            string adapterKey = PatchRegistry.BuildModuleKey("AnimeWaifuSilent.Ancient", asm);
            bool ancientReady = registry.IsAdapterCompleted(adapterKey);
            if (!ancientReady) {
                ancientReady = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                    Type patchType = asm.GetType("CardPortraitsCore.AncientCardStylePatch", false);
                    if (patchType == null) {
                        registry.Record(adapterKey, "AncientCardStylePatch", HookInstallStatus.Unsupported, "Type missing");
                        return AdapterInstallResult.Failed;
                    }

                    MethodInfo mApply = patchType.GetMethod(
                        "ApplyForcedAncientStyle",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                        null,
                        new Type[] { typeof(NCard), typeof(CardModel) },
                        null
                    );
                    MethodInfo mPostfix = patchType.GetMethod(
                        "Postfix",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                        null,
                        new Type[] { typeof(NCard) },
                        null
                    );

                    MethodInfo preApply = typeof(PortraitUiAdapter).GetMethod("BeforeApplyForcedAncientStyle", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo prePostfix = typeof(PortraitUiAdapter).GetMethod("BeforeAncientPostfix", BindingFlags.NonPublic | BindingFlags.Static);

                    if (!registry.TryPatchExact(adapterKey, "AncientCardStylePatch.ApplyForcedAncientStyle(NCard,CardModel)", mApply, true, typeof(void), new Type[] { typeof(NCard), typeof(CardModel) }, preApply, null, null, applied)) return AdapterInstallResult.Failed;
                    if (!registry.TryPatchExact(adapterKey, "AncientCardStylePatch.Postfix(NCard)", mPostfix, true, typeof(void), new Type[] { typeof(NCard) }, prePostfix, null, null, applied)) return AdapterInstallResult.Failed;
                    return AdapterInstallResult.Completed;
                });

                if (ancientReady) {
                    GD.Print("[Sts2PerfCompatFix] Installed AnimeWaifuSilent AncientCardStylePatch validity guard (no exception swallowing).");
                }
            }

            bool inspectOk = TryInstallPortraitInspect(asm, "AnimeWaifuSilent", registry);
            if (ancientReady || inspectOk) {
                registry.MarkModAssemblyBound("AnimeWaifuSilent", asm);
            }
        }

        public static void TryInstallNecrobinderPortraits(Assembly asm, PatchRegistry registry) {
            if (!CompatConfig.EnableNecrobinderPortraitsAdapter || asm == null || registry == null) return;
            if (registry.CheckRestartRequiredForModReload("NecrobinderFemPortraits", asm)) {
                try { GD.PushWarning("[Sts2PerfCompatFix] NecrobinderFemPortraits reloaded in-process; Batch A requires game restart."); } catch {}
                return;
            }
            if (TryInstallPortraitInspect(asm, "NecrobinderFemPortraits", registry)) {
                registry.MarkModAssemblyBound("NecrobinderFemPortraits", asm);
            }
        }

        private static bool TryInstallPortraitInspect(Assembly asm, string modName, PatchRegistry registry) {
            if (asm == null || registry == null) return false;
            string adapterKey = PatchRegistry.BuildModuleKey("PortraitInspect." + modName, asm);
            if (registry.IsAdapterCompleted(adapterKey)) return true;

            PortraitMeta createdMeta = null;
            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                Type inspectType = asm.GetType("CardPortraitsCore.PortraitInspectUi", false);
                Type rowType = asm.GetType("CardPortraitsCore.InspectPortraitTickboxRow", false);
                if (inspectType == null || rowType == null) {
                    registry.Record(adapterKey, "PortraitInspectUi", HookInstallStatus.Unsupported, "Types missing");
                    return AdapterInstallResult.Failed;
                }

                FieldInfo fAttached = inspectType.GetField("Attached", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                FieldInfo fScreen = inspectType.GetField("_screen", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                FieldInfo fAncient = inspectType.GetField("_ancientRow", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                FieldInfo fDiff = inspectType.GetField("_differentialRow", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                FieldInfo fInnerRow = rowType.GetField("_row", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                IDictionary attached = fAttached != null ? (fAttached.GetValue(null) as IDictionary) : null;

                if (attached == null || fScreen == null || fAncient == null || fDiff == null || fInnerRow == null) {
                    registry.Record(adapterKey, "PortraitInspectUi.Fields", HookInstallStatus.Unsupported, "Expected UI fields missing");
                    return AdapterInstallResult.Failed;
                }

                createdMeta = new PortraitMeta {
                    ModName = modName,
                    InspectType = inspectType,
                    Attached = attached,
                    ScreenField = fScreen,
                    AncientRowField = fAncient,
                    DiffRowField = fDiff,
                    InnerRowField = fInnerRow
                };

                MethodInfo mEnsure = FindUniqueStaticByArgCount(inspectType, "EnsureAttached", 1);
                MethodInfo mSyncCurrent = FindUniqueStaticByArgCount(inspectType, "SyncCurrentCard", 2);
                MethodInfo preEnsure = typeof(PortraitUiAdapter).GetMethod("BeforeEnsureAttachedOrSync", BindingFlags.NonPublic | BindingFlags.Static);

                if (!registry.TryPatch(adapterKey, "PortraitInspectUi.EnsureAttached(argc=1)", mEnsure, preEnsure, null, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatch(adapterKey, "PortraitInspectUi.SyncCurrentCard(argc=2)", mSyncCurrent, preEnsure, null, null, applied)) return AdapterInstallResult.Failed;

                // Required UI lifecycle guards: if any fails, roll back adapter instead of leaving partial protection
                MethodInfo preInstance = typeof(PortraitUiAdapter).GetMethod("BeforePortraitInstanceMethod", BindingFlags.NonPublic | BindingFlags.Static);
                string[] instanceNames = new string[] {
                    "SyncForCard",
                    "SyncCheckboxVisibility",
                    "SyncDifferentialRowForCurrentCard",
                    "SyncRowInteractionState",
                    "OnOpened",
                    "OnClosed",
                    "RefreshInspectCardPortrait"
                };
                int[] instanceArgCounts = new int[] { 2, 1, 0, 0, 0, 0, 0 };
                for (int i = 0; i < instanceNames.Length; i++) {
                    MethodInfo m = FindUniqueInstanceByArgCount(inspectType, instanceNames[i], instanceArgCounts[i]);
                    if (!registry.TryPatch(adapterKey, "PortraitInspectUi." + instanceNames[i] + "(argc=" + instanceArgCounts[i] + ")", m, preInstance, null, null, applied)) {
                        return AdapterInstallResult.Failed;
                    }
                }
                return AdapterInstallResult.Completed;
            });

            if (ok && createdMeta != null) {
                lock (MetaSync) { Metas.Add(createdMeta); }
                GD.Print("[Sts2PerfCompatFix] Installed " + modName + " PortraitInspectUi lifecycle/validity guard (no exception swallowing).");
            }
            return ok;
        }

        private static MethodInfo FindUniqueStaticByArgCount(Type t, string name, int argc) {
            MethodInfo[] ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
            MethodInfo found = null;
            for (int i = 0; i < ms.Length; i++) {
                if (!ms[i].IsAbstract && !ms[i].IsGenericMethodDefinition && ms[i].Name == name && ms[i].GetParameters().Length == argc) {
                    if (found != null) return null;
                    found = ms[i];
                }
            }
            return found;
        }

        private static MethodInfo FindUniqueInstanceByArgCount(Type t, string name, int argc) {
            MethodInfo[] ms = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            MethodInfo found = null;
            for (int i = 0; i < ms.Length; i++) {
                if (!ms[i].IsAbstract && !ms[i].IsGenericMethodDefinition && ms[i].Name == name && ms[i].GetParameters().Length == argc) {
                    if (found != null) return null;
                    found = ms[i];
                }
            }
            return found;
        }

        private static bool BeforeAncientPostfix(NCard __0) {
            if (__0 == null || !GodotObject.IsInstanceValid(__0)) {
                Diagnostics.RecordSkip("AwsInvalidCard", null);
                return false;
            }
            return true;
        }

        private static bool BeforeApplyForcedAncientStyle(NCard __0, CardModel __1) {
            if (__0 == null || !GodotObject.IsInstanceValid(__0)) {
                Diagnostics.RecordSkip("AwsInvalidCard", null);
                return false;
            }
            if (__1 == null) return false;

            for (int i = 0; i < AncientRequiredNodes.Length; i++) {
                Node child = __0.GetNodeOrNull(AncientRequiredNodes[i]);
                if (child == null || !GodotObject.IsInstanceValid(child)) {
                    Diagnostics.RecordSkip("AwsMissingNode", AncientRequiredNodes[i].ToString());
                    return false;
                }
            }
            return true;
        }

        private static bool BeforeEnsureAttachedOrSync(object __0) {
            GodotObject screen = __0 as GodotObject;
            PurgeDeadEntriesFromAllMetas();
            if (screen == null || !GodotObject.IsInstanceValid(screen)) {
                Diagnostics.RecordSkip("PortraitDisposed", "Invalid screen GodotObject");
                return false;
            }
            return true;
        }

        private static bool BeforePortraitInstanceMethod(object __instance, MethodBase __originalMethod) {
            if (__instance == null) return false;
            PortraitMeta meta = FindMetaForInstance(__instance.GetType());
            if (meta == null) return true;

            if (!IsUiInstanceValid(meta, __instance)) {
                RemoveUiInstanceFromAttached(meta, __instance);
                string mName = __originalMethod != null ? __originalMethod.Name : "unknown";
                Diagnostics.RecordSkip("PortraitDisposed", meta.ModName + "." + mName);
                return false;
            }
            return true;
        }

        private static PortraitMeta FindMetaForInstance(Type t) {
            lock (MetaSync) {
                for (int i = 0; i < Metas.Count; i++) {
                    if (Metas[i].InspectType == t) return Metas[i];
                }
            }
            return null;
        }

        private static bool IsUiInstanceValid(PortraitMeta meta, object ui) {
            if (ui == null) return false;
            try {
                GodotObject screen = meta.ScreenField.GetValue(ui) as GodotObject;
                if (screen == null || !GodotObject.IsInstanceValid(screen)) return false;

                object anc = meta.AncientRowField.GetValue(ui);
                object dif = meta.DiffRowField.GetValue(ui);
                GodotObject ancNode = anc != null ? meta.InnerRowField.GetValue(anc) as GodotObject : null;
                GodotObject difNode = dif != null ? meta.InnerRowField.GetValue(dif) as GodotObject : null;
                return ancNode != null && GodotObject.IsInstanceValid(ancNode) &&
                       difNode != null && GodotObject.IsInstanceValid(difNode);
            } catch {
                return false;
            }
        }

        private static void RemoveUiInstanceFromAttached(PortraitMeta meta, object ui) {
            if (meta.Attached == null) return;
            try {
                GodotObject screen = meta.ScreenField.GetValue(ui) as GodotObject;
                if (screen != null) {
                    meta.Attached.Remove(screen.GetInstanceId());
                    Diagnostics.AddPurgedPortraitEntries(1);
                }
            } catch {}
        }

        private static void PurgeDeadEntriesFromAllMetas() {
            PortraitMeta[] snapshot;
            lock (MetaSync) {
                snapshot = Metas.ToArray();
            }

            int totalPurged = 0;
            for (int m = 0; m < snapshot.Length; m++) {
                PortraitMeta meta = snapshot[m];
                if (meta.Attached == null || meta.Attached.Count == 0) continue;
                List<object> deadKeys = null;
                foreach (DictionaryEntry de in meta.Attached) {
                    if (de.Value == null || !IsUiInstanceValid(meta, de.Value)) {
                        if (deadKeys == null) deadKeys = new List<object>();
                        deadKeys.Add(de.Key);
                    }
                }
                if (deadKeys != null) {
                    for (int k = 0; k < deadKeys.Count; k++) {
                        meta.Attached.Remove(deadKeys[k]);
                        totalPurged++;
                    }
                }
            }
            Diagnostics.AddPurgedPortraitEntries(totalPurged);
        }
    }
}
