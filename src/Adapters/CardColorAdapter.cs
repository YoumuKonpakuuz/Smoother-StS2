using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2PerfCompatFix {
    internal static class CardColorAdapter {
        private const string Key = "CardLabelColor";
        internal static readonly string[] Targets = { "UpdateTitleLabel", "UpdateEnergyCostColor", "UpdateStarCostColor" };
        private static readonly string[] Bodies = {
            "48C450445FF4A878DD55AC69FF6ED05A30AACAED1D81D35B67C21FFA78CFEDF3",
            "C7F3E4D4723E9715E4D1AE73668BAE157F3CB70E20CD6D73C1D145808A5DA170",
            "ED7BBD02C08A9F9B3C8495BDE38643C5DAF6D46C312A794694AE2266BAC36BC5"
        };
        internal static int Skipped;
        internal static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableCardLabelColors || registry == null || registry.IsAdapterCompleted(Key)) return;
            var targets = new MethodInfo[Targets.Length];
            for (int i = 0; i < Targets.Length; i++) {
                targets[i] = typeof(NCard).GetMethod(Targets[i], BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                if (!IlGuardHelper.MatchesBody(targets[i], Bodies[i])) {
                    registry.Record(Key, Targets[i], HookInstallStatus.Unsupported, "Card color updates changed");
                    return;
                }
            }
            MethodInfo patch = typeof(CardColorAdapter).GetMethod("Rewrite", BindingFlags.Static | BindingFlags.NonPublic);
            registry.InstallAdapter(Key, delegate(List<AppliedHarmonyPatch> applied) {
                for (int i = 0; i < targets.Length; i++) {
                    if (!registry.TryTranspile(Key, "NCard." + Targets[i], targets[i], patch, applied))
                        return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });
        }

        [HarmonyPriority(Priority.Last)]
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod) {
            var il = new List<CodeInstruction>(instructions);
            int idx = Array.IndexOf(Targets, __originalMethod.Name);
            if (idx < 0 || __originalMethod.DeclaringType != typeof(NCard) ||
                IlGuardHelper.ComputeCanonicalIlFingerprint(il, typeof(NCard)) != Bodies[idx]) return il;
            var from = typeof(Control).GetMethod("AddThemeColorOverride", new Type[] { typeof(StringName), typeof(Color) });
            var to = typeof(CardColorAdapter).GetMethod("Apply");
            for (int i = 0; i < il.Count; i++)
                if (il[i].Calls(from) && il[i].labels.Count == 0 && il[i].blocks.Count == 0)
                    il[i] = new CodeInstruction(OpCodes.Call, to);
            return il;
        }

        // Godot invalidates the theme even when the assigned override is equal.
        // Query the exact current override so a skin, reuse or changed cost wins
        // immediately. Preserve notifications for connected listeners, derived
        // labels and right-to-left layouts. Never cache a node or its style.
        public static void Apply(Control label, StringName key, Color color) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId &&
                label.GetType() == typeof(MegaLabel) && label.HasThemeColorOverride(key) &&
                label.GetThemeColor(key) == color && !label.IsLayoutRtl() &&
                !label.HasConnections(Control.SignalName.ThemeChanged)) {
                Skipped++;
                return;
            }
            label.AddThemeColorOverride(key, color);
        }
    }
}
