using System;
using System.Collections.Generic;
using Godot;

namespace Sts2PerfCompatFix {
    // Each SpineMesh2D in the verified build only queues redraw in internal
    // process. Retain every actual draw, without sorting each mesh into the
    // per-frame process list. The parent updates the pose and Godot flushes
    // the requested draws only after skeleton and mesh updates are done.
    internal static class SpineMeshGroups {
        private static readonly Dictionary<Node2D, Watch> Live = new Dictionary<Node2D, Watch>();
        private const int MinChildren = 8;
        private static SceneTree _tree;
        private static StringName _sprite, _pose;
        private static int _seen, _adopted, _returned, _peak, _failures, _groups, _hidden, _shown;

        internal static void Attach(SceneTree tree) {
            if (_tree != null || tree == null || !SpinePtrcallPoc.IsVerifiedBypassActive ||
                System.Environment.GetEnvironmentVariable("STS2_SPINE_MESH_GROUPS") == "0") return;
            _sprite = new StringName("SpineSprite");
            _pose = new StringName("world_transforms_changed");
            _tree = tree;
            tree.NodeAdded += Added;
        }
        private static void Added(Node node) {
            if (node == null || node.GetType() != typeof(Node2D)) return;
            Node2D sprite = (Node2D)node;
            if (!sprite.IsClass(_sprite) || sprite.GetClass() != "SpineSprite" || Live.ContainsKey(sprite)) return;
            Watch w = new Watch(sprite);
            Live.Add(sprite, w);
            _seen++;
            w.Connect();
        }
        private static string Summary() {
            return "SpineGroups[enabled=True,sprites=" + _seen + ",live=" + Live.Count +
                ",groups=" + _groups + ",adopted=" + _adopted + ",returned=" + _returned + ",peak=" + _peak +
                ",hidden=" + _hidden + ",shown=" + _shown +
                ",errors=" + _failures + "]";
        }
        internal static void Shutdown() {
            if (_tree == null) return;
            if (GodotObject.IsInstanceValid(_tree)) _tree.NodeAdded -= Added;
            foreach (Watch w in new List<Watch>(Live.Values)) w.Close();
            _tree = null;
            if (_sprite != null) { _sprite.Dispose(); _sprite = null; }
            if (_pose != null) { _pose.Dispose(); _pose = null; }
            GD.Print("[Sts2PerfCompatFix] " + Summary());
        }

