using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using ListenerList = System.Collections.Generic.List<MegaCrit.Sts2.Core.Models.AbstractModel>;

namespace Sts2PerfCompatFix {
    // The game's iterator builds one local listener snapshot, then enumerates it across yields.
    // A private list is reusable only after MoveNext has exhausted it. Disposal, exceptions,
    // abandoned iterators and nested iterations never publish a live list to the slot.
    internal static class ListenerSnapshotPool {
        // The slot can never accept a plain list supplied by another patch.
        private sealed class OwnedSnapshot : ListenerList {
            internal OwnedSnapshot(int capacity) : base(capacity) {}
        }

        [ThreadStatic] private static OwnedSnapshot _free;
        private const int MaxCapacity = 512;
        private static readonly AccessTools.StructFieldRef<ListenerList.Enumerator, ListenerList> Owner = TryBind();
        internal static bool Enabled;
        [ThreadStatic] internal static int Hits, Misses;

        private static AccessTools.StructFieldRef<ListenerList.Enumerator, ListenerList> TryBind() {
            try {
                var read = AccessTools.StructFieldRefAccess<ListenerList.Enumerator, ListenerList>("_list");
                var sample = new ListenerList(1);
                var iter = sample.GetEnumerator();
                if (object.ReferenceEquals(read(ref iter), sample)) return read;
            } catch (Exception) {}
            return null;
        }

        public static ListenerList Rent(int capacity) {
            if (capacity < 0 || capacity > MaxCapacity) return new ListenerList(capacity);
            OwnedSnapshot list = _free;
            if (list == null) {
                Misses++;
                return new OwnedSnapshot(capacity);
            }
            _free = null;
            Hits++;
            list.EnsureCapacity(capacity);
            return list;
        }

        public static bool Advance(ref ListenerList.Enumerator enumerator) {
            if (enumerator.MoveNext()) return true;
            if (_free == null && Owner != null) {
                OwnedSnapshot list = Owner(ref enumerator) as OwnedSnapshot;
                if (list != null && list.Capacity <= MaxCapacity) {
                    list.Clear();
                    _free = list;
                }
            }
            return false;
        }

        internal static bool TryApply(List<CodeInstruction> original, MethodBase target, List<CodeInstruction> code) {
            // A transpiler can change ownership after this one runs. Prefer the capacity
            // rewrite alone when another mod patches the private iterator body.
            Patches patches = Harmony.GetPatchInfo(target);
            if (patches != null) {
                foreach (Patch patch in patches.Transpilers) {
                    if (patch.PatchMethod.DeclaringType != typeof(CombatStateHookCapacityAdapter)) return false;
                }
            }
            if (Owner == null) return false;
            string fingerprint = IlGuardHelper.ComputeCanonicalIlFingerprint(original, target.DeclaringType);
            // Only this method's measured ownership pattern is required. Other game
            // versions still get the independent capacity optimization on a mismatch.
            if (fingerprint != "9815854C5ED0AF9274EC4C08CFCA17F17289A44920C4E4CBB542DD13FBE0250F") return false;
            ConstructorInfo ctor = typeof(ListenerList).GetConstructor(new Type[] { typeof(int) });
            MethodInfo move = typeof(ListenerList.Enumerator).GetMethod("MoveNext", Type.EmptyTypes);
            int rent = code.FindIndex(ci => ci.opcode == OpCodes.Newobj && object.Equals(ci.operand, ctor));
            int advance = code.FindIndex(ci => ci.Calls(move));
            if (rent < 0 || advance <= rent) return false;
            code[rent].opcode = OpCodes.Call;
            code[rent].operand = typeof(ListenerSnapshotPool).GetMethod("Rent");
            code[advance].operand = typeof(ListenerSnapshotPool).GetMethod("Advance");
            return true;
        }
    }
}
