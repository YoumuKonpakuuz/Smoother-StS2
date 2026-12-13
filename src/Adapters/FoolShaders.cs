using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Nodes;

namespace Sts2PerfCompatFix {
    // Draw the skin's own shaders during the opaque character-select transition.
    // The skin still creates its own materials, sets uniforms and owns playback.
    internal static class FoolShaders {
        private const string Scene = "res://scenes/creature_visuals/fool.tscn";
        private const string Core = "res://claude_fool/core.gd";
        private const string CoreHash = "BBA0681BE29E79481EA9A61AFDFEBDBF69E1BE2882ACDC4FC7155F8015E7D7A2";
        private static readonly Dictionary<string, Shader> Effects = new Dictionary<string, Shader>(StringComparer.Ordinal);
        private static readonly List<Shader> Queue = new List<Shader>(28);
        private static readonly List<ShaderMaterial> Scratch = new List<ShaderMaterial>(28);
        private static GDScript _core;
        private static Node _watch;
        private static CanvasLayer _show;
        private static SubViewport _view;
        private static Polygon2D _triangle;
        private static ColorRect _rect;
        private static bool _loading, _failed;
        private static int _next, _attempt, _shared;
        private static long _start;

        internal static void Begin() {
            if (_failed || _loading || _core != null || System.Environment.GetEnvironmentVariable("STS2_FOOL_SHADERS") == "0") return;
            _start = Stopwatch.GetTimestamp();
            _attempt = _next = _shared = 0;
            _loading = true;
        }

        internal static void Tick() {
            if (!_loading && _watch == null) return;
            try {
                if (_loading) {
                    NGame game = NGame.Instance;
                    if (game == null || game.CurrentRunNode != null || !game.Transition.InTransition ||
                        !game.Transition.Visible || Stopwatch.GetElapsedTime(_start).TotalSeconds > 5) {
                        Finish();
                        return;
                    }
                    if (_view == null) {
                        if (_attempt++ % 5 != 0 || !ResourceLoader.HasCached(Scene)) return;
                        if (!Prepare(game)) { EndRun(); return; }
                    }
                    if (_next == Queue.Count) { Finish(); return; }
                    var material = new ShaderMaterial { Shader = Queue[_next++] };
                    Scratch.Add(material);
                    _triangle.Material = material;
                    _rect.Material = material;
                    _view.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
                } else ShareOnce();
            } catch (Exception e) {
                _failed = true;
                Diagnostics.EnqueueNote("FOOL_SHADERS_SKIPPED " + e.GetType().Name);
                EndRun();
            }
        }

        private static bool Prepare(NGame game) {
            PackedScene scene = ResourceLoader.Load<PackedScene>(Scene);
            if (scene == null) return false;
            var scripts = new Dictionary<string, GDScript>();
            using (SceneState state = scene.GetState()) {
                for (int i = 0; i < state.GetNodeCount(); i++) {
                    string name = state.GetNodeName(i).ToString();
                    if (!name.StartsWith("Claude", StringComparison.Ordinal)) continue;
                    for (int j = 0; j < state.GetNodePropertyCount(i); j++) {
                        if (state.GetNodePropertyName(i,j).ToString() != "script") continue;
                        using (Variant v = state.GetNodePropertyValue(i,j)) {
                            GDScript s = v.AsGodotObject() as GDScript;
                            if (s != null) scripts[name] = s;
                        }
                    }
                }
            }
            GDScript watch, show;
            if (!scripts.TryGetValue("ClaudeKillWatch", out watch) || !FoolFilmReuse.Matches(watch, FoolFilmReuse.WatchHash) ||
                !scripts.TryGetValue("ClaudeKillShow", out show) || !FoolFilmReuse.Matches(show, FoolFilmReuse.ShowHash)) return false;
            using (Variant on = watch.Call("on", "preload")) if (!on.AsBool()) return false;
            _core = ResourceLoader.Load<GDScript>(Core);
            if (!FoolFilmReuse.Matches(_core, CoreHash)) return false;
            foreach (var entry in scripts) {
                string name = entry.Key;
                if (name != "ClaudeFx" && name != "ClaudeCutin" && name != "ClaudeCombatUi" &&
                    name != "ClaudeCardInk" && name != "ClaudeCombatLife" && name != "ClaudeKillShow") continue;
                AddConstants(entry.Value, name == "ClaudeKillShow");
            }
            if (Queue.Count == 0) return false;
            _view = new SubViewport {
                Name = "SmootherShaderWarmup", Disable3D = true, GuiDisableInput = true,
                TransparentBg = true, Size = new Vector2I(8,8), UseHdr2D = game.GetViewport().UseHdr2D,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled
            };
            _rect = new ColorRect { Size = new Vector2(8,8), MouseFilter = Control.MouseFilterEnum.Ignore };
            _triangle = new Polygon2D {
                Polygon = new Vector2[] { Vector2.Zero, new Vector2(8,0), new Vector2(0,8) },
                UV = new Vector2[] { Vector2.Zero, Vector2.Right, Vector2.Down }
            };
            _view.AddChild(_rect);
            _view.AddChild(_triangle);
            game.AddChild(_view, false, Node.InternalMode.Back);
            return true;
        }

