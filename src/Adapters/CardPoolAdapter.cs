using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Pooling;
using SignalInfo = Godot.Collections.Dictionary;

namespace Sts2PerfCompatFix {
    // A hand card has about 30 descendants. For an empty Control the game
    // otherwise marshals every signal and a separate array for each one.
    internal static class CardPoolAdapter {
        private const string Key = "CardPool";
        private static readonly Dictionary<string, StringName[]> Signals = new Dictionary<string, StringName[]>();
        internal static int Empty;
        private static bool _disabled;
        internal static readonly MethodInfo Entry = typeof(NodePool).GetMethod("Free", 0, new Type[] { typeof(IPoolable) });
        internal static readonly MethodInfo ViaInterface = AccessTools.DeclaredMethod(typeof(NodePool<NCard>), typeof(INodePool).FullName + ".Free");
        internal static readonly MethodInfo ReturnCard = AccessTools.DeclaredMethod(typeof(NodePool<NCard>), "Free", new Type[] { typeof(NCard) });
        internal static readonly MethodInfo ClearSignals = AccessTools.DeclaredMethod(typeof(NodePool<NCard>), "DisconnectIncomingAndOutgoingSignals", new Type[] { typeof(Node) });

        internal static bool MatchesGame() {
            return IlGuardHelper.MatchesBody(ViaInterface, "3279359232F0AE113A58B241DE30FA34A73AC26F3505026A54C315F7AB8372F9") &&
                IlGuardHelper.MatchesBody(ReturnCard, "86EFC54669F74045CBB7731FD3D554C5F5E665FF0ABD548123DC1381FCF02EA8") &&
                IlGuardHelper.MatchesBody(ClearSignals, "D3636534FF78A7A1FEB49442BF5701AE8EF2C460E74EA6516BB0B8ED2098AC79");
        }

        internal static bool Unclaimed() {
            try {
                return Harmony.GetPatchInfo(ViaInterface) == null && Harmony.GetPatchInfo(ReturnCard) == null &&
                    Harmony.GetPatchInfo(ClearSignals) == null;
            } catch (Exception) {
                _disabled = true;
                return false;
            }
        }

