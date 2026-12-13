using System;
using System.Security.Cryptography;
using System.Text;
using Godot;

namespace Sts2PerfCompatFix {
    // ClaudeFool 1.0.0 spends >= 1.5 ms per idle tick speculatively baking
    // animation variants. Keep the skin's priority pass at full speed.
    // Delay only the remaining poses, using its own idle-time countdown.
    internal static class FoolWarmPacing {
        private const string SourceHash = "B3FF3014D0E0FA90772BBF3C76DCA9A3CD8C37C065C1C43EFF0CB8E45A31E486";
        private const double Interval = 0.065;
        private static Node _actor;
        private static StringName _wait, _step, _strike;
        private static ulong _verified;
        private static int _owners, _paced, _released, _failures;

        // _r3c_warm covers strike. _r3b_warm handles the next 983 positions.
        // Both can rewind on a new aim or melody. Check current values.
        internal static bool CanSpace(double remaining, int step, int strike) {
            return remaining <= 0 && step >= 983 && strike >= 178;
        }

        internal static void Find(Control hud) {
            if (_actor != null) return;
            try {
                if (!GodotObject.IsInstanceValid(hud) || !hud.IsInsideTree()) return;
                Node allies = hud.GetNodeOrNull<Node>("../../CombatSceneContainer/AllyContainer");
                if (allies == null || allies.GetChildCount() != 1) return;
                Node actor = allies.GetChild(0).GetNodeOrNull<Node>("Fool/ClaudeAct");
                if (actor == null) return;
                using (Variant value = actor.GetScript()) {
                    GDScript script = value.AsGodotObject() as GDScript;
                    if (script == null || script.ResourcePath != "res://scenes/creature_visuals/fool.tscn::GDScript_claudeact") return;
                    if (_verified != script.GetInstanceId()) {
                        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script.SourceCode))) != SourceHash) return;
                        _verified = script.GetInstanceId();
                    }
                }
                FoolFilmReuse.Bind(actor);
                if (System.Environment.GetEnvironmentVariable("STS2_FOOL_WARM_PACING") == "0") return;
                _wait = new StringName("_warm_wait");
                _step = new StringName("_warm_at");
                _strike = new StringName("_r3c_warm_i");
                _actor = actor;
                _owners++;
                actor.TreeExited += Release;
                actor.ScriptChanged += Release;
            } catch (Exception ex) { Fail(ex); }
        }

        internal static void Tick() {
            if (_actor == null) return;
            try {
                using (Variant wait = _actor.Get(_wait)) {
                    if (wait.VariantType != Variant.Type.Float || wait.AsDouble() > 0) return;
                    using (Variant step = _actor.Get(_step))
                    using (Variant strike = _actor.Get(_strike)) {
                        if (!CanSpace(wait.AsDouble(), step.AsInt32(), strike.AsInt32())) return;
                    }
                }
                _actor.Set(_wait, Interval);
                _paced++;
            } catch (Exception ex) { Fail(ex); }
        }

        private static void Release() {
            Node last = _actor;
            _actor = null;
            if (_wait != null) { _wait.Dispose(); _wait = null; }
            if (_step != null) { _step.Dispose(); _step = null; }
            if (_strike != null) { _strike.Dispose(); _strike = null; }
            if (last == null) return;
            _released++;
            if (GodotObject.IsInstanceValid(last)) {
                last.TreeExited -= Release;
                last.ScriptChanged -= Release;
            }
        }

        private static void Fail(Exception ex) {
            _failures++;
            Release();
            Diagnostics.EnqueueNote("FOOL_WARM_SKIPPED " + ex.GetType().Name);
        }

        internal static void Shutdown() {
            Release();
            if (_owners != 0 || _failures != 0)
                GD.Print("[Sts2PerfCompatFix] FoolWarm[delay=" + (int)(Interval * 1000) + ",owners=" + _owners +
                    ",returned=" + _released + ",paced=" + _paced + ",errors=" + _failures + "]");
        }
    }
}
