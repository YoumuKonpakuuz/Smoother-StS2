using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;

namespace Sts2PerfCompatFix {
    // MegaLabel.AdjustFontSize owns a scratch paragraph. Keep the public
    // measurement helpers untouched: other callers may inspect their paragraph.
    internal static class LabelMetrics {
        private const string Key = "LabelMetrics";
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        private static int _seen, _hit, _mismatch, _revision;
        private static readonly bool Verify = System.Environment.GetEnvironmentVariable("STS2_LABEL_METRICS") == "verify";
        // A font resource can outlive a managed wrapper. Hold its native id,
        // never the font, and disconnect our own signal before the renderer exits.
        private static readonly HashSet<ulong> Watched = new HashSet<ulong>();
        private static bool _stopped;
        private static MethodInfo _measure;
        private static void Changed() { Interlocked.Increment(ref _revision); }
        private struct Slot {
            internal ulong Frame, Font;
            internal string Text;
            internal Vector2 Size;
            internal int SizePx, Revision;
            internal float Spacing;
            internal bool Wrap, Result;
        }
        private static readonly Slot[] Slots = new Slot[2048];
        private static readonly Type[] Args = { typeof(TextParagraph), typeof(string), typeof(Font),
            typeof(int), typeof(float), typeof(bool), typeof(Vector2) };
        internal static void Install(PatchRegistry registry) {
            if (!CompatConfig.EnableCardLabelColors || registry.IsAdapterCompleted(Key) ||
                System.Environment.GetEnvironmentVariable("STS2_LABEL_METRICS") == "0") return;
            string error;
            var method = MethodLookup.ResolveNonGenericMethodExact(typeof(MegaLabel), "AdjustFontSize",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, false, typeof(void), Type.EmptyTypes, out error);
            if (method == null) return;
            _measure = MethodLookup.ResolveNonGenericMethodExact(typeof(MegaLabelHelper), "IsTooBig",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly, true, typeof(bool), Args, out error);
            if (_measure == null || Harmony.GetPatchInfo(_measure) != null) return;
            registry.InstallAdapter(Key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryTranspile(Key, "MegaLabel.AdjustFontSize", method,
                    typeof(LabelMetrics).GetMethod("UseCache",Static), applied) ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        private static IEnumerable<CodeInstruction> UseCache(IEnumerable<CodeInstruction> instructions) {
            var cached = typeof(LabelMetrics).GetMethod("TooBig", Static);
            foreach (var code in instructions) {
                if (code.Calls(_measure)) code.operand = cached;
                yield return code;
            }
        }

        private static bool TooBig(TextParagraph scratch, string text, Font font, int px, float spacing, bool wrap, Vector2 size) {
            if (_stopped || text == null || text.Length > 160 || font == null)
                return MegaLabelHelper.IsTooBig(scratch,text,font,px,spacing,wrap,size);
            if (System.Threading.Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId)
                return MegaLabelHelper.IsTooBig(scratch,text,font,px,spacing,wrap,size);
            ulong id = font.GetInstanceId();
            if (!Watched.Contains(id)) {
                if (Watched.Count >= Slots.Length || font.Connect(Resource.SignalName.Changed, Callable.From(Changed)) != Error.Ok)
                    return MegaLabelHelper.IsTooBig(scratch,text,font,px,spacing,wrap,size);
                Watched.Add(id);
            }
            ++_seen;
            int revision = Volatile.Read(ref _revision);
            ulong frame = Engine.GetProcessFrames();
            int index = HashCode.Combine(text,id,px,spacing,wrap,size) & (Slots.Length - 1);
            Slot s = Slots[index];
            if (s.Frame == frame && s.Revision == revision && s.Font == id &&
                s.SizePx == px && s.Spacing == spacing && s.Wrap == wrap && s.Size == size && s.Text == text) {
                _hit++;
                if (!Verify) return s.Result;
                bool measured = MegaLabelHelper.IsTooBig(scratch,text,font,px,spacing,wrap,size);
                if (measured != s.Result) _mismatch++;
                return measured;
            }
            bool answer = MegaLabelHelper.IsTooBig(scratch,text,font,px,spacing,wrap,size);
            Slots[index] = new Slot { Frame = frame, Revision = revision, Font = id, Text = text, SizePx = px, Spacing = spacing, Wrap = wrap, Size = size, Result = answer };
            return answer;
        }
        internal static void Shutdown() {
            _stopped = true;
            int detached = 0, errors = 0;
            foreach (ulong id in Watched) {
                try {
                    var font = GodotObject.InstanceFromId(id) as Font;
                    if (!GodotObject.IsInstanceValid(font)) continue;
                    var callback = Callable.From(Changed);
                    if (!font.IsConnected(Resource.SignalName.Changed, callback)) continue;
                    font.Disconnect(Resource.SignalName.Changed, callback);
                    if (font.IsConnected(Resource.SignalName.Changed, callback)) errors++;
                    else detached++;
                } catch (Exception) { errors++; }
            }
            Diagnostics.EnqueueNote("LabelMetrics measures=" + _seen + " reused=" + _hit + " checked=" + Verify +
                " mismatch=" + _mismatch + " watched=" + Watched.Count + " detached=" + detached + " errors=" + errors);
            Watched.Clear();
            Array.Clear(Slots, 0, Slots.Length);
        }
    }
}
