using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Nodes.Animation;

namespace Sts2PerfCompatFix {
    internal static class SpineAutoPlayerAdapter {
        private static FieldInfo _closureSpriteField;
        private static int _logCount;

        public static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableSpineAutoPlayerAdapter || registry == null) return;
            string adapterKey = PatchRegistry.BuildModuleKey("NSpineAutoPlayer", typeof(NSpineAutoPlayer).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                _closureSpriteField = null;
                Type closureType = typeof(NSpineAutoPlayer).GetNestedType("<>c__DisplayClass0_0", BindingFlags.NonPublic | BindingFlags.Public);
                if (closureType == null) {
                    registry.Record(adapterKey, "NSpineAutoPlayer.<>c__DisplayClass0_0", HookInstallStatus.Unsupported, "Nested closure type missing");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo target = closureType.GetMethod(
                    "<_Ready>b__0",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null,
                    new Type[] { typeof(MegaAnimationState) },
                    null
                );
                FieldInfo fSprite = closureType.GetField("sprite", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (target == null || fSprite == null) {
                    registry.Record(adapterKey, "NSpineAutoPlayer.<_Ready>b__0", HookInstallStatus.Unsupported, "Target method or sprite field signature mismatch");
                    return AdapterInstallResult.Failed;
                }

                _closureSpriteField = fSprite;
                MethodInfo pre = typeof(SpineAutoPlayerAdapter).GetMethod("BeforeReadyCallback", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "NSpineAutoPlayer.<_Ready>b__0(MegaAnimationState)", target, false, typeof(void), new Type[] { typeof(MegaAnimationState) }, pre, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                GD.Print("[Sts2PerfCompatFix] Installed NSpineAutoPlayer multi-animation compatibility guard.");
            } else {
                _closureSpriteField = null;
            }
        }

        private static bool BeforeReadyCallback(object __instance, MegaAnimationState __0) {
            if (__instance == null || __0 == null || _closureSpriteField == null) return true;

            MegaSprite sprite = _closureSpriteField.GetValue(__instance) as MegaSprite;
            if (sprite == null) return false;

            MegaSkeleton skeleton = sprite.GetSkeleton();
            if (skeleton == null) return false;

            MegaSkeletonDataResource data = skeleton.GetData();
            if (data == null) return false;

            IList<string> anims = data.GetAnimationNames() as IList<string>;
            if (anims == null || anims.Count == 1) return true;
            if (anims.Count == 0) return false;

            string chosen = null;
            for (int i = 0; i < anims.Count; i++) {
                string candidate = anims[i];
                if (string.Equals(candidate, "idle", StringComparison.OrdinalIgnoreCase)) {
                    chosen = candidate;
                    break;
                }
                if (chosen == null && candidate != null && candidate.IndexOf("idle", StringComparison.OrdinalIgnoreCase) >= 0) {
                    chosen = candidate;
                }
            }
            if (chosen == null) chosen = anims[0];

            __0.SetAnimation(chosen, true, 0);
            if (Interlocked.Increment(ref _logCount) <= 5) {
                GD.Print("[Sts2PerfCompatFix] Selected animation '" + chosen + "' from multi-animation Spine skeleton (" + anims.Count + " anims).");
            }
            return false;
        }
    }
}
