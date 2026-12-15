using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    // Only during the game's run-loading phase, before room input is enabled.
    // Keep extra references in our own container. Mods can continue to use
    // the very same resource after returning to the menu.
    internal static class RunAssets {
        private const string Key = "RunAssets";
        private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static Godot.Collections.Array _held;

        // Release only our references. In particular, never call Dispose on a
        // font or a scene the resource loader may also have handed to a mod.
        internal static void Release() {
            CombatTextureReuse.Release();
            var held = _held;
            _held = null;
            if (held == null) return;
            try {
                int count = held.Count;
                held.Dispose();
                Diagnostics.EnqueueNote("RunAssets released references=" + count);
            } catch (Exception e) { Diagnostics.EnqueueNote("RunAssets release skipped " + e.GetType().Name); }
        }

        internal static void Install(PatchRegistry registry) {
            if (!CompatConfig.EnableSharedVisualPreload || registry == null || registry.IsAdapterCompleted(Key)) return;
            Type[] args = { typeof(IEnumerable<CharacterModel>), typeof(bool) };
            string error;
            var method = MethodLookup.ResolveNonGenericMethodExact(typeof(PreloadManager), "GetRunAssetPaths",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, true,
                typeof(IEnumerable<string>), args, out error);
            if (method == null) {
                registry.Record(Key,"PreloadManager.GetRunAssetPaths", HookInstallStatus.Unsupported, error);
                return;
            }
            var menu = MethodLookup.ResolveNonGenericMethodExact(typeof(PreloadManager), "LoadCommonAndMainMenuAssets",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly, true,
                typeof(Task), Type.EmptyTypes, out error);
            if (menu == null) {
                registry.Record(Key,"PreloadManager.LoadCommonAndMainMenuAssets", HookInstallStatus.Unsupported, error);
                return;
            }
            var drop = typeof(RunAssets).GetMethod("Release", Members);
            var add = typeof(RunAssets).GetMethod("AfterPaths", Members);
            registry.InstallAdapter(Key, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatchExact(Key, "PreloadManager.LoadCommonAndMainMenuAssets", menu, true,
                    typeof(Task), Type.EmptyTypes, drop, null, null, applied)) return AdapterInstallResult.Failed;
                return registry.TryPatchExact(Key, "PreloadManager.GetRunAssetPaths", method, true, typeof(IEnumerable<string>),
                    args, null, add, null, applied) ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        private static void AfterPaths(IEnumerable<CharacterModel> __0, bool __1, IEnumerable<string> __result) {
            Release();
            var party = __0 as IList<CharacterModel>;
            if (__1 || !PreloadManager.Enabled || __result == null || party == null || party.Count != 1 || party[0] == null) return;
            var hero = party[0];
            if (hero.GetType().Assembly == typeof(CharacterModel).Assembly) return;
            var paths = new HashSet<string>(StringComparer.Ordinal);
            try {
                if (System.Environment.GetEnvironmentVariable("STS2_RUN_FONTS") != "0")
                    AddFonts(hero.GetType().Assembly, paths);
            } catch (Exception e) { Diagnostics.EnqueueNote("RunFonts skip " + e.GetType().Name); }
            int fonts = paths.Count;
            try {
                if (System.Environment.GetEnvironmentVariable("STS2_RUN_STAGES") != "0")
                    AddStages(hero, paths);
            } catch (Exception e) { Diagnostics.EnqueueNote("RunStages skip " + e.GetType().Name + " " + e.Message); }
            // A pack can contain overlapping .tscn and .tres dependency trees.
            // Do not submit these together to the game's parallel loading queue.
            if (paths.Count == 0) return;
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            _held = new Godot.Collections.Array();
            int ready = 0;
            foreach (string path in paths) {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 2000) break;
                try {
                    if (!PreloadManager.Cache.ContainsKey(path)) {
                        var resource = ResourceLoader.Load<Resource>(path);
                        if (resource == null) continue;
                        using (var item = Variant.From(resource)) _held.Add(item);
                    }
                    ready++;
                } catch (Exception e) { Diagnostics.EnqueueNote("RunAssets skip " + e.GetType().Name); }
            }
            Diagnostics.EnqueueNote("RunAssets hero=" + hero.Id.Entry + " fonts=" + fonts + " scenes=" + (paths.Count - fonts) +
                " ready=" + ready + " ms=" + (int)System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        internal static bool IsPath(string value, string root) {
            return value != null && root != null && root.StartsWith("res://",StringComparison.Ordinal)
                && root.EndsWith("/",StringComparison.Ordinal) && value.Length > root.Length && value.Length <= 256
                && value.StartsWith(root, StringComparison.Ordinal) && value.IndexOf('\0') < 0 &&
                !value.Contains("..") && !value.Contains('\\') && value.IndexOf(':',6) < 0 &&
                value[6] != '/' && value.IndexOf("//",6,StringComparison.Ordinal) < 0;
        }

        // Inspect only postfixes from the selected character's own mod, at
        // the card refresh boundary. Do not call the postfix, a card or a getter.
        private static void AddFonts(Assembly owner, HashSet<string> paths) {
            foreach (var target in typeof(NCard).GetMethods(Members | BindingFlags.DeclaredOnly)) {
                if (target.Name != "UpdateVisuals") continue;
                var info = Harmony.GetPatchInfo(target);
                if (info == null) continue;
                foreach (var patch in info.Postfixes) {
                    MethodInfo method = patch.PatchMethod;
                    if (method == null || method.Module.Assembly != owner) continue;
                    var code = PatchProcessor.GetOriginalInstructions(method);
                    for (int i = 3; i < code.Count; ++i) {
                        var call = code[i].operand as MethodInfo;
                        int end = code[i-1].opcode == OpCodes.Conv_I8 ? i-1 : i;
                        if (end < 3) continue;
                        var path = code[end-3].operand as string;
                        if (code[i].opcode != OpCodes.Call || call == null ||
                            call.DeclaringType != typeof(ResourceLoader) || call.Name != "Load" ||
                            !typeof(Font).IsAssignableFrom(call.ReturnType) ||
                            code[end-1].opcode != OpCodes.Ldc_I4_1 || code[end-2].opcode != OpCodes.Ldnull ||
                            code[end-3].opcode != OpCodes.Ldstr || path == null) continue;
                        if (paths.Count < 4 && IsPath(path, "res://") &&
                            (path.EndsWith(".tres",StringComparison.Ordinal) || path.EndsWith(".ttf",StringComparison.Ordinal) ||
                             path.EndsWith(".otf",StringComparison.Ordinal)) &&
                            ResourceLoader.Exists(path)) paths.Add(path);
                    }
                }
            }
        }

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

        private static void AddStages(CharacterModel hero, HashSet<string> paths) {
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
                var type = route.GetType();
                string path = type.GetProperty("Path").GetValue(route) as string;
                if (!IsPath(path,"res://") || !path.EndsWith(".tscn",StringComparison.Ordinal) || !ResourceLoader.Exists(path)) continue;
                var active = type.GetProperty("Enabled").GetValue(route) as Func<Player,bool>;
                if (active == null || !active(player)) continue;
                int slash = path.IndexOf('/',6);
                if (slash <= 6) continue;
                string root = path.Substring(0,slash+1);
                string file = Manifest(ResourceLoader.Load<PackedScene>(path));
                if (!IsPath(file,root) || !file.EndsWith(".json", StringComparison.Ordinal) || !seen.Add(file)) continue;
                using (var stream = Godot.FileAccess.Open(file, Godot.FileAccess.ModeFlags.Read)) {
                    if (stream == null || stream.GetLength() > 2097152) continue;
                    using (var json = JsonDocument.Parse(stream.GetAsText())) {
                        var loaded = enumerate.Invoke(null,new object[]{json.RootElement, root, false}) as IEnumerable<string>;
                        if (loaded == null) continue;
                        foreach (var asset in loaded) {
                            if (paths.Count >= 96) return;
                            if (!IsPath(asset,root) || !(asset.EndsWith(".tscn",StringComparison.Ordinal) || asset.EndsWith(".tres",StringComparison.Ordinal))) continue;
                            if (ResourceLoader.Exists(asset)) paths.Add(asset);
                        }
                    }
                }
            }
        }
    }
}