        private static void AddConstants(GDScript script, bool effect) {
            using (var constants = script.GetScriptConstantMap()) {
                foreach (var pair in constants) {
                    if (pair.Value.VariantType != Variant.Type.String) continue;
                    string id = pair.Key.ToString();
                    if (id == "FLAT_CODE" || id == "WARM_CODE" || (effect && id == "NO_LIGHT")) continue;
                    string code = pair.Value.AsString();
                    if (!code.Contains("shader_type canvas_item")) continue;
                    if (effect) {
                        code = code.Replace("//COMMON", constants["COMMON"].AsString()).Replace("//THINGS", constants["THINGS"].AsString());
                        if (Effects.ContainsKey(code)) continue;
                        var shader = new Shader { Code = code };
                        Effects.Add(code, shader);
                        Queue.Add(shader);
                    } else {
                        using (Variant s = _core.Call("shader", code)) {
                            var shared = s.AsGodotObject() as Shader;
                            if (shared != null && !Queue.Contains(shared)) Queue.Add(shared);
                        }
                    }
                }
            }
        }

        internal static void Enter(Node watch, CanvasLayer show) {
            if (_failed || Effects.Count == 0) return;
            _watch = watch;
            _show = show;
            _attempt = 0;
        }

        private static void ShareOnce() {
            if (!GodotObject.IsInstanceValid(_watch) || !GodotObject.IsInstanceValid(_show) ||
                !_show.IsInsideTree() || _show.Visible || ++_attempt > 60) { Leave(); return; }
            using (Variant made = _watch.Get("_made")) if (!made.AsBool()) return;
            using (Variant all = _show.Get("mats")) {
                foreach (Variant v in all.AsGodotArray()) {
                    var m = v.AsGodotObject() as ShaderMaterial;
                    if (m == null || m.Shader == null) continue;
                    string code = m.Shader.Code;
                    Shader shared;
                    if (Effects.TryGetValue(code, out shared) && shared != m.Shader && shared.Code == code) {
                        m.Shader = shared;
                        _shared++;
                    }
                }
            }
            Leave();
        }

        private static void Leave() { _watch = null; _show = null; }

        private static void Finish() {
            _loading = false;
            if (GodotObject.IsInstanceValid(_view)) {
                _view.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
                if (_view.IsInsideTree()) _view.QueueFree(); else _view.Free();
            }
            _view = null; _triangle = null; _rect = null;
            foreach (var m in Scratch) m.Dispose();
            Scratch.Clear();
            Queue.Clear();
            if (_next > 0) Diagnostics.EnqueueNote("FOOL_SHADERS drawn=" + _next +
                " elapsed=" + Stopwatch.GetElapsedTime(_start).TotalMilliseconds.ToString("F1"));
        }

        internal static void EndRun() {
            if (_loading) Finish();
            if (_shared > 0) Diagnostics.EnqueueNote("FOOL_SHADERS reused=" + _shared);
            _shared = 0;
            Leave();
            Effects.Clear();
            _core = null;
        }
    }
}