        internal static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableCardPoolSignals || registry == null || registry.IsAdapterCompleted(Key)) return;
            if (Entry == null || !MatchesGame() || !Unclaimed()) {
                registry.Record(Key, "NCard", HookInstallStatus.Unsupported, "Card pool changed or patched");
                return;
            }
            registry.InstallAdapter(Key, delegate(List<AppliedHarmonyPatch> applied) {
                // Patch only the dispatch site. Generic hooks are shared between
                // pools and may be missed by direct calls. Both local copies
                // retain the game's control flow, including incoming signals.
                Harmony.ReversePatch(ClearSignals, new HarmonyMethod(Hook("Clear")), Hook("RewriteClear"));
                Harmony.ReversePatch(ReturnCard, new HarmonyMethod(Hook("Return")), Hook("RewriteReturn"));
                return registry.TryTranspile(Key, "NodePool.Free", Entry, Hook("Route"), applied)
                    ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        private static MethodInfo Hook(string name) {
            return AccessTools.DeclaredMethod(typeof(CardPoolAdapter), name);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Return(NodePool<NCard> pool, NCard card) { throw new NotSupportedException(); }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Clear(NodePool<NCard> pool, Node node) { throw new NotSupportedException(); }

        [HarmonyPriority(Priority.Last)]
        internal static IEnumerable<CodeInstruction> Route(IEnumerable<CodeInstruction> instructions) {
            var code = new List<CodeInstruction>(instructions);
            var free = AccessTools.DeclaredMethod(typeof(INodePool), "Free");
            int i = code.FindIndex(x => x.Calls(free));
            if (i < 0 || i != code.FindLastIndex(x => x.Calls(free))) return code;
            code[i].opcode = OpCodes.Call;
            code[i].operand = Hook("Dispatch");
            return code;
        }

        internal static List<CodeInstruction> RewriteReturn(IEnumerable<CodeInstruction> instructions) {
            return RewriteCall(instructions, "ClearBatch");
        }

        private static List<CodeInstruction> RewriteCall(IEnumerable<CodeInstruction> instructions, string hook) {
            var code = new List<CodeInstruction>(instructions);
            int i = code.FindIndex(x => x.Calls(ClearSignals));
            if (i < 0 || i != code.FindLastIndex(x => x.Calls(ClearSignals))) throw new InvalidOperationException("Card cleanup call changed");
            code[i].operand = Hook(hook);
            return code;
        }

        internal static IEnumerable<CodeInstruction> RewriteClear(IEnumerable<CodeInstruction> instructions) {
            var code = RewriteCall(instructions, "Clear");
            var from = AccessTools.DeclaredMethod(typeof(GodotObject), "GetSignalList");
            int i = code.FindIndex(x => x.Calls(from));
            var next = i >= 0 && i + 1 < code.Count ? code[i + 1].operand as MethodInfo : null;
            if (next == null || next.Name != "GetEnumerator" || next.ReturnType != typeof(IEnumerator<SignalInfo>) ||
                code[i + 1].labels.Count != 0 || code[i + 1].blocks.Count != 0) throw new InvalidOperationException("Signal iterator changed");
            code[i].opcode = OpCodes.Call;
            code[i].operand = Hook("Outgoing");
            code[i + 1].opcode = OpCodes.Nop;
            code[i + 1].operand = null;
            return code;
        }

        public static void Dispatch(INodePool pool, IPoolable item) {
            // Reverse patches do not inherit late patches. Yield before any
            // side effect. Never retry a partially completed pool operation.
            if (!_disabled && item != null && item.GetType() == typeof(NCard) && pool.GetType() == typeof(NodePool<NCard>) &&
                System.Environment.CurrentManagedThreadId == Diagnostics.MainThreadId && Unclaimed()) {
                Return((NodePool<NCard>)pool, (NCard)item);
                return;
            }
            pool.Free(item);
        }

        // The engine builds a dictionary per signal, even for a completely
        // disconnected control. For a detached card only, read the counts
        // in parallel. Each worker owns and disposes its own temporary list.
        // Do not cache a node's count across uses. AddUserSignal is dynamic.
        private struct Probe {
            internal Node Node;
            internal int Count;
        }
        private static readonly Probe[] Checks = new Probe[64];
        private static readonly ParallelOptions Options = new ParallelOptions {
            MaxDegreeOfParallelism = 4, TaskScheduler = TaskScheduler.Default
        };
        private static readonly MethodInfo SignalList = typeof(GodotObject).GetMethod("GetSignalList", Type.EmptyTypes);
        private static bool _sequential = System.Environment.ProcessorCount < 4 ||
            System.Environment.GetEnvironmentVariable("STS2_CARD_PREFETCH") == "0";
        private static int _size, _cursor;
        internal static int Batches;

        private static void Gather(Node node) {
            if (_size == Checks.Length) return;
            Assembly assembly = node.GetType().Assembly;
            bool game = assembly == typeof(NCard).Assembly;
            if (game || assembly == typeof(Node).Assembly) {
                using (Variant script = node.GetScript()) {
                    if (script.VariantType == Variant.Type.Nil || (game && script.AsGodotObject() is CSharpScript)) {
                        Checks[_size++].Node = node;
                    }
                }
            }
            int children = node.GetChildCount();
            for (int i = 0; i < children && _size < Checks.Length; ++i) Gather(node.GetChild(i));
        }

        private static void ReadCount(int i) {
            var list = Checks[i].Node.GetSignalList();
            try { Checks[i].Count = list.Count; }
            finally { ((Godot.Collections.Array)list).Dispose(); }
        }

        // Called once, after the original pool ownership check. Recursion,
        // connection checks and disconnects keep the game's main-thread order.
        private static void ClearBatch(NodePool<NCard> pool, Node node) {
            if (_sequential || node.IsInsideTree() || _size != 0) { Clear(pool, node); return; }
            try {
                try {
                    if (SignalList != null && Harmony.GetPatchInfo(SignalList) == null) Gather(node);
                    if (_size < 12) _cursor = _size;
                    else {
                        Parallel.For(0, _size, Options, ReadCount);
                        Batches++;
                    }
                } catch (Exception e) {
                    _cursor = _size;
                    _sequential = true;
                    Diagnostics.EnqueueNote("CardPool using serial reads " + e.GetType().Name);
                }
                Clear(pool, node);
            } finally {
                System.Array.Clear(Checks, 0, _size);
                _cursor = _size = 0;
            }
        }

        public static IEnumerator<SignalInfo> Outgoing(GodotObject node) {
            bool prepared = _cursor < _size && ReferenceEquals(node, Checks[_cursor].Node);
            var all = prepared ? null : node.GetSignalList();
            int count = prepared ? Checks[_cursor++].Count : all.Count;
            try {
                string type = node.GetClass();
                StringName[] names;
                if (!Signals.TryGetValue(type, out names)) {
                    using (var cls = new StringName(type))
                    using (var key = Variant.CreateFrom("name")) {
                        var native = ClassDB.ClassGetSignalList(cls, false);
                        names = new StringName[native.Count];
                        for (int i = 0; i < names.Length; i++) names[i] = native[i][key].AsStringName();
                        Signals.Add(type, names);
                    }
                }
                // Godot lists script, native and user signals. Extra signals
                // or any outgoing connection require the original enumerator.
                if (count != names.Length) return (all ?? node.GetSignalList()).GetEnumerator();
                foreach (StringName name in names) if (node.HasConnections(name)) return (all ?? node.GetSignalList()).GetEnumerator();
            } catch (Exception) {
                _disabled = true;
                return (all ?? node.GetSignalList()).GetEnumerator();
            }
            Empty++;
            if (all != null) ((Godot.Collections.Array)all).Dispose();
            return System.Linq.Enumerable.Empty<SignalInfo>().GetEnumerator();
        }
    }
}