        private sealed class Slot {
            internal Node2D Mesh;
            internal Action Exited;
            internal int Index;
        }
        private sealed class Watch {
            private readonly Node2D _node;
            private readonly List<Slot> _slots = new List<Slot>();
            private Callable _handler;
            private bool _linked, _waitingForPose, _pending, _closed;
            internal Watch(Node2D node) { _node = node; }
            internal void Connect() {
                _node.ChildEnteredTree += AddedChild;
                _node.VisibilityChanged += OnVisibility;
                _node.TreeExited += Close;
                Schedule();
            }
            private void OnVisibility() {
                if (_closed || _slots.Count == 0) return;
                // Hiding no longer has an idle pulse to clear old draw commands.
                // On show Godot itself queues each visible child for redraw.
                if (_node.IsVisibleInTree()) { _shown++; return; }
                _hidden++;
                Redraw();
            }
            private void Redraw() {
                for (int i = 0; i < _slots.Count; ++i) _slots[i].Mesh.QueueRedraw();
            }
            private void Pulse(Node2D sprite) {
                if (_closed) return;
                try {
                    if (_waitingForPose) {
                        _waitingForPose = false;
                        Schedule();
                    }
                    if (sprite.IsVisibleInTree()) Redraw();
                } catch (Exception e) {
                    Abort(e);
                }
            }
            private void Schedule() {
                // A batch of children enters the tree before all of their
                // ready notifications. Inspect the rebuilt batch just once.
                if (_pending || _closed) return;
                _pending = true;
                Callable.From(new Action(Collect)).CallDeferred();
            }
            private void AddedChild(Node child) {
                if (child is Node2D) Schedule();
            }
            private static bool Plain(Node2D mesh) {
                if (mesh == null || mesh.GetType() != typeof(Node2D) ||
                    mesh.GetClass() != "SpineMesh2D" || !mesh.IsProcessingInternal() ||
                    mesh.IsProcessing() || mesh.IsPhysicsProcessing() || mesh.IsPhysicsProcessingInternal() ||
                    mesh.ProcessPriority != 0 || mesh.ProcessMode != Node.ProcessModeEnum.Inherit ||
                    mesh.ProcessThreadGroup != Node.ProcessThreadGroupEnum.Inherit || mesh.IsQueuedForDeletion()) return false;
                using (Variant script = mesh.GetScript()) {
                    return script.VariantType == Variant.Type.Nil;
                }
            }
            // The pose signal is emitted on the owning thread. Exclude any
            // subtree that would run managed callbacks on a worker instead.
            private bool Begin() {
                for (Node p = _node; p != null; p = p.GetParent()) {
                    var group = p.ProcessThreadGroup;
                    if (group == Node.ProcessThreadGroupEnum.SubThread) return false;
                    if (group == Node.ProcessThreadGroupEnum.MainThread) break;
                }
                if (!_node.HasSignal(_pose) || _node.IsPhysicsProcessingInternal()) return false;
                using (Variant script = _node.GetScript()) {
                    if (script.VariantType != Variant.Type.Nil) return false;
                }
                _handler = Callable.From<Node2D>(Pulse);
                _linked = _node.Connect(_pose, _handler) == Error.Ok;
                if (!_linked) return false;
                // A mod can advance the pose manually (e.g. a cast shadow).
                // Leave static sprites alone until an actual update is observed.
                _waitingForPose = !_node.IsProcessingInternal();
                return true;
            }
            private bool AlreadyOwned(Node2D mesh, int previous) {
                // An external mod may have enabled an owned mesh again.
                for (int i = 0; i < previous; i++) {
                    if (_slots[i].Mesh == mesh) return true;
                }
                return false;
            }
            private void Collect() {
                _pending = false;
                if (_closed || _waitingForPose || !GodotObject.IsInstanceValid(_node) ||
                    !_node.IsInsideTree() || _node.IsQueuedForDeletion()) return;
                try {
                    int count = _node.GetChildCount(true);
                    if (count < MinChildren && !_linked) return;
                    int previous = _slots.Count;
                    bool hidden = !_node.IsVisibleInTree();
                    for (int i = 0; i < count; ++i) {
                        Node2D mesh = _node.GetChild(i, true) as Node2D;
                        if (!Plain(mesh) || AlreadyOwned(mesh, previous)) continue;
                        if (!_linked && !Begin()) return;
                        if (_waitingForPose) return;
                        if (_slots.Count == 0) _groups++;
                        Slot slot = new Slot { Mesh = mesh };
                        slot.Exited = delegate { MeshExited(slot); };
                        mesh.TreeExited += slot.Exited;
                        slot.Index = _slots.Count;
                        _slots.Add(slot);
                        _adopted++;
                        _peak = Math.Max(_peak, _adopted - _returned);
                        if (hidden) mesh.QueueRedraw();
                        mesh.SetProcessInternal(false);
                    }
                } catch (Exception e) {
                    Abort(e);
                }
            }
            private void Abort(Exception e) {
                _failures++;
                GD.PushWarning("[Sts2PerfCompatFix] Restoring Spine processing: " + e);
                Close();
            }
            // ChildExitingTree is too early: Godot has removed the child from
            // its process list but it can still report IsInsideTree(). Restore
            // only on the child's own TreeExited, or after the parent's exit.
            private void MeshExited(Slot slot) {
                if (_closed || slot.Index >= _slots.Count || _slots[slot.Index] != slot) return;
                _slots.RemoveAt(slot.Index);
                for (int i = slot.Index; i < _slots.Count; ++i) _slots[i].Index = i;
                Resume(slot);
            }
            private static void Resume(Slot s) {
                Node2D mesh = s.Mesh;
                if (GodotObject.IsInstanceValid(mesh)) {
                    mesh.TreeExited -= s.Exited;
                    if (!mesh.IsProcessingInternal()) mesh.SetProcessInternal(true);
                }
                _returned++;
            }
            internal void Close() {
                if (_closed) return;
                _closed = true;
                if (GodotObject.IsInstanceValid(_node)) {
                    _node.ChildEnteredTree -= AddedChild;
                    _node.VisibilityChanged -= OnVisibility;
                    _node.TreeExited -= Close;
                }
                foreach (Slot s in _slots) Resume(s);
                _slots.Clear();
                if (_linked && GodotObject.IsInstanceValid(_node) && _node.IsConnected(_pose, _handler)) {
                    _node.Disconnect(_pose, _handler);
                }
                Live.Remove(_node);
            }
        }
    }
}
