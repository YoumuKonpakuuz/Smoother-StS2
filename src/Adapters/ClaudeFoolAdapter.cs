using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace Sts2PerfCompatFix {
    // The skin lays out Chinese help text on the first _Process, even on a
    // hidden Fool HUD. Supply the game's CJK fallback on those labels only.
    internal static class ClaudeFoolAdapter {
        private static bool _skinLoaded;
        internal static int Labels;
        // ClaudeFool caches a reference to its core script on the engine singleton.
        // After a Fool battle it can otherwise outlive the renderer. Drop only
        // that reference on root exit. Never edit the script's dictionaries,
        // settings, save data, resources or gameplay-time lifetime.
        internal static void OnRootExiting() {
            if (!_skinLoaded) return;
            FoolFilmReuse.Shutdown();
            FoolWarmPacing.Shutdown();
            try {
                ModLookupAdapter.Release();
                var engine = Engine.Singleton;
                using (StringName key = new StringName("claude_fool_core")) {
                    if (!engine.HasMeta(key)) return;
                    using (Variant value = engine.GetMeta(key)) {
                        if (value.VariantType != Variant.Type.Object) return;
                        GDScript script = value.AsGodotObject() as GDScript;
                        if (!GodotObject.IsInstanceValid(script) || script.ResourcePath != "res://claude_fool/core.gd") return;
                        engine.RemoveMeta(key);
                        Diagnostics.EnqueueNote("CLAUDE_FOOL_CORE_RELEASED");
                    }
                }
            } catch (Exception ex) {
                Diagnostics.EnqueueNote("CLAUDE_FOOL_CORE_RELEASE_SKIPPED " + ex.GetType().Name);
            }
        }

        private static readonly string[] ActionTextures = {
            "res://claude_fool/act/atlas.png", "res://claude_fool/act/aura.png",
            "res://claude_fool/act/noise.png", "res://claude_fool/act/atlas_judge.png",
            "res://claude_fool/act/atlas_chant.png", "res://claude_fool/act/atlas_v17.png"
        };

        private static void InstallActionTextures(Assembly skin, PatchRegistry registry) {
            Type loader = typeof(PreloadManager);
            Type[] args = { typeof(IEnumerable<CharacterModel>), typeof(bool) };
            string error;
            MethodInfo target = MethodLookup.ResolveNonGenericMethodExact(loader, "GetRunAssetPaths",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                true, typeof(IEnumerable<string>), args, out error);
            if (target == null) return;
            string key = PatchRegistry.BuildModuleKey("ClaudeFoolActions", skin);
            if (registry.IsAdapterCompleted(key)) return;
            MethodInfo post = typeof(ClaudeFoolAdapter).GetMethod("AddActionTextures", BindingFlags.NonPublic | BindingFlags.Static);
            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryPatchExact(key, "PreloadManager.GetRunAssetPaths", target, true, typeof(IEnumerable<string>),
                    args, null, post, null, applied) ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        internal static bool IsSoloFool(IEnumerable<CharacterModel> characters, bool multiplayer) {
            var party = characters as IList<CharacterModel>;
            return !multiplayer && party != null && party.Count == 1 && party[0] is Fool;
        }

        private static void AddActionTextures(IEnumerable<CharacterModel> __0, bool __1, ref IEnumerable<string> __result) {
            // The loader already snapshots the party into a list. Leave one-shot
            // enumerables untouched, and let the game own the run's entire lifetime.
            if (__result == null || !IsSoloFool(__0, __1)) return;
            try {
                var usable = new List<string>(ActionTextures.Length);
                foreach (string path in ActionTextures) if (ResourceLoader.Exists(path)) usable.Add(path);
                if (usable.Count == 0) return;
                __result = System.Linq.Enumerable.Concat(__result, usable);
                FoolShaders.Begin();
                Diagnostics.EnqueueNote("CLAUDE_FOOL_ACTIONS " + usable.Count);
            } catch (Exception ex) { WarnOnce(ex); }
        }

        private static bool _warned;

        internal static void TryInstall(Assembly skin, PatchRegistry registry) {
            _skinLoaded = true;
            if (!CompatConfig.EnableClaudeFoolOptimization) return;
            InstallActionTextures(skin, registry);
            ModLookupAdapter.TryInstall(skin, registry, false);
            string key = PatchRegistry.BuildModuleKey("ClaudeCrownFont", skin);
            if (registry.IsAdapterCompleted(key)) return;
            Type hud = typeof(CombatState).Assembly.GetType("MegaCrit.Sts2.Core.Nodes.Combat.NFoolCombatUi");
            if (hud == null || !typeof(Control).IsAssignableFrom(hud)) return;
            string error;
            MethodInfo ready = MethodLookup.ResolveNonGenericMethodExact(hud, "_Ready",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                false, typeof(void), Type.EmptyTypes, out error);
            if (ready == null) return;
            MethodInfo hook = typeof(ClaudeFoolAdapter).GetMethod("AfterReady", BindingFlags.NonPublic | BindingFlags.Static);
            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryPatchExact(key, "NFoolCombatUi._Ready", ready, false, typeof(void),
                    Type.EmptyTypes, null, hook, null, applied) ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        private static void AfterReady(Control __instance) {
            try {
                if (__instance.GetNodeOrNull<Node>("ClaudeCrownHover") == null) return;
                // The skin adds ClaudeNoteFan deferred in its own _ready.
                Callable.From(delegate { FoolWarmPacing.Find(__instance); Apply(__instance); }).CallDeferred();
            } catch (Exception ex) { WarnOnce(ex); }
        }

        internal static bool Supported(string language, string path, int fallbackCount) {
            return (language == "zhs" || language == "zht") && fallbackCount == 0 &&
                (path == "res://themes/kreon_bold_shared.tres" || path == "res://themes/kreon_regular_shared.tres");
        }

        private static void Apply(Control hud) {
            try {
                if (!GodotObject.IsInstanceValid(hud) || !hud.IsInsideTree() || hud.IsQueuedForDeletion()) return;
                Control fan = hud.GetNodeOrNull<Control>("ClaudeNoteFan");
                if (fan == null || LocManager.Instance == null) return;
                string language = LocManager.Instance.Language;
                Font primary = null;
                FontVariation local = null;
                using (StringName key = new StringName("font")) {
                    foreach (Node node in fan.FindChildren("*", "Label", true, false)) {
                        Label label = node as Label;
                        if (label == null || label.LabelSettings != null || !label.HasThemeFontOverride(key)) continue;
                        Font current = label.GetThemeFont(key);
                        if (current == null) continue;
                        if (local == null) {
                            if (!Supported(language, current.ResourcePath, current.Fallbacks.Count) || current.HasChar('旋')) continue;
                            Font fallback = FontManager.GetSubstituteFont(language, FontType.Regular);
                            if (fallback == null || fallback == current || !fallback.HasChar('旋')) return;
                            primary = current;
                            local = new FontVariation {
                                BaseFont = primary,
                                Fallbacks = new Godot.Collections.Array<Font> { fallback }
                            };
                        }
                        if (current != primary) continue;
                        label.AddThemeFontOverride(key, local);
                        Labels++;
                    }
                }
            } catch (Exception ex) { WarnOnce(ex); }
        }

        private static void WarnOnce(Exception ex) {
            if (_warned) return;
            _warned = true;
            Diagnostics.EnqueueNote("CROWN_FONT_SKIPPED " + ex.GetType().Name);
        }
    }
}
