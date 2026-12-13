using System;
using System.Security.Cryptography;
using System.Text;
using Godot;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    // ClaudeFool 1.0.0 builds the idle kill animation from act-wide assets.
    // Keep one complete, never-shown presentation for the same run and act.
    // Its watcher, combat state and scene references always belong to the new room.
    internal sealed class FoolFilmReuse {
        internal const string WatchHash = "7211C6C24DED8CDFDFDA2A08BEF046228795541F9F0443E88D18749CB3CBEFC3";
        internal const string ShowHash = "2C37111785496C7AC0C42FE9FE3D97E2D8F896D86542BEC7B9F857BE36FBD0AB";
        private static Node _run;
        private static CanvasLayer _idle;
        private static string _act;
        private static int _saved, _reused, _freed, _errors;
        private readonly Node _parent, _watch;
        private CanvasLayer _show;
        private bool _used;

        internal static void Bind(Node actor) {
            if (_errors != 0) return;
            try {
                var net = RunManager.Instance.NetService;
                if (net == null || net.Type != NetGameType.Singleplayer) return;
                Node run = NGame.Instance.CurrentRunNode;
                if (!Alive(run) || !run.IsAncestorOf(actor)) return;
                Node parent = actor.GetParent();
                var show = parent.GetNodeOrNull<CanvasLayer>("ClaudeKillShow");
                var watch = parent.GetNodeOrNull<Node>("ClaudeKillWatch");
                if (!Known(watch, WatchHash) || !Known(show, ShowHash) || show.Visible) return;
                if (_run != run) {
                    Clear();
                    _run = run;
                    _run.TreeExited += Clear;
                }
                if (System.Environment.GetEnvironmentVariable("STS2_FOOL_FILM_REUSE") == "0") {
                    FoolShaders.Enter(watch, show);
                    return;
                }
                new FoolFilmReuse(parent, watch, show);
            } catch (Exception ex) { Fail(ex); }
        }

        private FoolFilmReuse(Node parent, Node watch, CanvasLayer show) {
            _parent = parent;
            _watch = watch;
            _show = show;
            // Bind is already deferred until the HUD and all siblings are ready.
            if (_idle != null && CanReuse()) Exchange();
            else {
                Drop();
                FoolShaders.Enter(watch, show);
            }
            _show.VisibilityChanged += MarkUsed;
            _parent.TreeExited += Retire;
        }

        private void MarkUsed() { _used = true; }

        private static bool Alive(Node node) {
            return GodotObject.IsInstanceValid(node) && !node.IsQueuedForDeletion();
        }

        private static bool Known(Node node, string expected) {
            if (!Alive(node)) return false;
            using (Variant v = node.GetScript()) {
                var script = v.AsGodotObject() as GDScript;
                return Matches(script, expected);
            }
        }

        internal static bool Matches(GDScript script, string expected) {
            return script != null && Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script.SourceCode))) == expected;
        }

        private static bool Flag(Node node, string key) {
            using (Variant v = node.Get(key)) return v.AsBool();
        }

        private static bool Idle(CanvasLayer layer) {
            using (Variant v = layer.Get("state")) return v.VariantType == Variant.Type.Int && v.AsInt32() == 0;
        }

        private static Node Ref(Node node, string key) {
            using (Variant v = node.Get(key)) return v.AsGodotObject() as Node;
        }

        private bool Current() {
            return !Diagnostics.IsShuttingDown && Alive(_run) && _run.IsInsideTree() &&
                Alive(_watch) && _watch.GetParent() == _parent && Alive(_show) &&
                _show.GetParent() == _parent && !_show.Visible && !_used &&
                Ref(_watch, "_show") == _show && !Flag(_watch, "_busy");
        }

        // TreeExited on the parent runs after the last child has left the
        // tree. The parent is then free to release its child. A reparenting
        // into the game-over screen must leave the original show in place.
        private void Retire() {
            try {
                _parent.TreeExited -= Retire;
                if (GodotObject.IsInstanceValid(_show)) _show.VisibilityChanged -= MarkUsed;
                if (!RunManager.Instance.IsChangingRooms || _idle != null || !Current() ||
                    _show.IsInsideTree() || !Flag(_watch, "_made") || Flag(_watch, "_unreal") ||
                    !Idle(_show) || !Alive(Ref(_show, "_root"))) return;
                var over = new Callable(_watch, "_over");
                if (!_show.IsConnected("finished", over) || _show.GetSignalConnectionList("finished").Count != 1) return;
                string act;
                using (Variant val = _watch.Get("_act")) act = val.AsString();
                _parent.RemoveChild(_show);
                if (_show.GetParent() != null) return;
                _idle = _show;
                _act = act;
                _saved++;
                _show.Disconnect("finished", over);
                _watch.Set("_show", default(Variant));
            } catch (Exception ex) { Fail(ex); }
        }

        private bool CanReuse() {
            if (!Current() || !_show.IsInsideTree() || !Alive(_idle) || _idle.GetParent() != null || _idle.Visible ||
                !Known(_idle, ShowHash) ||
                !Alive(Ref(_idle, "_root")) || !Idle(_idle) || _show.GetChildCount() != 0 ||
                _show.GetIncomingConnections().Count != 0 || _show.HasConnections("finished") ||
                Flag(_watch, "_made") || Flag(_watch, "_warm_listed")) return false;
            using (Variant on = _watch.Call("on", "preload")) if (!on.AsBool()) return false;
            using (Variant on = _watch.Call("on", "kill_show")) if (!on.AsBool()) return false;
            using (Variant instant = _watch.Call("_instant")) if (instant.AsBool()) return false;
            // Use the skin's own act lookup. The background may differ from the run model.
            Node scene = _parent.FindParent("CombatSceneContainer");
            if (!Alive(scene) || scene.GetNodeOrNull<Node>("EnemyContainer") == null) return false;
            if (!Flag(_watch, "_looked")) _watch.Call("_find");
            if (Flag(_watch, "_unreal") || Ref(_watch, "_scene") != scene) return false;
            using (Variant act = _watch.Call("_act_of_scene")) return _act == act.AsString();
        }

        private void Exchange() {
            CanvasLayer fresh = _show;
            int index = fresh.GetIndex();
            Node owner = fresh.Owner;
            var over = new Callable(_watch, "_over");
            string oldAct;
            using (Variant v = _watch.Get("_act")) oldAct = v.AsString();
            _parent.RemoveChild(fresh);
            if (fresh.GetParent() != null) throw new InvalidOperationException("detach");
            try {
                _parent.AddChild(_idle);
                if (_idle.GetParent() != _parent || _idle.Name != fresh.Name)
                    throw new InvalidOperationException("attach");
                _parent.MoveChild(_idle, index);
                _idle.Owner = owner;
                if (_idle.Owner != owner || _idle.GetIndex() != index) throw new InvalidOperationException("layout");
                if (_idle.Connect("finished", over) != Error.Ok) throw new InvalidOperationException("finished");
                _watch.Set("_show", _idle);
                _watch.Set("_act", _act);
                _watch.Set("_made", true);
                if (Ref(_watch, "_show") != _idle || !Flag(_watch, "_made"))
                    throw new InvalidOperationException("watch");
            } catch {
                if (_idle.IsConnected("finished", over)) _idle.Disconnect("finished", over);
                if (_idle.GetParent() == _parent) _parent.RemoveChild(_idle);
                _parent.AddChild(fresh);
                _parent.MoveChild(fresh, index);
                fresh.Owner = owner;
                _watch.Set("_show", fresh);
                _watch.Set("_act", oldAct);
                _watch.Set("_made", false);
                throw;
            }
            _show = _idle;
            _idle = null;
            _act = null;
            _reused++;
            fresh.QueueFree();
        }

        private static void Drop() {
            var old = _idle;
            _act = null;
            _idle = null;
            if (Alive(old) && old.GetParent() == null) { old.Free(); _freed++; }
        }

        private static void Fail(Exception ex) {
            _errors++;
            Diagnostics.EnqueueNote("FOOL_FILMS_SKIPPED " + ex.GetType().Name);
            Clear();
        }

        private static void Clear() {
            if (_run != null) FoolShaders.EndRun();
            if (GodotObject.IsInstanceValid(_run)) _run.TreeExited -= Clear;
            _run = null;
            Drop();
        }

        internal static void Shutdown() {
            if (_run == null) FoolShaders.EndRun();
            Clear();
            if (_saved != 0 || _errors != 0)
                GD.Print("[Sts2PerfCompatFix] FoolShows[saved=" + _saved + ",reused=" + _reused +
                    ",freed=" + _freed + ",errors=" + _errors + "]");
        }
    }
}
