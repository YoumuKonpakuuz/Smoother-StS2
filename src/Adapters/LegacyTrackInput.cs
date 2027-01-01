using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Label = System.Reflection.Emit.Label;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Bindings.MegaSpine;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    // Older animation bindings returned a track. The new binding returns void.
    // A managed _Input containing even one stale reference fails before its
    // first instruction, including on mouse motion. Redirect the Godot dispatch
    // only when every such result is immediately discarded. Never edit a mod DLL.
    internal static class LegacyTrackInput {
        private const BindingFlags Declared = BindingFlags.Instance | BindingFlags.DeclaredOnly |
                                              BindingFlags.Public | BindingFlags.NonPublic;
        private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
        private static bool _checked;

        internal static bool InstallWhenReady(PatchRegistry registry) {
            if (_checked || ModManager.State != ModManagerState.Initialized) return false;
            _checked = true;
            if (!CompatConfig.EnableSpineAutoPlayerAdapter) return false;
            if (System.Environment.GetEnvironmentVariable("STS2_LEGACY_TRACK_INPUT") == "0") return false;
            string error;
            var actual = MethodLookup.ResolveNonGenericMethodExact(typeof(MegaAnimationState), "AddEmptyAnimation",
                BindingFlags.Instance | BindingFlags.Public, false, typeof(void), new[]{typeof(int)}, out error);
            if (actual == null) return false;
            int fixedCount = 0;
            foreach (var mod in ModManager.Mods) {
                if (mod.state != ModLoadState.Loaded || mod.assemblies == null) continue;
                foreach (var asm in mod.assemblies) {
                    if (asm == null || asm.IsDynamic || asm.IsCollectible || asm == typeof(LegacyTrackInput).Assembly) continue;
                    try { fixedCount += Scan(registry, asm, actual); }
                    catch (Exception ex) {
                        Diagnostics.EnqueueNote("TrackInput skipped " + asm.GetName().Name + ": " + ex.GetType().Name + " " + ex.Message);
                    }
                }
            }
            return fixedCount > 0;
        }

        private static bool RefersTo(MetadataReader md, EntityHandle handle, Type expected) {
            if (handle.Kind != HandleKind.TypeReference) return false;
            var t = md.GetTypeReference((TypeReferenceHandle)handle);
            return t.ResolutionScope.Kind == HandleKind.AssemblyReference &&
                md.StringComparer.Equals(t.Name, expected.Name) && md.StringComparer.Equals(t.Namespace, expected.Namespace) &&
                md.StringComparer.Equals(md.GetAssemblyReference((AssemblyReferenceHandle)t.ResolutionScope).Name,
                    expected.Assembly.GetName().Name);
        }
        internal static HashSet<int> OldSignatures(MetadataReader md) {
            var result = new HashSet<int>();
            foreach (var h in md.MemberReferences) {
                var member = md.GetMemberReference(h);
                if (!md.StringComparer.Equals(member.Name, "AddEmptyAnimation") ||
                    !RefersTo(md, member.Parent, typeof(MegaAnimationState))) continue;
                var sig = md.GetBlobReader(member.Signature);
                // HASTHIS, one argument, CLASS MegaTrackEntry, int32.
                if (sig.ReadByte() == 0x20 && sig.ReadCompressedInteger() == 1 && sig.ReadByte() == 0x12 &&
                    RefersTo(md, sig.ReadTypeHandle(), typeof(MegaTrackEntry)) && sig.ReadByte() == 0x08 && sig.RemainingBytes == 0)
                    result.Add(MetadataTokens.GetToken(h));
            }
            return result;
        }

        // Read the metadata of the already loaded assembly. Scanning should
        // neither reopen mod DLL paths nor accidentally inspect an on-disk update.
        private static unsafe int Scan(PatchRegistry registry, Assembly asm, MethodInfo actual) {
            byte* address;
            int length;
            if (!asm.TryGetRawMetadata(out address, out length) || address==null || length<=0) return 0;
            try {
                var md = new MetadataReader(address,length);
                if (md.GetGuid(md.GetModuleDefinition().Mvid) != asm.ManifestModule.ModuleVersionId) return 0;
                var outdated = OldSignatures(md);
                if (outdated.Count == 0) return 0;
                int installed = 0;
                foreach (var h in md.MethodDefinitions) {
                    var def = md.GetMethodDefinition(h);
                    if (!md.StringComparer.Equals(def.Name, "_Input") || def.RelativeVirtualAddress == 0) continue;
                    var method = asm.ManifestModule.ResolveMethod(MetadataTokens.GetToken(h)) as MethodInfo;
                    if (method == null || method.IsStatic || method.ReturnType != typeof(void) || !method.IsVirtual ||
                        method.ContainsGenericParameters || method.GetBaseDefinition().DeclaringType != typeof(Node)) continue;
                    var args = method.GetParameters();
                    if (args.Length != 1 || args[0].ParameterType != typeof(InputEvent)) continue;
                    Type owner = method.DeclaringType;
                    var dispatch = owner.GetMethod("InvokeGodotClassMethod", Declared);
                    if (dispatch == null || Harmony.GetPatchInfo(method) != null || Harmony.GetPatchInfo(dispatch) != null) continue;
                    var copy = Rebind(method, actual, outdated);
                    if (copy == null) continue;
                    string key = PatchRegistry.BuildModuleKey("TrackInput." + owner.FullName, asm);
                    var redirect = typeof(LegacyTrackInput).GetMethod("Redirect", Static);
                    lock (Patches) Patches[dispatch]=copy;
                    bool ok=false;
                    try {
                        ok=registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                            return registry.TryTranspile(key, "InvokeGodotClassMethod", dispatch, redirect, applied)
                                ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
                        });
                    } finally {
                        if (!ok) lock (Patches) Patches.Remove(dispatch);
                    }
                    if (!ok) continue;
                    Diagnostics.EnqueueNote("TrackInput rebound " + owner.FullName);
                    installed++;
                }
                return installed;
            } finally { GC.KeepAlive(asm); }
        }

        // The old MemberRef cannot be resolved by the JIT (or by Harmony's
        // normal method reader). Only rewrite the existing dispatch call site.
        // No runtime method, proxy assembly, or patch to the original DLL.
        private static readonly Dictionary<MethodBase,InputPatch> Patches = new Dictionary<MethodBase,InputPatch>();

        private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions,
                                                             MethodBase __originalMethod, ILGenerator generator) {
            var original = typeof(Node).GetMethod("_Input", new[]{typeof(InputEvent)});
            var nativeName = typeof(Node.MethodName).GetField("_Input", BindingFlags.Public | BindingFlags.Static);
            InputPatch patch;
            lock (Patches) patch = Patches[__originalMethod];
            int calls = 0, checks = 0;
            var items = new List<CodeInstruction>(instructions);
            for (int i = 0; i < items.Count; ++i) {
                var code = items[i];
                if (code.opcode == OpCodes.Callvirt && code.Calls(original)) {
                    foreach (var step in patch.AtCall(generator,code)) yield return step;
                    calls++;
                    continue;
                }
                yield return code;
                // Godot invokes "_input"; the generated managed branch tests "_Input".
                if (i < 2 || code.opcode != OpCodes.Call || items[i-2].opcode != OpCodes.Ldarg_1 ||
                    items[i-1].opcode != OpCodes.Ldsfld) continue;
                var field = items[i-1].operand as FieldInfo;
                var test = code.operand as MethodInfo;
                if (field == null || field.Name != "_Input" || field.FieldType != typeof(StringName) ||
                    test == null || test.DeclaringType != typeof(StringName) || test.Name != "op_Equality") continue;
                yield return new CodeInstruction(OpCodes.Ldarg_1);
                yield return new CodeInstruction(OpCodes.Ldsfld, nativeName);
                yield return new CodeInstruction(OpCodes.Call, test);
                yield return new CodeInstruction(OpCodes.Or);
                checks++;
            }
            if (checks != 1 || calls != 1) throw new NotSupportedException("Unexpected input dispatch");
        }

        private static class Operands {
            internal static readonly Dictionary<short,OpCode> Types = new Dictionary<short,OpCode>();
            static Operands() {
                foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)) {
                    if (field.FieldType != typeof(OpCode)) continue;
                    var op = (OpCode)field.GetValue(null);
                    Types[op.Value] = op;
                }
            }
        }

        internal sealed class InputPatch {
            private readonly Type _owner;
            private readonly MethodBody _body;
            internal readonly Dictionary<int,CodeInstruction> Steps = new Dictionary<int,CodeInstruction>();
            internal readonly HashSet<int> Branches = new HashSet<int>();
            internal InputPatch(Type owner,MethodBody body) { _owner=owner; _body=body; }

            // Keep the generated dispatcher's arguments and locals separate.
            // Harmony may reapply this transpiler, so never mutate the stored IL.
            internal IEnumerable<CodeInstruction> AtCall(ILGenerator il,CodeInstruction call) {
                if (call.blocks.Count!=0) throw new NotSupportedException("Input dispatch inside exception block");
                LocalBuilder input=il.DeclareLocal(typeof(InputEvent)), self=il.DeclareLocal(_owner);
                var locals=new List<LocalBuilder>();
                foreach (var local in _body.LocalVariables) locals.Add(il.DeclareLocal(local.LocalType));
                Label done=il.DefineLabel(), fallback=il.DefineLabel();
                var labels=new Dictionary<int,Label>();
                foreach (int target in Branches) labels.Add(target,il.DefineLabel());
                var first=new CodeInstruction(OpCodes.Stloc,input);
                first.labels.AddRange(call.labels);
                yield return first;
                yield return new CodeInstruction(OpCodes.Stloc,self);
                yield return new CodeInstruction(OpCodes.Ldloc,self);
                yield return new CodeInstruction(OpCodes.Callvirt,typeof(object).GetMethod("GetType"));
                yield return new CodeInstruction(OpCodes.Ldtoken,_owner);
                yield return new CodeInstruction(OpCodes.Call,typeof(Type).GetMethod("GetTypeFromHandle"));
                yield return new CodeInstruction(OpCodes.Bne_Un,fallback);
                foreach (var item in Steps) {
                    var step=new CodeInstruction(item.Value);
                    var op=step.opcode;
                    if (op==OpCodes.Ret) step=new CodeInstruction(OpCodes.Br,done);
                    else if (op==OpCodes.Ldarg_0 || op==OpCodes.Ldarg_1)
                        step=new CodeInstruction(OpCodes.Ldloc,op==OpCodes.Ldarg_0 ? self : input);
                    else if (op.OperandType==OperandType.InlineBrTarget || op.OperandType==OperandType.ShortInlineBrTarget)
                        step.operand=labels[(int)step.operand];
                    else if (op==OpCodes.Ldloc || op==OpCodes.Stloc || op==OpCodes.Ldloca) step.operand=locals[(int)step.operand];
                    if (labels.ContainsKey(item.Key)) step.labels.Add(labels[item.Key]);
                    yield return step;
                }
                var other = new CodeInstruction(OpCodes.Ldloc,self);
                other.labels.Add(fallback);
                yield return other;
                yield return new CodeInstruction(OpCodes.Ldloc,input);
                yield return new CodeInstruction(call.opcode,call.operand);
                var end=new CodeInstruction(OpCodes.Nop);
                end.labels.Add(done);
                yield return end;
            }
        }

        internal static InputPatch Rebind(MethodInfo original, MethodInfo actual, HashSet<int> outdated) {
            if (original==null || original.IsStatic || original.IsGenericMethod || original.ReturnType!=typeof(void) ||
                original.DeclaringType.IsGenericType || original.GetParameters().Length!=1 ||
                original.GetParameters()[0].ParameterType!=typeof(InputEvent) || actual==null || actual.IsStatic ||
                actual.ReturnType!=typeof(void) || actual.GetParameters().Length!=1 ||
                actual.GetParameters()[0].ParameterType!=typeof(int) || outdated==null || outdated.Count==0) return null;
            var body=original.GetMethodBody();
            if (body==null || body.ExceptionHandlingClauses.Count!=0 || body.LocalVariables.Count>64) return null;
            foreach (var local in body.LocalVariables) if (local.IsPinned || local.LocalType.IsPointer) return null;
            var il=body.GetILAsByteArray();
            if (il==null || il.Length>8192) return null;
            var patch=new InputPatch(original.DeclaringType,body);
            var pops=new HashSet<int>();
            var module=original.Module;
            for (int pos=0;pos<il.Length;) {
                int start=pos;
                short value=il[pos++];
                if (value==0xfe) value=unchecked((short)(0xfe00|il[pos++]));
                OpCode op;
                if (!Operands.Types.TryGetValue(value,out op) || op==OpCodes.Jmp || op==OpCodes.Tailcall ||
                    op==OpCodes.Localloc || op==OpCodes.Ldarg_2 || op==OpCodes.Ldarg_3) return null;
                object data=null;
                int token;
                switch (op.OperandType) {
                    case OperandType.InlineNone:
                        if (op.Value>=OpCodes.Ldloc_0.Value && op.Value<=OpCodes.Stloc_3.Value) {
                            bool get=op.Value<OpCodes.Stloc_0.Value;
                            data=op.Value-(get ? OpCodes.Ldloc_0.Value : OpCodes.Stloc_0.Value);
                            op=get ? OpCodes.Ldloc : OpCodes.Stloc;
                        }
                        break;
                    case OperandType.ShortInlineVar:
                    case OperandType.InlineVar:
                        int slot=op.OperandType==OperandType.ShortInlineVar ? il[pos] : BitConverter.ToUInt16(il,pos);
                        pos+=op.OperandType==OperandType.ShortInlineVar ? 1 : 2;
                        if (op==OpCodes.Ldloc_S || op==OpCodes.Ldloc) op=OpCodes.Ldloc;
                        else if (op==OpCodes.Ldloca_S || op==OpCodes.Ldloca) op=OpCodes.Ldloca;
                        else if (op==OpCodes.Stloc_S || op==OpCodes.Stloc) op=OpCodes.Stloc;
                        else return null;
                        data=slot;
                        break;
                    case OperandType.ShortInlineBrTarget:
                        data=pos+1+unchecked((sbyte)il[pos]);pos++;
                        patch.Branches.Add((int)data);
                        break;
                    case OperandType.InlineBrTarget:
                        data=pos+4+BitConverter.ToInt32(il,pos);pos+=4;
                        patch.Branches.Add((int)data);
                        break;
                    case OperandType.ShortInlineI: data=unchecked((sbyte)il[pos++]);break;
                    case OperandType.InlineI: data=BitConverter.ToInt32(il,pos);pos+=4;break;
                    case OperandType.InlineI8: data=BitConverter.ToInt64(il,pos);pos+=8;break;
                    case OperandType.ShortInlineR: data=BitConverter.ToSingle(il,pos);pos+=4;break;
                    case OperandType.InlineR: data=BitConverter.ToDouble(il,pos);pos+=8;break;
                    case OperandType.InlineString: data=module.ResolveString(BitConverter.ToInt32(il,pos));pos+=4;break;
                    case OperandType.InlineField: data=module.ResolveField(BitConverter.ToInt32(il,pos));pos+=4;break;
                    case OperandType.InlineType: data=module.ResolveType(BitConverter.ToInt32(il,pos));pos+=4;break;
                    case OperandType.InlineMethod:
                        token=BitConverter.ToInt32(il,pos);pos+=4;
                        if (outdated.Contains(token)) {
                            if (op!=OpCodes.Callvirt || pos>=il.Length || il[pos]!=OpCodes.Pop.Value) return null;
                            pops.Add(pos);
                            il[pos]=(byte)OpCodes.Nop.Value;
                            data=actual;
                        } else {
                            var target=module.ResolveMethod(token);
                            if (target==null || (target.Attributes&MethodAttributes.PinvokeImpl)!=0) return null;
                            data=target;
                        }
                        break;
                    default: return null;
                }
                patch.Steps.Add(start,new CodeInstruction(op,data));
            }
            if (pops.Count==0 || pops.Overlaps(patch.Branches) || !patch.Branches.IsSubsetOf(patch.Steps.Keys)) return null;
            return patch;
        }
    }
}
