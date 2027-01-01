using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    internal struct RunExternalPortraitStats {
        public string StatusTag;
        public string PacksTag;
        public long RunLaunchCount;
        public long RunCleanUpCount;
        public long SkippedNonVerifiedCount;
        public long SkippedClaimedByOtherCount;
        public RunPortraitWarmupSnapshot Warmup;
    }

    internal enum PortraitPatchKind {
        Prefix = 0,
        Postfix = 1,
        Transpiler = 2,
        Finalizer = 3
    }

    internal struct PortraitPatchDescriptor {
        public PortraitPatchKind Kind;
        public string AssemblyName;
        public string DeclaringTypeFullName;
        public string MethodName;
        public string ReturnTypeFullName;
        public int ParameterCount;
        public string[] ParameterTypeFullNames;
        public Guid ModuleVersionId;
        public bool VerifiedRitsuPath;
        public Type VerifiedTarotType;
    }

    internal static class RunExternalPortraitGuard {
        internal static bool VerifyRitsuPath(MethodInfo prefix) {
            if (prefix == null || prefix.DeclaringType == null || prefix.Name != "Prefix") return false;
            MethodInfo helper = prefix.DeclaringType.GetMethod("TryCardPortraitPath",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                null, new Type[] { typeof(CardModel), typeof(string).MakeByRefType() }, null);
            return IlGuardHelper.MatchesBody(prefix, "BA894C2B0DFD7ED978FE36158FA2ECD81CC0C9AFCA8844023E190F12848C669F") &&
                IlGuardHelper.MatchesBody(helper, "F454ADF20950B74278B979000E0CDA17EF5B8630047C00F64A35F3807FE9D5EA");
        }

        // The preloader excludes *every* entry claimed by the dictionary. Only
        // the path through ById.TryGetValue(card.Id.Entry ?? "", out face) and
        // the miss exit matter. Texture selection and logging after a hit may change.
        internal static bool VerifyTarotPostfix(MethodInfo method) {
            if (method==null || !method.IsStatic || method.IsGenericMethod || method.DeclaringType==null ||
                method.DeclaringType.FullName!="ClaudeFool.Tarot" || method.Name!="PortraitAfter" ||
                method.ReturnType!=typeof(void))return false;
            try {
                var args=method.GetParameters();
                if (args.Length!=2 || args[0].ParameterType!=typeof(CardModel) ||
                    args[1].ParameterType!=typeof(Texture2D).MakeByRefType())return false;
                var body=method.GetMethodBody();
                // A leave may run a finally. Never treat that as a direct return.
                if(body==null || body.ExceptionHandlingClauses.Count!=1)return false;
                var clause=body.ExceptionHandlingClauses[0];
                if(clause.Flags!=ExceptionHandlingClauseOptions.Clause || clause.CatchType!=typeof(Exception))return false;
                return TarotMissReturns(PatchProcessor.GetOriginalInstructions(method),method.DeclaringType);
            } catch(Exception) { return false; }
        }

        private static int ExitTarget(List<CodeInstruction> code,int at) {
            if(!(code[at].operand is System.Reflection.Emit.Label))return -1;
            var label=(System.Reflection.Emit.Label)code[at].operand;
            return code.FindIndex(at+1,delegate(CodeInstruction x) { return x.labels.Contains(label); });
        }

        internal static bool TarotMissReturns(List<CodeInstruction> code,Type owner) {
            const int gate=20; // through the callvirt, including the exact field and key
            const string lookup="B48A2FE1A9E730B89B51D2A9FE4FFEA45C30B25523592633B3D18CDD117052B6";
            if(code.Count<=gate+2 || IlGuardHelper.ComputeCanonicalIlFingerprint(code.GetRange(0,gate),owner)!=lookup)
                return false;
            var branch=code[gate].opcode;
            int miss;
            if(branch==OpCodes.Brfalse || branch==OpCodes.Brfalse_S)miss=ExitTarget(code,gate);
            else if(branch==OpCodes.Brtrue || branch==OpCodes.Brtrue_S)miss=gate+1;
            else return false;
            if(miss<0 || (code[miss].opcode!=OpCodes.Leave && code[miss].opcode!=OpCodes.Leave_S))return false;
            int exit=ExitTarget(code,miss);
            return exit>=0 && code[exit].opcode==OpCodes.Ret;
        }

        private static readonly string[] RitsuLibPortraitPathParams = new string[] {
            "MegaCrit.Sts2.Core.Models.CardModel",
            "System.String&"
        };

        private static readonly string[] ClaudeFoolPortraitGetterParams = new string[] {
            "MegaCrit.Sts2.Core.Models.CardModel",
            "Godot.Texture2D&"
        };

        internal sealed class VerifiedPackSpec {
            public readonly string AssemblyName;
            public readonly string ShortTag;
            public readonly string ExpectedPrefix;

            public VerifiedPackSpec(string assemblyName, string shortTag, string expectedPrefix) {
                AssemblyName = assemblyName;
                ShortTag = shortTag;
                ExpectedPrefix = expectedPrefix;
            }
        }

        internal static readonly VerifiedPackSpec[] VerifiedPacks = new VerifiedPackSpec[] {
            new VerifiedPackSpec("AnimeWaifuSilent", "AWS", "res://AnimeWaifuSilent/card_portraits/"),
            new VerifiedPackSpec("NecrobinderFemPortraits", "NFP", "res://NecrobinderFemPortraits/card_portraits/")
        };

        public static List<string> ResolveActiveVerifiedPrefixes(out string packsTag) {
            List<string> prefixes = new List<string>(2);
            List<string> tags = new List<string>(2);
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();

            for (int i = 0; i < VerifiedPacks.Length; i++) {
                VerifiedPackSpec spec = VerifiedPacks[i];
                Assembly found = null;
                for (int a = 0; a < loaded.Length; a++) {
                    Assembly asm = loaded[a];
                    if (asm == null) continue;
                    string n = null;
                    try { n = asm.GetName().Name; } catch {}
                    if (string.Equals(n, spec.AssemblyName, StringComparison.OrdinalIgnoreCase)) {
                        found = asm;
                        break;
                    }
                }
                if (found == null) continue;

                // Confirm CardPortraitsCore.ModContext.PortraitRoot matches our verified expectation.
                string actualRoot;
                if (!TryReadCardPortraitsCoreRoot(found, out actualRoot)) {
                    continue;
                }
                if (!string.Equals(actualRoot, spec.ExpectedPrefix, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                prefixes.Add(spec.ExpectedPrefix);
                tags.Add(spec.ShortTag);
            }

            packsTag = tags.Count == 0 ? "none" : string.Join("+", tags.ToArray());
            return prefixes;
        }

        private static bool TryReadCardPortraitsCoreRoot(Assembly asm, out string root) {
            root = null;
            try {
                Type mc = asm.GetType("CardPortraitsCore.ModContext", false);
                if (mc == null) return false;
                PropertyInfo pDesc = mc.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (pDesc != null && pDesc.GetValue(null, null) == null) {
                    return false;
                }
                PropertyInfo pRoot = mc.GetProperty("PortraitRoot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (pRoot == null) return false;
                root = pRoot.GetValue(null, null) as string;
                return !string.IsNullOrEmpty(root);
            } catch {
                return false;
            }
        }

        public static bool IsAllowedPathPrefix(string path, IReadOnlyList<string> allowedPrefixes) {
            if (string.IsNullOrEmpty(path) || allowedPrefixes == null || allowedPrefixes.Count == 0) return false;
            if (path.StartsWith("res://images/atlases/", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = 0; i < allowedPrefixes.Count; i++) {
                string pfx = allowedPrefixes[i];
                if (!string.IsNullOrEmpty(pfx) && path.StartsWith(pfx, StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }
            return false;
        }

        public static bool EvaluatePatchDescriptors(
            IReadOnlyList<PortraitPatchDescriptor> portraitPathPatches,
            IReadOnlyList<PortraitPatchDescriptor> portraitGetterPatches,
            out bool hasCznCorePatch,
            out string failReason
        ) {
            bool hasClaudeFoolPatch;
            return EvaluatePatchDescriptors(
                portraitPathPatches,
                portraitGetterPatches,
                out hasCznCorePatch,
                out hasClaudeFoolPatch,
                out failReason
            );
        }

        public static bool EvaluatePatchDescriptors(
            IReadOnlyList<PortraitPatchDescriptor> portraitPathPatches,
            IReadOnlyList<PortraitPatchDescriptor> portraitGetterPatches,
            out bool hasCznCorePatch,
            out bool hasClaudeFoolPatch,
            out string failReason
        ) {
            bool deckOnly;
            return EvaluateRuntimeDescriptors(portraitPathPatches, portraitGetterPatches,
                out hasCznCorePatch, out hasClaudeFoolPatch, out deckOnly, out failReason) && !deckOnly;
        }

        internal static bool EvaluateRuntimeDescriptors(
            IReadOnlyList<PortraitPatchDescriptor> portraitPathPatches,
            IReadOnlyList<PortraitPatchDescriptor> portraitGetterPatches,
            out bool hasCznCorePatch, out bool hasClaudeFoolPatch, out bool deckOnly, out string failReason
        ) {
            hasCznCorePatch = false;
            hasClaudeFoolPatch = false;
            deckOnly = false;
            failReason = null;

            if (portraitPathPatches != null) {
                for (int i = 0; i < portraitPathPatches.Count; i++) {
                    PortraitPatchDescriptor d = portraitPathPatches[i];
                    if (!IsVerifiedPortraitPathPatch(d)) {
                        failReason = "UnknownPortraitPathPatch:" + FormatDescriptor(d);
                        return false;
                    }
                }
            }

            if (portraitGetterPatches != null) {
                for (int i = 0; i < portraitGetterPatches.Count; i++) {
                    PortraitPatchDescriptor d = portraitGetterPatches[i];
                    bool isCzn;
                    bool isClaudeFool;
                    bool knownOwner;
                    if (!IsVerifiedPortraitGetterPatch(d, out isCzn, out isClaudeFool, out knownOwner)) {
                        // We never call Portrait or supply its result. An independent
                        // texture overlay can make a path unnecessary, not authoritative.
                        // Still check every later hook and all existing claim owners.
                        if (!knownOwner && IsTextureOverlay(d)) {
                            deckOnly = true;
                            continue;
                        }
                        failReason = "UnknownPortraitGetterPatch:" + FormatDescriptor(d);
                        return false;
                    }
                    if (isCzn) {
                        hasCznCorePatch = true;
                    }
                    if (isClaudeFool) {
                        hasClaudeFoolPatch = true;
                    }
                }
            }

            return true;
        }

        private static string FormatDescriptor(PortraitPatchDescriptor d) {
            string text = d.Kind.ToString() + ":" + (d.AssemblyName ?? "?") + ":" + (d.DeclaringTypeFullName ?? "?") + "." + (d.MethodName ?? "?") + "/" + d.ParameterCount + "->" + (d.ReturnTypeFullName ?? "?");
            if (d.ModuleVersionId != Guid.Empty) {
                text = text + " (mvid=" + d.ModuleVersionId.ToString() + ")";
            }
            return text;
        }

        private static bool MatchesExactPatch(
            PortraitPatchDescriptor d,
            PortraitPatchKind kind,
            string typeName,
            string methodName,
            string returnTypeFullName,
            int parameterCount
        ) {
            return d.Kind == kind &&
                   string.Equals(d.DeclaringTypeFullName, typeName, StringComparison.Ordinal) &&
                   string.Equals(d.MethodName, methodName, StringComparison.Ordinal) &&
                   string.Equals(d.ReturnTypeFullName, returnTypeFullName, StringComparison.Ordinal) &&
                   d.ParameterCount == parameterCount;
        }

        private static bool MatchesExactPatchWithParams(
            PortraitPatchDescriptor d,
            PortraitPatchKind kind,
            string typeName,
            string methodName,
            string returnTypeFullName,
            string[] expectedParamTypes,
            bool bodyVerified
        ) {
            if (expectedParamTypes == null) return false;
            if (!MatchesExactPatch(d, kind, typeName, methodName, returnTypeFullName, expectedParamTypes.Length)) {
                return false;
            }
            if (!bodyVerified) {
                return false;
            }
            if (d.ParameterTypeFullNames == null || d.ParameterTypeFullNames.Length != expectedParamTypes.Length) {
                return false;
            }
            for (int i = 0; i < expectedParamTypes.Length; i++) {
                if (!string.Equals(d.ParameterTypeFullNames[i], expectedParamTypes[i], StringComparison.Ordinal)) {
                    return false;
                }
            }
            return true;
        }

        private static bool IsVerifiedPortraitPathPatch(PortraitPatchDescriptor d) {
            if (string.Equals(d.AssemblyName, "Sts2PerfCompatFix", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            if (string.Equals(d.AssemblyName, "BaseLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "BaseLib.Abstracts.CustomCardPortraitPath", "UseAltTexture", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "MomoLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "MomoLib.Abstracts.MomoCardModel+CustomCardPortraitPath", "Prefix", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "AnimeWaifuSilent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.AssemblyName, "NecrobinderFemPortraits", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Postfix, "CardPortraitsCore.CardPortraitPathReplacementPatch", "Postfix", "System.Void", 2);
            }
            if (string.Equals(d.AssemblyName, "STS2-RitsuLib.Runtime", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatchWithParams(
                    d,
                    PortraitPatchKind.Prefix,
                    "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                    "Prefix",
                    "System.Boolean",
                    RitsuLibPortraitPathParams,
                    d.VerifiedRitsuPath
                );
            }
            return false;
        }

        private static bool IsTextureOverlay(PortraitPatchDescriptor d) {
            if (string.IsNullOrEmpty(d.AssemblyName) || d.ParameterTypeFullNames == null ||
                d.ParameterCount != d.ParameterTypeFullNames.Length || d.ParameterCount < 1 || d.ParameterCount > 3)
                return false;
            if (d.Kind != PortraitPatchKind.Prefix && d.Kind != PortraitPatchKind.Postfix) return false;
            if (d.ReturnTypeFullName != "System.Void" &&
                !(d.Kind == PortraitPatchKind.Prefix && d.ReturnTypeFullName == "System.Boolean")) return false;
            bool result = false;
            foreach (string type in d.ParameterTypeFullNames) {
                if (type == "Godot.Texture2D&") result = true;
                else if (type != "Godot.Texture2D" && type != typeof(CardModel).FullName) return false;
            }
            return result;
        }

        private static bool IsVerifiedPortraitGetterPatch(PortraitPatchDescriptor d, out bool isCznCore, out bool isClaudeFool, out bool knownOwner) {
            knownOwner = true;
            isCznCore = false;
            isClaudeFool = false;
            if (string.Equals(d.AssemblyName, "Sts2PerfCompatFix", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "Sts2PerfCompatFix.SharedPreloadAndCombatHooks", "BeforePortraitGetter", "System.Void", 1) ||
                       MatchesExactPatch(d, PortraitPatchKind.Finalizer, "Sts2PerfCompatFix.SharedPreloadAndCombatHooks", "FinalizerPortraitGetter", "System.Exception", 2);
            }
            if (string.Equals(d.AssemblyName, "BaseLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "BaseLib.Abstracts.CustomCardPortrait", "UseAltTexture", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "MomoLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "MomoLib.Abstracts.MomoCardModel+CustomCardPortrait", "Prefix", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "AnimeWaifuSilent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.AssemblyName, "NecrobinderFemPortraits", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Postfix, "CardPortraitsCore.CardPortraitReplacementPatch", "Postfix", "System.Void", 2);
            }
            if (string.Equals(d.AssemblyName, "CznCore", StringComparison.OrdinalIgnoreCase)) {
                if (MatchesExactPatch(d, PortraitPatchKind.Prefix, "CznCore.Presentation.BundledSkinCardArtService+ModelPortraitPatch", "Prefix", "System.Boolean", 2)) {
                    isCznCore = true;
                    return true;
                }
                return false;
            }
            if (string.Equals(d.AssemblyName, "ClaudeFool", StringComparison.OrdinalIgnoreCase)) {
                if (MatchesExactPatchWithParams(
                    d,
                    PortraitPatchKind.Postfix,
                    "ClaudeFool.Tarot",
                    "PortraitAfter",
                    "System.Void",
                    ClaudeFoolPortraitGetterParams,
                    d.VerifiedTarotType != null
                )) {
                    isClaudeFool = true;
                    return true;
                }
                return false;
            }
            knownOwner = string.Equals(d.AssemblyName, "STS2-RitsuLib.Runtime", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        public static bool IsVanillaCardModelType(CardModel card) {
            if (card == null) return false;
            Type cardType = card.GetType();
            if (cardType.Assembly != typeof(CardModel).Assembly) {
                return false;
            }
            for (Type t = cardType; t != null; t = t.BaseType) {
                if (string.Equals(t.FullName, "BaseLib.Abstracts.CustomCardModel", StringComparison.Ordinal) ||
                    string.Equals(t.FullName, "MomoLib.Abstracts.MomoCardModel", StringComparison.Ordinal)) {
                    return false;
                }
            }
            return true;
        }

        public static bool AuditRuntimePortraitHooks(out Func<CardModel, bool> isClaimedByOther, out bool deckOnly, out string failReason) {
            deckOnly = false;
            isClaimedByOther = null;
            failReason = null;

            MethodInfo mPath = typeof(CardModel).GetMethod("get_PortraitPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            MethodInfo mPort = typeof(CardModel).GetMethod("get_Portrait", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (mPath == null || mPort == null) {
                failReason = "MissingCardModelPortraitProperty";
                return false;
            }

            var scopes = new List<Type>();
            List<PortraitPatchDescriptor> pathPatches = CollectDescriptors(mPath, scopes);
            List<PortraitPatchDescriptor> portPatches = CollectDescriptors(mPort, scopes);

            bool hasCznCore;
            bool hasClaudeFool;
            if (!EvaluateRuntimeDescriptors(pathPatches, portPatches, out hasCznCore, out hasClaudeFool, out deckOnly, out failReason)) {
                return false;
            }

            Func<CardModel, bool> cznChecker = null;
            Func<CardModel, bool> claudeFoolChecker = null;

            if (hasCznCore) {
                if (!TryBindCznCoreClaimChecker(out cznChecker)) {
                    failReason = "CznCoreClaimCheckerBindFailed";
                    return false;
                }
            }

            if (hasClaudeFool) {
                Type tarot = GetSingleTarotType(portPatches);
                if (!TryBindClaudeFoolClaimCheckerFromType(tarot, out claudeFoolChecker)) {
                    failReason = "ClaudeFoolClaimCheckerBindFailed";
                    return false;
                }
            }

            if (scopes.Count != 0 || cznChecker != null || claudeFoolChecker != null) {
                isClaimedByOther = delegate(CardModel card) {
                    foreach (Type scope in scopes) if (scope.IsInstanceOfType(card)) return true;
                    return (cznChecker != null && cznChecker(card)) ||
                           (claudeFoolChecker != null && claudeFoolChecker(card));
                };
            }
            return true;
        }

        // Bind the type from the audited Harmony descriptor, including its load context.
        // Do not accidentally read an unrelated copy of the mod with the same assembly name.
        internal static Type GetSingleTarotType(IReadOnlyList<PortraitPatchDescriptor> patches) {
            Type owner = null;
            for (int i = 0; i < patches.Count; i++) {
                Type type = patches[i].VerifiedTarotType;
                if (type == null) continue;
                if (owner != null && owner != type) return null;
                owner = type;
            }
            return owner;
        }

        // Prove only the path taken by a card outside a prefix's target type.
        // Never execute third-party code or assume that the matching path is pure.
        internal static Type ScopedPortraitPrefix(MethodInfo method) {
            try {
                if (method == null || !method.IsStatic || method.IsGenericMethod || method.ContainsGenericParameters ||
                    method.ReturnType != typeof(bool) || (method.CallingConvention & CallingConventions.VarArgs) != 0 ||
                    Harmony.GetPatchInfo(method) != null) return null;
                ParameterInfo[] args = method.GetParameters();
                if (args.Length < 1 || args.Length > 2 || args[0].Name != "__instance" ||
                    args[0].ParameterType != typeof(CardModel)) return null;
                if (args.Length == 2 && (args[1].Name != "__result" ||
                    (args[1].ParameterType != typeof(Texture2D).MakeByRefType() &&
                     args[1].ParameterType != typeof(string).MakeByRefType()))) return null;
                MethodBody body = method.GetMethodBody();
                if (body == null || body.ExceptionHandlingClauses.Count != 0 || body.LocalVariables.Count > 32 ||
                    body.GetILAsByteArray().Length > 4096) return null;
                List<CodeInstruction> il = PatchProcessor.GetOriginalInstructions(method);
                // One symbolic stack slot. The only allowed input is __instance.
                // Unknown control flow, fields, calls and writes all fail closed.
                const int empty = 0, card = 1, nil = 2, yes = 3, no = 4;
                int value = empty;
                int[] locals = new int[body.LocalVariables.Count];
                Type scope = null;
                bool branched = false;
                for (int pc = 0, steps = 0; pc < il.Count && steps < 48; pc++, steps++) {
                    CodeInstruction ins = il[pc];
                    var op = ins.opcode;
                    if (op == OpCodes.Nop) continue;
                    if (op == OpCodes.Ldarg_0 && value == empty && scope == null) { value = card; continue; }
                    if (op == OpCodes.Isinst && value == card && scope == null) {
                        scope = ins.operand as Type;
                        if (scope == null || scope == typeof(CardModel) || !typeof(CardModel).IsAssignableFrom(scope) ||
                            scope.ContainsGenericParameters) return null;
                        value = nil;
                        continue;
                    }
                    if (scope == null) return null;
                    if (ins.IsStloc() && value != empty) {
                        locals[ins.LocalIndex()] = value;
                        value = empty;
                        continue;
                    }
                    if (op == OpCodes.Ldloca || op == OpCodes.Ldloca_S) return null;
                    if (ins.IsLdloc() && value == empty) {
                        value = locals[ins.LocalIndex()];
                        if (value == empty) return null;
                        continue;
                    }
                    if (op == OpCodes.Ldnull && value == nil && pc + 1 < il.Count) {
                        var test = il[++pc].opcode;
                        if (test != OpCodes.Cgt_Un && test != OpCodes.Ceq) return null;
                        value = test == OpCodes.Ceq ? yes : no;
                        continue;
                    }
                    // Debug builds can encode !(__instance is T) as
                    // isinst; ldnull; cgt.un; ldc.i4.0; ceq. Negate only a
                    // known Boolean, never a reference or an unknown value.
                    if (op == OpCodes.Ldc_I4_0 && (value == yes || value == no) &&
                        pc + 1 < il.Count && il[pc + 1].opcode == OpCodes.Ceq) {
                        pc++;
                        value = value == yes ? no : yes;
                        continue;
                    }
                    if (op == OpCodes.Ldc_I4_1 && value == empty) { value = yes; continue; }
                    if (op == OpCodes.Ret) return branched && value == yes ? scope : null;
                    bool whenFalse = op == OpCodes.Brfalse || op == OpCodes.Brfalse_S;
                    bool whenTrue = op == OpCodes.Brtrue || op == OpCodes.Brtrue_S;
                    if (whenTrue || whenFalse) {
                        if (branched || value == empty || value == card) return null;
                        branched = true;
                        bool taken = whenTrue == (value == yes);
                        value = empty;
                        if (!taken) continue;
                    } else if (op != OpCodes.Br && op != OpCodes.Br_S) return null;
                    var target = (System.Reflection.Emit.Label)ins.operand;
                    int next = il.FindIndex(pc + 1, delegate(CodeInstruction x) { return x.labels.Contains(target); });
                    if (next < 0) return null;
                    pc = next - 1;
                }
            } catch (Exception) { }
            return null;
        }

        private static List<PortraitPatchDescriptor> CollectDescriptors(MethodInfo method, List<Type> scopes) {
            List<PortraitPatchDescriptor> list = new List<PortraitPatchDescriptor>(4);
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return list;
            AppendPatchList(info.Prefixes, PortraitPatchKind.Prefix, list, scopes);
            AppendPatchList(info.Postfixes, PortraitPatchKind.Postfix, list);
            AppendPatchList(info.Transpilers, PortraitPatchKind.Transpiler, list);
            AppendPatchList(info.Finalizers, PortraitPatchKind.Finalizer, list);
            return list;
        }

        // Some mods ask Harmony to rebuild callers after protecting an accessor
        // from inlining. Only the literal IL identity function is transparent.
        // Inspect metadata only. Never invoke a transpiler to decide whether to trust it.
        internal static bool IsIdentityTranspiler(MethodInfo method) {
            try {
                if (method == null || !method.IsStatic || method.IsGenericMethod || method.ContainsGenericParameters ||
                    (method.CallingConvention & CallingConventions.VarArgs) != 0 ||
                    method.ReturnType != typeof(IEnumerable<CodeInstruction>)) return false;
                ParameterInfo[] args = method.GetParameters();
                if (args.Length != 1 || args[0].ParameterType != method.ReturnType ||
                    Harmony.GetPatchInfo(method) != null) return false;
                MethodBody body = method.GetMethodBody();
                if (body == null || body.ExceptionHandlingClauses.Count != 0) return false;
                byte[] il = body.GetILAsByteArray();
                return il != null && il.Length == 2 && il[0] == 0x02 && il[1] == 0x2A; // ldarg.0, ret
            } catch (Exception) {
                return false;
            }
        }

        private static void AppendPatchList(IList<Patch> patches, PortraitPatchKind kind, List<PortraitPatchDescriptor> dest, List<Type> scopes = null) {
            if (patches == null) return;
            for (int i = 0; i < patches.Count; i++) {
                Patch p = patches[i];
                if (p == null || p.PatchMethod == null || p.PatchMethod.DeclaringType == null) continue;
                if (kind == PortraitPatchKind.Transpiler && IsIdentityTranspiler(p.PatchMethod)) continue;
                if (scopes != null && kind == PortraitPatchKind.Prefix) {
                    Type type = ScopedPortraitPrefix(p.PatchMethod);
                    if (type != null) {
                        if (!scopes.Contains(type)) scopes.Add(type);
                        continue;
                    }
                }
                Assembly ownerAsm = p.PatchMethod.DeclaringType.Assembly;
                string asmName = null;
                Guid mvid = Guid.Empty;
                try { asmName = ownerAsm.GetName().Name; } catch {}
                try { mvid = ownerAsm.ManifestModule.ModuleVersionId; } catch {}
                string retName = p.PatchMethod.ReturnType != null ? p.PatchMethod.ReturnType.FullName : null;
                ParameterInfo[] parms = p.PatchMethod.GetParameters();
                string[] paramTypes = null;
                if (parms != null) {
                    paramTypes = new string[parms.Length];
                    for (int k = 0; k < parms.Length; k++) {
                        paramTypes[k] = parms[k].ParameterType != null ? parms[k].ParameterType.FullName : null;
                    }
                }
                dest.Add(new PortraitPatchDescriptor {
                    Kind = kind,
                    AssemblyName = asmName,
                    DeclaringTypeFullName = p.PatchMethod.DeclaringType.FullName,
                    MethodName = p.PatchMethod.Name,
                    ReturnTypeFullName = retName,
                    ParameterCount = parms != null ? parms.Length : 0,
                    ParameterTypeFullNames = paramTypes,
                    ModuleVersionId = mvid,
                    VerifiedTarotType = asmName == "ClaudeFool" && VerifyTarotPostfix(p.PatchMethod) ? p.PatchMethod.DeclaringType : null,
                    VerifiedRitsuPath = asmName == "STS2-RitsuLib.Runtime" && VerifyRitsuPath(p.PatchMethod)
                });
            }
        }

        private static bool TryBindCznCoreClaimChecker(out Func<CardModel, bool> checker) {
            checker = null;
            try {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                Assembly cznAsm = null;
                for (int i = 0; i < loaded.Length; i++) {
                    string n = null;
                    try { n = loaded[i].GetName().Name; } catch {}
                    if (string.Equals(n, "CznCore", StringComparison.OrdinalIgnoreCase)) {
                        cznAsm = loaded[i];
                        break;
                    }
                }
                if (cznAsm == null) return false;

                Type svcType = cznAsm.GetType("CznCore.Presentation.BundledSkinCardArtService", false);
                if (svcType == null) return false;

                FieldInfo fSnapshot = svcType.GetField("_snapshot", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                MethodInfo mResolve = svcType.GetMethod("Resolve", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (fSnapshot == null || mResolve == null) return false;

                ParameterInfo[] rParams = mResolve.GetParameters();
                if (rParams.Length != 2 || rParams[1].ParameterType != typeof(string)) return false;

                checker = delegate(CardModel card) {
                    if (card == null) return false;
                    object snap = fSnapshot.GetValue(null);
                    if (snap == null) return false;
                    Type t = card.GetType();
                    string cardId = t.FullName ?? t.Name;
                    object owner = mResolve.Invoke(null, new object[] { snap, cardId });
                    return owner != null;
                };
                return true;
            } catch {
                return false;
            }
        }

        internal static bool IsStringKeyedDictionaryType(Type type) {
            if (type == null) return false;
            if (type.IsInterface && type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IDictionary<,>)) {
                Type[] args = type.GetGenericArguments();
                return args.Length == 2 && args[0] == typeof(string);
            }
            Type[] ifaces = type.GetInterfaces();
            for (int i = 0; i < ifaces.Length; i++) {
                Type iface = ifaces[i];
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IDictionary<,>)) {
                    Type[] args = iface.GetGenericArguments();
                    if (args.Length == 2 && args[0] == typeof(string)) {
                        return true;
                    }
                }
            }
            return false;
        }

        internal static bool TryBindClaudeFoolClaimCheckerFromType(Type tarotType, out Func<CardModel, bool> checker) {
            checker = null;
            if (tarotType == null) return false;
            try {
                FieldInfo fById = tarotType.GetField("ById", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (fById == null || !typeof(IDictionary).IsAssignableFrom(fById.FieldType) || !IsStringKeyedDictionaryType(fById.FieldType)) {
                    return false;
                }

                IDictionary initial = fById.GetValue(null) as IDictionary;
                if (initial == null || !IsStringKeyedDictionaryType(initial.GetType())) {
                    return false;
                }

                checker = delegate(CardModel card) {
                    if (card == null) return false;
                    IDictionary byId = fById.GetValue(null) as IDictionary;
                    if (byId == null || !IsStringKeyedDictionaryType(byId.GetType())) return true;
                    string entry = (card.Id != null) ? card.Id.Entry : null;
                    return byId.Contains(entry ?? string.Empty);
                };
                return true;
            } catch {
                return false;
            }
        }
    }

    internal static class RunExternalPortraitWarmupAdapter {
        private static bool _installAttempted;
        private static bool _installed;
        private static string _statusTag = "NotInstalled";
        private static string _packsTag = "none";
        private static long _runLaunchCount;
        private static long _runCleanUpCount;
        private static long _skippedNonVerifiedCount;
        private static long _skippedClaimedByOtherCount;

        public static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableRunExternalPortraitWarmup || registry == null) return;
            if (_installAttempted) return;
            _installAttempted = true;

            string adapterKey = PatchRegistry.BuildModuleKey("RunExternalPortraitWarmup", typeof(RunManager).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) {
                _installed = true;
                _statusTag = "Active(Reused)";
                return;
            }

            if (!WarmupActivityGate.EnsureInstalled(registry)) {
                _statusTag = "Failed(WarmupActivityGate)";
                SharedVisualPreloadManager.MarkDisabledByRunHookFailure("WarmupActivityGateFailed");
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                string err;
                MethodInfo mLaunch = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(RunManager),
                    "Launch",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(RunState),
                    Type.EmptyTypes,
                    out err
                );
                if (mLaunch == null) {
                    registry.Record(adapterKey, "RunManager.Launch()", HookInstallStatus.Unsupported, err ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo postLaunch = typeof(RunExternalPortraitWarmupAdapter).GetMethod("AfterRunLaunch", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "RunManager.Launch()[B1]", mLaunch, false, typeof(RunState), Type.EmptyTypes, null, postLaunch, null, applied)) {
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mCleanUp = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(RunManager),
                    "CleanUp",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(void),
                    new Type[] { typeof(bool) },
                    out err
                );
                if (mCleanUp == null) {
                    registry.Record(adapterKey, "RunManager.CleanUp(bool)", HookInstallStatus.Unsupported, err ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo postClean = typeof(RunExternalPortraitWarmupAdapter).GetMethod("AfterRunCleanUp", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "RunManager.CleanUp(bool)[B1]", mCleanUp, false, typeof(void), new Type[] { typeof(bool) }, null, postClean, null, applied)) {
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mMenu = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(NGame),
                    "ReturnToMainMenu",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(Task),
                    Type.EmptyTypes,
                    out err
                );
                if (mMenu == null) {
                    registry.Record(adapterKey, "NGame.ReturnToMainMenu()", HookInstallStatus.Unsupported, err ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo preMenu = typeof(RunExternalPortraitWarmupAdapter).GetMethod("BeforeReturnToMainMenu", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "NGame.ReturnToMainMenu()[B1]", mMenu, false, typeof(Task), Type.EmptyTypes, preMenu, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }

                return AdapterInstallResult.Completed;
            });

            if (ok) {
                _installed = true;
                _statusTag = "Active(Armed)";
            } else {
                _installed = false;
                _statusTag = "Failed(Hooks)";
                SharedVisualPreloadManager.MarkDisabledByRunHookFailure("LifecycleHooksFailed");
            }
        }

        private static void AfterRunLaunch(RunState __result) {
            if (__result == null) return;
            SharedVisualPreloadManager.OnRunLaunched(__result);
        }

        private static void AfterRunCleanUp() {
            _runCleanUpCount++;
            SharedVisualPreloadManager.OnRunCleanedUp("RunCleanUp");
        }

        private static void BeforeReturnToMainMenu() {
            SharedVisualPreloadManager.OnRunCleanedUp("ReturnToMainMenu");
        }

        internal static void OnRunLaunched(RunState state, SharedVisualPreloadCoordinator coordinator) {
            if (state == null || coordinator == null) return;
            _runLaunchCount++;

            string packsTag;
            List<string> prefixes = RunExternalPortraitGuard.ResolveActiveVerifiedPrefixes(out packsTag);
            _packsTag = packsTag;
            if (prefixes.Count == 0) {
                _statusTag = "Active(NoVerifiedPacks)";
                return;
            }

            Func<CardModel, bool> isClaimedByOther;
            string guardFailReason;
            bool deckOnly;
            if (!RunExternalPortraitGuard.AuditRuntimePortraitHooks(out isClaimedByOther, out deckOnly, out guardFailReason)) {
                _statusTag = "Skipped(" + (guardFailReason ?? "UnknownPatch") + ")";
                GD.PushWarning("[Sts2PerfCompatFix] RunExternalPortraitWarmup skipped on launch: " + _statusTag);
                return;
            }

            WarmupActivityGate.TrackRunPortraitActivities = true;
            _statusTag = (deckOnly ? "Limited(DeckPaths:" : "Active(") + _packsTag + ")";

            IReadOnlyList<Player> players = null;
            try { players = state.Players; } catch {}
            if (players == null || players.Count == 0) return;

            bool isMultiplayer = players.Count > 1;

            // With unverified final textures, restrict speculative reads to at
            // most eight distinct, verified image paths across the entire party.
            int remaining = 8;
            // Priority 1: Players' current decks first so opening hand & early draw piles warm first.
            for (int p = 0; p < players.Count; p++) {
                Player player = players[p];
                if (player == null) continue;
                try {
                    if (player.Deck != null && player.Deck.Cards != null) {
                        IReadOnlyList<CardModel> deckCards = player.Deck.Cards;
                        for (int i = 0; i < deckCards.Count; i++) {
                            if (TryEnqueueIfVerifiedExternalPortrait(deckCards[i], prefixes, isClaimedByOther, coordinator, true)
                                && deckOnly && --remaining == 0) return;
                        }
                    }
                } catch {}
            }

            if (deckOnly) return;

            // Priority 2: Character card pools (covers rewards, shops, discovery, and generated cards).
            for (int p = 0; p < players.Count; p++) {
                Player player = players[p];
                if (player == null || player.Character == null || player.Character.CardPool == null) continue;
                try {
                    foreach (CardModel card in player.Character.CardPool.AllCards) {
                        if (!isMultiplayer && card != null && card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly) {
                            continue;
                        }
                        TryEnqueueIfVerifiedExternalPortrait(card, prefixes, isClaimedByOther, coordinator, false);
                    }
                } catch {}
            }

            // Priority 3: Shared card pools (captures curses/colorless/status replacements inside verified packs, e.g. AscendersBane/Apparition).
            try {
                foreach (CardPoolModel pool in ModelDb.AllSharedCardPools) {
                    if (pool == null) continue;
                    foreach (CardModel card in pool.AllCards) {
                        if (!isMultiplayer && card != null && card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly) {
                            continue;
                        }
                        TryEnqueueIfVerifiedExternalPortrait(card, prefixes, isClaimedByOther, coordinator, false);
                    }
                }
            } catch {}
        }

        private static bool TryEnqueueIfVerifiedExternalPortrait(
            CardModel card,
            IReadOnlyList<string> verifiedPrefixes,
            Func<CardModel, bool> isClaimedByOther,
            SharedVisualPreloadCoordinator coordinator,
            bool highPriority
        ) {
            if (card == null) return false;
            if (!RunExternalPortraitGuard.IsVanillaCardModelType(card)) {
                _skippedNonVerifiedCount++;
                return false;
            }
            try {
                if (isClaimedByOther != null && isClaimedByOther(card)) {
                    _skippedClaimedByOtherCount++;
                    return false;
                }
            } catch {
                // Fail-closed per candidate on unexpected external mod error.
                _skippedClaimedByOtherCount++;
                return false;
            }

            string path = null;
            try { path = card.PortraitPath; } catch {}
            if (!RunExternalPortraitGuard.IsAllowedPathPrefix(path, verifiedPrefixes) || !TextureSheet.Allowed(path)) {
                _skippedNonVerifiedCount++;
                return false;
            }
            return coordinator.EnqueueCandidate(path, PreloadRetentionScope.RunExternalPortrait, highPriority);
        }

        public static RunExternalPortraitStats GetStatsSnapshot() {
            RunExternalPortraitStats stats = new RunExternalPortraitStats();
            stats.StatusTag = _installed
                ? (SharedVisualPreloadManager.DisabledByRunHookFailure ? ("Disabled(" + (SharedVisualPreloadManager.RunHookFailureReason ?? "HookFail") + ")") : _statusTag)
                : _statusTag;
            stats.PacksTag = _packsTag ?? "none";
            stats.RunLaunchCount = _runLaunchCount;
            stats.RunCleanUpCount = _runCleanUpCount;
            stats.SkippedNonVerifiedCount = _skippedNonVerifiedCount;
            stats.SkippedClaimedByOtherCount = _skippedClaimedByOtherCount;
            stats.Warmup = SharedVisualPreloadManager.GetRunSnapshot();
            return stats;
        }
    }
}
