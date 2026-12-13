using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    internal static class IlGuardHelper {
        // Match just the original method. Independent patches survive unrelated upstream rebuilds.
        internal static bool MatchesBody(MethodBase method, string expected) {
            if (method == null || method.DeclaringType == null) return false;
            try {
                return string.Equals(expected, ComputeCanonicalIlFingerprint(
                    PatchProcessor.GetOriginalInstructions(method), method.DeclaringType), StringComparison.Ordinal);
            } catch (Exception) {
                return false;
            }
        }

        private static string FormatCanonicalTypeName(Type t, Type ownerType) {
            if (t == null) return "<null>";
            if (ownerType != null && (t == ownerType || string.Equals(t.FullName, ownerType.FullName, StringComparison.Ordinal))) {
                return "<LogType>";
            }
            if (t.IsByRef) return FormatCanonicalTypeName(t.GetElementType(), ownerType) + "&";
            if (t.IsArray) return FormatCanonicalTypeName(t.GetElementType(), ownerType) + "[]";
            if (t.IsGenericType) {
                Type def = t.GetGenericTypeDefinition();
                Type[] args = t.GetGenericArguments();
                string[] parts = new string[args.Length];
                for (int i = 0; i < args.Length; i++) {
                    parts[i] = FormatCanonicalTypeName(args[i], ownerType);
                }
                return (def.FullName ?? def.Name) + "<" + string.Join(",", parts) + ">";
            }
            return t.FullName ?? t.Name;
        }

        internal static string ComputeCanonicalIlFingerprint(List<CodeInstruction> insns, Type ownerType) {
            if (insns == null) return string.Empty;
            Dictionary<System.Reflection.Emit.Label, int> labelTargets = new Dictionary<System.Reflection.Emit.Label, int>();
            for (int i = 0; i < insns.Count; i++) {
                CodeInstruction ci = insns[i];
                if (ci != null && ci.labels != null) {
                    for (int j = 0; j < ci.labels.Count; j++) {
                        System.Reflection.Emit.Label lbl = ci.labels[j];
                        if (!labelTargets.ContainsKey(lbl)) {
                            labelTargets[lbl] = i;
                        }
                    }
                }
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("V1|count=").Append(insns.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            for (int i = 0; i < insns.Count; i++) {
                CodeInstruction ci = insns[i];
                if (ci == null) {
                    sb.Append(i.ToString(CultureInfo.InvariantCulture)).Append("|<null>\n");
                    continue;
                }
                sb.Append(i.ToString(CultureInfo.InvariantCulture))
                  .Append('|').Append(ci.opcode.Value.ToString(CultureInfo.InvariantCulture))
                  .Append(':').Append(ci.opcode.Name)
                  .Append('|');

                object op = ci.operand;
                if (op == null) {
                    sb.Append("<null>");
                } else if (op is System.Reflection.Emit.Label) {
                    int tgt;
                    sb.Append("Lbl@").Append(labelTargets.TryGetValue((System.Reflection.Emit.Label)op, out tgt) ? tgt.ToString(CultureInfo.InvariantCulture) : "?");
                } else if (op is System.Reflection.Emit.Label[]) {
                    System.Reflection.Emit.Label[] arr = (System.Reflection.Emit.Label[])op;
                    sb.Append("Lbls[");
                    for (int k = 0; k < arr.Length; k++) {
                        if (k > 0) sb.Append(',');
                        int tgt;
                        sb.Append(labelTargets.TryGetValue(arr[k], out tgt) ? tgt.ToString(CultureInfo.InvariantCulture) : "?");
                    }
                    sb.Append(']');
                } else if (op is LocalVariableInfo) {
                    LocalVariableInfo lvi = (LocalVariableInfo)op;
                    sb.Append("Loc#").Append(lvi.LocalIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(':').Append(FormatCanonicalTypeName(lvi.LocalType, ownerType));
                    if (lvi.IsPinned) sb.Append(":pin");
                } else if (op is FieldInfo) {
                    FieldInfo fi = (FieldInfo)op;
                    sb.Append("Fld:").Append(FormatCanonicalTypeName(fi.DeclaringType, ownerType))
                      .Append("::").Append(fi.Name)
                      .Append(':').Append(FormatCanonicalTypeName(fi.FieldType, ownerType));
                } else if (op is MethodBase) {
                    MethodBase mb = (MethodBase)op;
                    sb.Append("Mtd:").Append(FormatCanonicalTypeName(mb.DeclaringType, ownerType)).Append("::").Append(mb.Name);
                    if (mb.IsGenericMethod) {
                        Type[] ga = mb.GetGenericArguments();
                        sb.Append('[');
                        for (int g = 0; g < ga.Length; g++) {
                            if (g > 0) sb.Append(',');
                            sb.Append(FormatCanonicalTypeName(ga[g], ownerType));
                        }
                        sb.Append(']');
                    }
                    ParameterInfo[] ps = mb.GetParameters();
                    sb.Append('(');
                    for (int k = 0; k < ps.Length; k++) {
                        if (k > 0) sb.Append(',');
                        sb.Append(FormatCanonicalTypeName(ps[k].ParameterType, ownerType));
                    }
                    sb.Append(")->");
                    MethodInfo mi = mb as MethodInfo;
                    sb.Append(mi != null ? FormatCanonicalTypeName(mi.ReturnType, ownerType) : "void");
                } else if (op is Type) {
                    sb.Append("Typ:").Append(FormatCanonicalTypeName((Type)op, ownerType));
                } else if (op is string) {
                    string s = (string)op;
                    sb.Append("Str(").Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append("):").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
                } else if (op is sbyte) {
                    sb.Append("I1:").Append(((sbyte)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is byte) {
                    sb.Append("U1:").Append(((byte)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is short) {
                    sb.Append("I2:").Append(((short)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is ushort) {
                    sb.Append("U2:").Append(((ushort)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is int) {
                    sb.Append("I4:").Append(((int)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is uint) {
                    sb.Append("U4:").Append(((uint)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is long) {
                    sb.Append("I8:").Append(((long)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is ulong) {
                    sb.Append("U8:").Append(((ulong)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is float) {
                    sb.Append("R4:").Append(BitConverter.ToInt32(BitConverter.GetBytes((float)op), 0).ToString("X8", CultureInfo.InvariantCulture));
                } else if (op is double) {
                    sb.Append("R8:").Append(BitConverter.DoubleToInt64Bits((double)op).ToString("X16", CultureInfo.InvariantCulture));
                } else {
                    sb.Append("Oth:").Append(op.GetType().FullName).Append(':').Append(op.ToString());
                }

                if (ci.blocks != null && ci.blocks.Count > 0) {
                    sb.Append("|Blk[");
                    for (int b = 0; b < ci.blocks.Count; b++) {
                        if (b > 0) sb.Append(',');
                        ExceptionBlock eb = ci.blocks[b];
                        sb.Append(eb.blockType.ToString());
                        if (eb.catchType != null) sb.Append(':').Append(FormatCanonicalTypeName(eb.catchType, ownerType));
                    }
                    sb.Append(']');
                }
                sb.Append('\n');
            }

            using (SHA256 sha = SHA256.Create()) {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                StringBuilder hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) {
                    hex.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
                }
                return hex.ToString();
            }
        }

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
