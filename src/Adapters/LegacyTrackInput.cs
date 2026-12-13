using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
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

        private static int Scan(PatchRegistry registry, Assembly asm, MethodInfo actual) {
            if (string.IsNullOrEmpty(asm.Location)) return 0;
            using (var input = File.OpenRead(asm.Location))
            using (var image = new PEReader(input)) {
                var md = image.GetMetadataReader();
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
                    var bound = typeof(Binding<>).MakeGenericType(owner);
                    var field = bound.GetField("Target", Static);
                    var adapted = copy.CreateDelegate(field.FieldType);
                    RuntimeHelpers.PrepareDelegate(adapted);
                    field.SetValue(null, adapted);
                    string key = PatchRegistry.BuildModuleKey("TrackInput." + owner.FullName, asm);
                    var redirect = typeof(LegacyTrackInput).GetMethod("Redirect", Static);
                    if (!registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                        return registry.TryTranspile(key, "InvokeGodotClassMethod", dispatch, redirect, applied)
                            ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
                    })) continue;
                    Diagnostics.EnqueueNote("TrackInput rebound " + owner.FullName);
                    installed++;
                }
                return installed;
            }
        }

        private static class Binding<T> where T : Node {
            internal static Action<T, InputEvent> Target = null;
            internal static void Send(T instance, InputEvent evt) {
                if (instance.GetType() == typeof(T)) Target(instance,evt);
                else instance._Input(evt);
            }
        }

        private static IEnumerable<CodeInstruction> Redirect(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod) {
            var original = typeof(Node).GetMethod("_Input", new[]{typeof(InputEvent)});
            var send = typeof(Binding<>).MakeGenericType(__originalMethod.DeclaringType).GetMethod("Send", Static);
            var nativeName = typeof(Node.MethodName).GetField("_Input", BindingFlags.Public | BindingFlags.Static);
            int calls = 0, checks = 0;
            var items = new List<CodeInstruction>(instructions);
            for (int i = 0; i < items.Count; ++i) {
                var code = items[i];
                if (code.opcode == OpCodes.Callvirt && code.Calls(original)) {
                    code.opcode = OpCodes.Call;
                    code.operand = send;
                    calls++;
                }
                yield return code;
                // Godot invokes "_input"; the generated managed branch tests
                // "_Input". Route both forms through the repaired handler.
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
            internal static readonly Dictionary<short, OperandType> Types = new Dictionary<short, OperandType>();
            static Operands() {
                foreach (var field in typeof(OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)) {
                    if (field.FieldType != typeof(OpCode)) continue;
                    var op = (OpCode)field.GetValue(null);
                    Types[op.Value] = op.OperandType;
                }
            }
        }

        // Retain the exact branch offsets and local types of the input handler.
        // Dynamic methods have their own token scope. Restrict this to simple IL
        // without exception handlers, switches, native calls or generic contexts.
        internal static DynamicMethod Rebind(MethodInfo original, MethodInfo actual, HashSet<int> outdated) {
            var body = original.GetMethodBody();
            if (body == null || body.ExceptionHandlingClauses.Count != 0) return null;
            byte[] il = body.GetILAsByteArray();
            if (il == null || il.Length > 8192) return null;
            var copy = new DynamicMethod("ReboundInput", typeof(void),
                new[]{original.DeclaringType, typeof(InputEvent)}, original.DeclaringType, true);
            var info = copy.GetDynamicILInfo();
            var module = original.Module;
            var pops = new HashSet<int>();
            var branches = new HashSet<int>();
            for (int pos = 0; pos < il.Length;) {
                short op = il[pos++];
                if (op == 0xfe) op = unchecked((short)(0xfe00 | il[pos++]));
                OperandType operand;
                if (!Operands.Types.TryGetValue(op, out operand)) return null;
                int token, mapped;
                switch (operand) {
                    case OperandType.InlineNone: continue;
                    case OperandType.ShortInlineBrTarget: branches.Add(pos+1+unchecked((sbyte)il[pos])); pos++; continue;
                    case OperandType.InlineBrTarget: branches.Add(pos+4+BitConverter.ToInt32(il,pos)); pos+=4; continue;
                    case OperandType.ShortInlineVar:
                    case OperandType.ShortInlineI: pos++; continue;
                    case OperandType.InlineVar: pos+=2; continue;
                    case OperandType.InlineI:
                    case OperandType.ShortInlineR: pos+=4; continue;
                    case OperandType.InlineI8:
                    case OperandType.InlineR: pos+=8; continue;
                    case OperandType.InlineString: mapped = info.GetTokenFor(module.ResolveString(BitConverter.ToInt32(il,pos))); break;
                    case OperandType.InlineType: mapped = info.GetTokenFor(module.ResolveType(BitConverter.ToInt32(il,pos)).TypeHandle); break;
                    case OperandType.InlineField:
                        var field = module.ResolveField(BitConverter.ToInt32(il,pos));
                        mapped = info.GetTokenFor(field.FieldHandle, field.DeclaringType.TypeHandle);
                        break;
                    case OperandType.InlineMethod:
                        token = BitConverter.ToInt32(il,pos);
                        if (outdated.Contains(token)) {
                            if (op != OpCodes.Callvirt.Value || pos+4 >= il.Length || il[pos+4] != OpCodes.Pop.Value) return null;
                            pops.Add(pos+4);
                            il[pos+4] = (byte)OpCodes.Nop.Value;
                            mapped = info.GetTokenFor(actual.MethodHandle);
                        } else {
                            MethodBase method = module.ResolveMethod(token);
                            mapped = info.GetTokenFor(method.MethodHandle, method.DeclaringType.TypeHandle);
                        }
                        break;
                    default: return null;
                }
                BitConverter.GetBytes(mapped).CopyTo(il,pos);
                pos+=4;
            }
            if (pops.Count == 0 || pops.Overlaps(branches)) return null;
            var locals = SignatureHelper.GetLocalVarSigHelper();
            foreach (var local in body.LocalVariables) locals.AddArgument(local.LocalType,local.IsPinned);
            copy.InitLocals = body.InitLocals;
            info.SetLocalSignature(locals.GetSignature());
            info.SetCode(il,body.MaxStackSize);
            return copy;
        }
    }
}
