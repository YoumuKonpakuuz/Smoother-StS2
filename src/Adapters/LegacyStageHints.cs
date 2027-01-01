using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    // Compatibility for packs predating the public hints. This provider only
    // discovers candidates. Retention, priority and release belong to RunAssets.
    internal static class LegacyStageHints {
        private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static string Manifest(PackedScene scene) {
            if (scene == null) return null;
            // GetState can return a wrapper shared with the scene's owner.
            var state = scene.GetState();
            if (state == null || state.GetNodeCount() < 1) return null;
            for (int j = 0; j < state.GetNodePropertyCount(0); ++j) {
                if (state.GetNodePropertyName(0,j).ToString() != "script") continue;
                using (var v = state.GetNodePropertyValue(0,j)) {
                    var script = v.AsGodotObject() as GDScript;
                    if (script == null) return null;
                    using (var constants = script.GetScriptConstantMap()) {
                        foreach (var c in constants)
                            if (c.Key.AsString() == "MANIFEST_PATH" && c.Value.VariantType == Variant.Type.String)
                                return c.Value.AsString();
                    }
                }
            }
            return null;
        }

        internal static void Collect(CharacterModel hero, HashSet<string> paths, ResourcePlan plan, Func<bool> expired) {
            // Shared CznCore route registry, including future characters. Use
            // the same selected-player predicate the stage owner uses in combat.
            var module = ModManager.Mods.Where(m => m.state == ModLoadState.Loaded && m.assemblies != null)
                .SelectMany(m => m.assemblies).FirstOrDefault(a => a != null && a.GetName().Name == "CznCore");
            if (module == null) return;
            var stages = module.GetType("CznCore.Presentation.RoomCinematicStages");
            var catalog = module.GetType("CznCore.Presentation.PresentationResourceCatalog");
            var runtimeType = module.GetType("CznCore.Presentation.RunStartPreloadRuntime");
            if (stages == null || catalog == null || runtimeType == null) return;
            var enumerate = catalog.GetMethod("Enumerate", new[] {typeof(JsonElement), typeof(string), typeof(bool)});
            var field = stages.GetField("Routes", Members);
            var find = runtimeType.GetMethod("ForCharacter", new[]{typeof(CharacterModel)});
            if (enumerate == null || field == null || find == null) return;
            var runtime = find.Invoke(null,new object[]{hero});
            if (runtime == null) return;
            var routes = field.GetValue(null) as IDictionary;
            if (routes == null) return;
            var run = RunManager.Instance.DebugOnlyGetState();
            Player player = run != null && run.Players.Count == 1 ? run.Players[0] : null;
            if (player == null || !Equals(player.Character.Id,hero.Id)) return;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (object route in routes.Values) {
                if (expired()) return;
                var type = route.GetType();
                string path = type.GetProperty("Path").GetValue(route) as string;
                if (plan.IsManaged(path) || !RunAssets.IsPath(path,"res://") || !path.EndsWith(".tscn",StringComparison.Ordinal) || !ResourceLoader.Exists(path)) continue;
                var active = type.GetProperty("Enabled").GetValue(route) as Func<Player,bool>;
                if (active == null || !active(player)) continue;
                int slash = path.IndexOf('/',6);
                if (slash <= 6) continue;
                string root = path.Substring(0,slash+1);
                if (RunAssets.Busy(path)) { plan.Busy++;continue; }
                PackedScene scene=ResourceLoader.HasCached(path)
                    ? ResourceLoader.GetCachedRef(path) as PackedScene : ResourceLoader.Load<PackedScene>(path);
                string file=Manifest(scene);
                if (!RunAssets.IsPath(file,root) || !file.EndsWith(".json", StringComparison.Ordinal) || !seen.Add(file)) continue;
                using (var stream = Godot.FileAccess.Open(file, Godot.FileAccess.ModeFlags.Read)) {
                    if (stream == null || stream.GetLength() > 2097152) continue;
                    using (var json = JsonDocument.Parse(stream.GetAsText())) {
                        var loaded = enumerate.Invoke(null,new object[]{json.RootElement, root, false}) as IEnumerable<string>;
                        if (loaded == null) continue;
                        foreach (var asset in loaded) {
                            if (paths.Count >= ResourcePlan.MaxPaths || expired()) return;
                            if (!RunAssets.IsPath(asset,root) || !(asset.EndsWith(".tscn",StringComparison.Ordinal) || asset.EndsWith(".tres",StringComparison.Ordinal))) continue;
                            if (ResourceLoader.Exists(asset)) paths.Add(asset);
                        }
                    }
                }
            }
        }
    }
}
