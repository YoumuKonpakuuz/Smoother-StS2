using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    internal static class IlGuardHelper {
        public static bool MethodEquals(MethodInfo a, MethodInfo b) {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.MetadataToken == b.MetadataToken && a.Module == b.Module;
        }

        public static bool FieldEquals(FieldInfo a, FieldInfo b) {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            return a.MetadataToken == b.MetadataToken && a.Module == b.Module;
        }

        public static bool IsCallTo(CodeInstruction ci, OpCode expectedOp, MethodInfo target) {
            if (ci == null || target == null || ci.opcode != expectedOp) return false;
            return MethodEquals(ci.operand as MethodInfo, target);
        }

        public static bool IsFieldAccess(CodeInstruction ci, OpCode expectedOp, FieldInfo target) {
            if (ci == null || target == null || ci.opcode != expectedOp) return false;
            return FieldEquals(ci.operand as FieldInfo, target);
        }

        public static bool IsBranchTo(List<CodeInstruction> il, int srcIdx, OpCode shortOp, OpCode longOp, int targetIdx) {
            if (il == null || srcIdx < 0 || srcIdx >= il.Count || targetIdx < 0 || targetIdx >= il.Count) {
                return false;
            }
            CodeInstruction src = il[srcIdx];
            if (src.opcode != shortOp && src.opcode != longOp) return false;
            if (!(src.operand is Label)) return false;
            Label label = (Label)src.operand;
            List<Label> labels = il[targetIdx].labels;
            return labels != null && labels.Contains(label);
        }

        public static bool IsLdargIndex(CodeInstruction ci, int expectedIndex) {
            if (ci == null) return false;
            return GetLdargIndex(ci) == expectedIndex;
        }

        public static bool IsLdargaIndex(CodeInstruction ci, int expectedIndex) {
            if (ci == null) return false;
            if (ci.opcode != OpCodes.Ldarga_S && ci.opcode != OpCodes.Ldarga) return false;
            return ExtractArgOperandIndex(ci.operand) == expectedIndex;
        }

        public static int GetLdargIndex(CodeInstruction ci) {
            if (ci.opcode == OpCodes.Ldarg_0) return 0;
            if (ci.opcode == OpCodes.Ldarg_1) return 1;
            if (ci.opcode == OpCodes.Ldarg_2) return 2;
            if (ci.opcode == OpCodes.Ldarg_3) return 3;
            if (ci.opcode == OpCodes.Ldarg_S || ci.opcode == OpCodes.Ldarg) {
                return ExtractArgOperandIndex(ci.operand);
            }
            return -1;
        }

        private static int ExtractArgOperandIndex(object operand) {
            ParameterInfo pi = operand as ParameterInfo;
            if (pi != null) return pi.Position;
            if (operand is byte) return (byte)operand;
            if (operand is sbyte) return (sbyte)operand;
            if (operand is short) return (short)operand;
            if (operand is ushort) return (ushort)operand;
            if (operand is int) return (int)operand;
            return -1;
        }

        public static bool IsStlocIndex(CodeInstruction ci, int expectedIndex) {
            if (ci == null) return false;
            int idx = GetStlocIndex(ci);
            return idx == expectedIndex;
        }

        public static bool IsLdlocIndex(CodeInstruction ci, int expectedIndex) {
            if (ci == null) return false;
            int idx = GetLdlocIndex(ci);
            return idx == expectedIndex;
        }

        public static bool IsLdlocaIndex(CodeInstruction ci, int expectedIndex) {
            if (ci == null) return false;
            if (ci.opcode != OpCodes.Ldloca_S && ci.opcode != OpCodes.Ldloca) return false;
            return ExtractLocalOperandIndex(ci.operand) == expectedIndex;
        }

        public static int GetStlocIndex(CodeInstruction ci) {
            if (ci.opcode == OpCodes.Stloc_0) return 0;
            if (ci.opcode == OpCodes.Stloc_1) return 1;
            if (ci.opcode == OpCodes.Stloc_2) return 2;
            if (ci.opcode == OpCodes.Stloc_3) return 3;
            if (ci.opcode == OpCodes.Stloc_S || ci.opcode == OpCodes.Stloc) {
                return ExtractLocalOperandIndex(ci.operand);
            }
            return -1;
        }

        public static int GetLdlocIndex(CodeInstruction ci) {
            if (ci.opcode == OpCodes.Ldloc_0) return 0;
            if (ci.opcode == OpCodes.Ldloc_1) return 1;
            if (ci.opcode == OpCodes.Ldloc_2) return 2;
            if (ci.opcode == OpCodes.Ldloc_3) return 3;
            if (ci.opcode == OpCodes.Ldloc_S || ci.opcode == OpCodes.Ldloc) {
                return ExtractLocalOperandIndex(ci.operand);
            }
            return -1;
        }

        private static int ExtractLocalOperandIndex(object operand) {
            LocalVariableInfo lvi = operand as LocalVariableInfo;
            if (lvi != null) return lvi.LocalIndex;
            LocalBuilder lb = operand as LocalBuilder;
            if (lb != null) return lb.LocalIndex;
            if (operand is byte) return (byte)operand;
            if (operand is sbyte) return (sbyte)operand;
            if (operand is short) return (short)operand;
            if (operand is ushort) return (ushort)operand;
            if (operand is int) return (int)operand;
            return -1;
        }

        public static bool HasBlockType(CodeInstruction ci, ExceptionBlockType blockType) {
            if (ci == null || ci.blocks == null) return false;
            for (int i = 0; i < ci.blocks.Count; i++) {
                if (ci.blocks[i] != null && ci.blocks[i].blockType == blockType) {
                    return true;
                }
            }
            return false;
        }

        public static int CountAllExceptionBlocks(List<CodeInstruction> il) {
            if (il == null) return 0;
            int total = 0;
            for (int i = 0; i < il.Count; i++) {
                if (il[i] != null && il[i].blocks != null) {
                    total += il[i].blocks.Count;
                }
            }
            return total;
        }
    }
}
