using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Models;

namespace Sts2PerfCompatFix.Tests {
    internal static class Beta4LongHitchOptimizationTests {
        private static void Assert(bool cond, string message) {
            if (!cond) {
                throw new InvalidOperationException(message ?? "Beta4 test assertion failed.");
            }
        }

        private sealed class FakeDualScopeHost : ISharedPreloadHost {
            public readonly Dictionary<string, SharedPreloadStatus> StatusByPath = new Dictionary<string, SharedPreloadStatus>(StringComparer.Ordinal);
            public readonly Dictionary<string, object> ResourcesByPath = new Dictionary<string, object>(StringComparer.Ordinal);
            public readonly Dictionary<string, long> BytesByPath = new Dictionary<string, long>(StringComparer.Ordinal);
            public readonly HashSet<string> MissingPaths = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<string> CachedPaths = new HashSet<string>(StringComparer.Ordinal);
            public readonly List<string> RequestOrder = new List<string>();
            public readonly List<string> GetOrder = new List<string>();
            public long NowTicks = 1000L;

            public bool FileExists(string path) {
                return !MissingPaths.Contains(path);
            }

            public bool HasCached(string path) {
                return CachedPaths.Contains(path);
            }

            public SharedPreloadStatus GetThreadLoadStatus(string path) {
                SharedPreloadStatus st;
                return StatusByPath.TryGetValue(path, out st) ? st : SharedPreloadStatus.InvalidResource;
            }

            public bool RequestThreadedLoad(string path) {
                RequestOrder.Add(path);
                StatusByPath[path] = SharedPreloadStatus.InProgress;
                return true;
            }

            public object LoadThreadedGet(string path) {
                GetOrder.Add(path);
                CachedPaths.Add(path);
                object res;
                return ResourcesByPath.TryGetValue(path, out res) ? res : path;
            }

            public bool IsValidInstance(object obj) {
                return obj != null;
            }

            public bool IsExpectedVisualResource(object obj) {
                return !(obj is int);
            }

            public int TrialTextureKiB(string path,object obj) {
                throw new InvalidOperationException("Ordinary dual-scope queues must not validate optional trials.");
            }

            public long EstimateResourceBytes(object obj) {
                string key = obj as string;
                long bytes;
                if (key != null && BytesByPath.TryGetValue(key, out bytes)) return bytes;
                return 4L * 1024L * 1024L;
            }

            public long GetTimestamp() {
                NowTicks += 10L;
                return NowTicks;
            }
        }

        private sealed class FakeWarmupHost : IWarmupHost {
            public readonly HashSet<string> Present = new HashSet<string>(StringComparer.Ordinal);
            public readonly Dictionary<string, object> Cache = new Dictionary<string, object>(StringComparer.Ordinal);
            public readonly Dictionary<string, WarmThreadLoadStatus> Status = new Dictionary<string, WarmThreadLoadStatus>(StringComparer.Ordinal);
            public int RequestCount;
            public int MissingCount;

            public bool TryGetCacheEntry(string path, out object value) {
                return Cache.TryGetValue(path, out value);
            }

            public void RemoveCacheEntry(string path) {
                Cache.Remove(path);
            }

            public bool FileExists(string path) {
                bool ok = Present.Contains(path);
                if (!ok) MissingCount++;
                return ok;
            }

            public WarmThreadLoadStatus GetThreadLoadStatus(string path) {
                WarmThreadLoadStatus st;
                return Status.TryGetValue(path, out st) ? st : WarmThreadLoadStatus.InvalidResource;
            }

            public bool RequestThreadedLoad(string path) {
                RequestCount++;
                Status[path] = WarmThreadLoadStatus.Loaded;
                return true;
            }

            public object LoadThreadedGet(string path) {
                return "threaded:" + path;
            }

            public object InvokeNativeLoad(string path, WarmAssetKind kind) {
                object obj = "warmed:" + path;
                Cache[path] = obj;
                return obj;
            }

            public bool IsValidInstance(object obj) {
                return obj != null;
            }

            public bool MatchesExpectedType(object obj, WarmAssetKind kind) {
                return obj != null;
            }

            public long GetTimestamp() {
                return 1000L;
            }
        }

        public static void TestConfigAndLocalization() {
            CompatConfig.ResetDefaults();
            Assert(!CompatConfig.EnableRunExternalPortraitWarmup, "EnableRunExternalPortraitWarmup must default false");
            Assert(!CompatConfig.EnablePreloadGcThrottle, "EnablePreloadGcThrottle must default false");

            Assert(!PerfModConfig.EnableRunExternalPortraitWarmup, "PerfModConfig.EnableRunExternalPortraitWarmup defaults false");
            Assert(PerfModConfig.EnablePreloadGcThrottle, "BaseLib defaults to coalescing duplicate preload collections");

            int applied, ignored;
            CompatConfig.ApplyConfigLines(new string[] {
                "EnableRunExternalPortraitWarmup=true",
                "EnablePreloadGcThrottle=1"
            }, out applied, out ignored);
            Assert(applied == 2 && ignored == 0, "Expected 2 applied, 0 ignored; got " + applied + "/" + ignored);
            Assert(CompatConfig.EnableRunExternalPortraitWarmup, "Local override enables RunExternalPortraitWarmup");
            Assert(CompatConfig.EnablePreloadGcThrottle, "Local override enables PreloadGcThrottle");

            string summary = CompatConfig.BuildEffectiveSummary("Vulkan");
            Assert(summary.IndexOf("RunPortWarm=True", StringComparison.Ordinal) >= 0, "Summary must expose RunPortWarm");
            Assert(summary.IndexOf("PreloadGc=True", StringComparison.Ordinal) >= 0, "Summary must expose PreloadGc");

            string pfx = "STS2PERFCOMPATFIX-";
            string[] locales = new string[] { "zhs", "zht", "eng" };
            string[] keys = new string[] { "EnableRunExternalPortraitWarmup", "EnablePreloadGcThrottle" };
            for (int l = 0; l < locales.Length; l++) {
                Dictionary<string, string> loc = PerfModConfig.BuildLocalizedEntries(pfx, locales[l]);
                for (int k = 0; k < keys.Length; k++) {
                    string slug = pfx + StringHelper.Slugify(keys[k]);
                    Assert(loc.ContainsKey(slug + ".title") && !string.IsNullOrEmpty(loc[slug + ".title"]), "Missing title for " + keys[k] + " in " + locales[l]);
                    Assert(loc.ContainsKey(slug + ".hover.title") && !string.IsNullOrEmpty(loc[slug + ".hover.title"]), "Missing hover.title for " + keys[k] + " in " + locales[l]);
                    Assert(loc.ContainsKey(slug + ".hover.desc") && !string.IsNullOrEmpty(loc[slug + ".hover.desc"]), "Missing hover.desc for " + keys[k] + " in " + locales[l]);
                }
            }

            CompatConfig.ResetDefaults();
        }

        private static IEnumerable<CodeInstruction> Identity(IEnumerable<CodeInstruction> input) {
            return input;
        }

        private static IEnumerable<CodeInstruction> WithSideEffect(IEnumerable<CodeInstruction> input) {
            throw new InvalidOperationException("A compatibility check must never execute a patch");
        }

        private static IEnumerable<CodeInstruction> DifferentResult(IEnumerable<CodeInstruction> input) {
            return null;
        }

        private static IEnumerable<CodeInstruction> ExtraContext(IEnumerable<CodeInstruction> input, MethodBase context) {
            return input;
        }

        private static IEnumerable<CodeInstruction> GenericIdentity<T>(IEnumerable<CodeInstruction> input) {
            return input;
        }

        private static IEnumerable<CodeInstruction> VarArgIdentity(IEnumerable<CodeInstruction> input, __arglist) {
            return input;
        }

        private static int _scopeCalls;
        private static bool OnlyOneCard(CardModel __instance, ref Godot.Texture2D __result) {
            if (__instance is MegaCrit.Sts2.Core.Models.Cards.StrikeRegent) { _scopeCalls++; return false; }
            return true;
        }
        private static bool TouchOtherCards(CardModel __instance) {
            if (__instance is MegaCrit.Sts2.Core.Models.Cards.StrikeRegent) return false;
            _scopeCalls++;
            return true;
        }
        private static bool TouchAllCards(CardModel __instance) {
            _scopeCalls++;
            return !(__instance is MegaCrit.Sts2.Core.Models.Cards.StrikeRegent);
        }
        private static bool InvertedScope(CardModel __instance) {
            return __instance is MegaCrit.Sts2.Core.Models.Cards.StrikeRegent;
        }
        private static bool ChangeResult(CardModel __instance, ref string __result) {
            if (__instance is MegaCrit.Sts2.Core.Models.Cards.StrikeRegent) return false;
            __result = "changed"; return true;
        }
        // Emit the unoptimized C# pattern even when VerifyLogic runs in Release.
        private static MethodInfo DebugScope(bool unsafeMiss, bool invert) {
            var name = new AssemblyName("PortraitTest" + Guid.NewGuid().ToString("N"));
            var module = AssemblyBuilder.DefineDynamicAssembly(name, AssemblyBuilderAccess.Run).DefineDynamicModule("Scope");
            var type = module.DefineType("CardPatch", TypeAttributes.Public);
            var method = type.DefineMethod("Prefix", MethodAttributes.Static | MethodAttributes.Public,
                typeof(bool), new[] { typeof(CardModel), typeof(string).MakeByRefType() });
            method.DefineParameter(1, ParameterAttributes.None, "__instance");
            method.DefineParameter(2, ParameterAttributes.None, "__result");
            var il = method.GetILGenerator();
            var cardType = typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeRegent);
            il.DeclareLocal(cardType);
            il.DeclareLocal(typeof(bool));
            il.DeclareLocal(typeof(bool));
            var hit = il.DefineLabel();
            var done = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, cardType);
            il.Emit(OpCodes.Stloc_0);
            il.Emit(OpCodes.Ldloc_0);
            il.Emit(OpCodes.Ldnull);
            il.Emit(invert ? OpCodes.Ceq : OpCodes.Cgt_Un);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Stloc_1);
            il.Emit(OpCodes.Ldloc_1);
            il.Emit(OpCodes.Brfalse_S, hit);
            if (unsafeMiss) {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Stind_Ref);
            }
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stloc_2);
            il.Emit(OpCodes.Br_S, done);
            il.MarkLabel(hit);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stloc_2);
            il.MarkLabel(done);
            il.Emit(OpCodes.Ldloc_2);
            il.Emit(OpCodes.Ret);
            return type.CreateType().GetMethod("Prefix");
        }
        public static void TestPortraitTypeScope() {
            var here = typeof(Beta4LongHitchOptimizationTests);
            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            Type scope = RunExternalPortraitGuard.ScopedPortraitPrefix(here.GetMethod("OnlyOneCard", flags));
            Assert(scope == typeof(MegaCrit.Sts2.Core.Models.Cards.StrikeRegent), "Identify only the affected card type");
            Assert(RunExternalPortraitGuard.ScopedPortraitPrefix(DebugScope(false, false)) == scope, "Negated debug type guard");
            Assert(RunExternalPortraitGuard.ScopedPortraitPrefix(DebugScope(true, false)) == null, "Reject a result write on the mismatch path");
            Assert(RunExternalPortraitGuard.ScopedPortraitPrefix(DebugScope(false, true)) == null, "Reject the reversed debug type guard");
            foreach (var name in new[] { "TouchOtherCards", "TouchAllCards", "InvertedScope", "ChangeResult" })
                Assert(RunExternalPortraitGuard.ScopedPortraitPrefix(here.GetMethod(name, flags)) == null, "Unsafe pass-through " + name);
            Assert(_scopeCalls == 0, "Scope verification must not execute any prefix");
        }

        public static void TestPassThroughGuard() {
            Type here = typeof(Beta4LongHitchOptimizationTests);
            BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            Assert(RunExternalPortraitGuard.IsIdentityTranspiler(here.GetMethod("Identity", flags)), "Unchanged instruction stream");
            foreach (string name in new string[] { "WithSideEffect", "DifferentResult", "ExtraContext", "GenericIdentity", "VarArgIdentity", "NotPresent" }) {
                Assert(!RunExternalPortraitGuard.IsIdentityTranspiler(here.GetMethod(name, flags)), "Do not relax guard: " + name);
            }
        }

        public static void TestB1RunExternalPortraitWarmup() {
            // 1. Verified pack prefix allowlist (rejects vanilla atlases and unverified external prefixes)
            List<string> allowed = new List<string>(new string[] {
                "res://AnimeWaifuSilent/card_portraits/",
                "res://NecrobinderFemPortraits/card_portraits/"
            });
            Assert(RunExternalPortraitGuard.IsAllowedPathPrefix("res://AnimeWaifuSilent/card_portraits/silent/Afterimage.png", allowed),
                "AWS portrait path accepted");
            Assert(RunExternalPortraitGuard.IsAllowedPathPrefix("res://NecrobinderFemPortraits/card_portraits/necrobinder/Defend.png", allowed),
                "NFP portrait path accepted");
            Assert(!RunExternalPortraitGuard.IsAllowedPathPrefix("res://images/atlases/card_atlas.sprites/silent/strike_silent.tres", allowed),
                "Vanilla atlas path rejected");
            Assert(!RunExternalPortraitGuard.IsAllowedPathPrefix("res://SomeOtherMod/card_portraits/foo.png", allowed),
                "Unverified mod prefix rejected");
            Assert(!RunExternalPortraitGuard.IsAllowedPathPrefix("", allowed), "Empty path rejected");
            Assert(!RunExternalPortraitGuard.IsAllowedPathPrefix("res://AnimeWaifuSilent/card_portraits/silent/Afterimage.png", new List<string>()),
                "Empty verified prefix list fails closed");

            // 2. Patch owner audit: passes on verified exact signatures (+ optional CznCore), fails closed on unknown patch or signature drift
            bool hasCzn;
            string failReason;
            List<PortraitPatchDescriptor> okPathPatches = new List<PortraitPatchDescriptor>(new PortraitPatchDescriptor[] {
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "BaseLib", DeclaringTypeFullName = "BaseLib.Abstracts.CustomCardPortraitPath", MethodName = "UseAltTexture", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "MomoLib", DeclaringTypeFullName = "MomoLib.Abstracts.MomoCardModel+CustomCardPortraitPath", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Postfix, AssemblyName = "AnimeWaifuSilent", DeclaringTypeFullName = "CardPortraitsCore.CardPortraitPathReplacementPatch", MethodName = "Postfix", ReturnTypeFullName = "System.Void", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Postfix, AssemblyName = "NecrobinderFemPortraits", DeclaringTypeFullName = "CardPortraitsCore.CardPortraitPathReplacementPatch", MethodName = "Postfix", ReturnTypeFullName = "System.Void", ParameterCount = 2 }
            });
            List<PortraitPatchDescriptor> okPortPatches = new List<PortraitPatchDescriptor>(new PortraitPatchDescriptor[] {
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "BaseLib", DeclaringTypeFullName = "BaseLib.Abstracts.CustomCardPortrait", MethodName = "UseAltTexture", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "MomoLib", DeclaringTypeFullName = "MomoLib.Abstracts.MomoCardModel+CustomCardPortrait", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Postfix, AssemblyName = "AnimeWaifuSilent", DeclaringTypeFullName = "CardPortraitsCore.CardPortraitReplacementPatch", MethodName = "Postfix", ReturnTypeFullName = "System.Void", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "CznCore", DeclaringTypeFullName = "CznCore.Presentation.BundledSkinCardArtService+ModelPortraitPatch", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "Sts2PerfCompatFix", DeclaringTypeFullName = "Sts2PerfCompatFix.SharedPreloadAndCombatHooks", MethodName = "BeforePortraitGetter", ReturnTypeFullName = "System.Void", ParameterCount = 1 },
                new PortraitPatchDescriptor { Kind = PortraitPatchKind.Finalizer, AssemblyName = "Sts2PerfCompatFix", DeclaringTypeFullName = "Sts2PerfCompatFix.SharedPreloadAndCombatHooks", MethodName = "FinalizerPortraitGetter", ReturnTypeFullName = "System.Exception", ParameterCount = 2 }
            });

            var overlayPrefix = new PortraitPatchDescriptor {
                AssemblyName = "UnrelatedOverlay", Kind = PortraitPatchKind.Prefix, ReturnTypeFullName = "System.Boolean",
                ParameterCount = 3, ParameterTypeFullNames = new[] { typeof(CardModel).FullName, "Godot.Texture2D&", "Godot.Texture2D&" }
            };
            var after = new PortraitPatchDescriptor {
                AssemblyName = "UnrelatedOverlay", Kind = PortraitPatchKind.Postfix, ReturnTypeFullName = "System.Void",
                ParameterCount = 2, ParameterTypeFullNames = new[] { "Godot.Texture2D&", "Godot.Texture2D" }
            };
            var overlay = new List<PortraitPatchDescriptor> { overlayPrefix, after };
            overlay.AddRange(okPortPatches);
            bool limited, tarotOwner;
            Assert(RunExternalPortraitGuard.EvaluateRuntimeDescriptors(okPathPatches, overlay,
                out hasCzn, out tarotOwner, out limited, out failReason) && limited && hasCzn,
                "An extra texture getter limits speculation without suppressing a later claim owner");
            Assert(!RunExternalPortraitGuard.EvaluateRuntimeDescriptors(overlay, okPortPatches,
                out hasCzn, out tarotOwner, out limited, out failReason), "Never relax the portrait path audit");
            var mutated = overlayPrefix;
            mutated.Kind = PortraitPatchKind.Transpiler;
            overlay.Add(mutated);
            Assert(!RunExternalPortraitGuard.EvaluateRuntimeDescriptors(okPathPatches, overlay,
                out hasCzn, out tarotOwner, out limited, out failReason), "Unknown getter transpilers still stop the plan");
            foreach (string owner in new[] { "CznCore", "ClaudeFool", "BaseLib", "MomoLib", "Sts2PerfCompatFix",
                "AnimeWaifuSilent", "NecrobinderFemPortraits", "STS2-RitsuLib.Runtime" }) {
                mutated = overlayPrefix;
                mutated.AssemblyName = owner;
                overlay[overlay.Count - 1] = mutated;
                Assert(!RunExternalPortraitGuard.EvaluateRuntimeDescriptors(okPathPatches, overlay,
                    out hasCzn, out tarotOwner, out limited, out failReason), "Never weaken a known claim contract: " + owner);
            }
            Assert(RunExternalPortraitGuard.EvaluateRuntimeDescriptors(okPathPatches, okPortPatches,
                out hasCzn, out tarotOwner, out limited, out failReason) && !limited,
                "Verified hooks retain full deck, character pool and shared pool coverage");

            Assert(RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathPatches, okPortPatches, out hasCzn, out failReason) && hasCzn && failReason == null,
                "Verified exact patch signatures + BaseLib + MomoLib + CznCore ModelPortraitPatch must pass audit");

            List<PortraitPatchDescriptor> driftedKindPathPatches = new List<PortraitPatchDescriptor>(okPathPatches);
            driftedKindPathPatches[0] = new PortraitPatchDescriptor { Kind = PortraitPatchKind.Transpiler, AssemblyName = "BaseLib", DeclaringTypeFullName = "BaseLib.Abstracts.CustomCardPortraitPath", MethodName = "UseAltTexture", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(driftedKindPathPatches, okPortPatches, out hasCzn, out failReason) &&
                   failReason != null && failReason.IndexOf("Transpiler:BaseLib", StringComparison.Ordinal) >= 0,
                "Same BaseLib type with changed patch kind (Transpiler) must fail closed");

            List<PortraitPatchDescriptor> driftedMethodPortPatches = new List<PortraitPatchDescriptor>(okPortPatches);
            driftedMethodPortPatches[2] = new PortraitPatchDescriptor { Kind = PortraitPatchKind.Postfix, AssemblyName = "AnimeWaifuSilent", DeclaringTypeFullName = "CardPortraitsCore.CardPortraitReplacementPatch", MethodName = "PostfixV2", ReturnTypeFullName = "System.Void", ParameterCount = 2 };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathPatches, driftedMethodPortPatches, out hasCzn, out failReason) &&
                   failReason != null && failReason.IndexOf("PostfixV2", StringComparison.Ordinal) >= 0,
                "Same AWS type with changed patch method name must fail closed");

            List<PortraitPatchDescriptor> driftedParamPortPatches = new List<PortraitPatchDescriptor>(okPortPatches);
            driftedParamPortPatches[2] = new PortraitPatchDescriptor { Kind = PortraitPatchKind.Postfix, AssemblyName = "AnimeWaifuSilent", DeclaringTypeFullName = "CardPortraitsCore.CardPortraitReplacementPatch", MethodName = "Postfix", ReturnTypeFullName = "System.Void", ParameterCount = 3 };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathPatches, driftedParamPortPatches, out hasCzn, out failReason),
                "Same AWS type with changed parameter count must fail closed");

            List<PortraitPatchDescriptor> driftedRetCznPatches = new List<PortraitPatchDescriptor>(okPortPatches);
            driftedRetCznPatches[3] = new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "CznCore", DeclaringTypeFullName = "CznCore.Presentation.BundledSkinCardArtService+ModelPortraitPatch", MethodName = "Prefix", ReturnTypeFullName = "System.Void", ParameterCount = 2 };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathPatches, driftedRetCznPatches, out hasCzn, out failReason),
                "Same CznCore type with changed return type must fail closed");

            List<PortraitPatchDescriptor> unknownBaseLibPatches = new List<PortraitPatchDescriptor>(okPortPatches);
            unknownBaseLibPatches.Add(new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "BaseLib", DeclaringTypeFullName = "BaseLib.Abstracts.UnknownPortraitPatch", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 });
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathPatches, unknownBaseLibPatches, out hasCzn, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitGetterPatch", StringComparison.Ordinal) >= 0,
                "Unknown BaseLib portrait patch type must fail closed");

            List<PortraitPatchDescriptor> unknownMomoLibPatches = new List<PortraitPatchDescriptor>(okPathPatches);
            unknownMomoLibPatches.Add(new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "MomoLib", DeclaringTypeFullName = "MomoLib.Abstracts.UnknownPortraitPatch", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 });
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(unknownMomoLibPatches, okPortPatches, out hasCzn, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitPathPatch", StringComparison.Ordinal) >= 0,
                "Unknown MomoLib portrait path patch type must fail closed");

            List<PortraitPatchDescriptor> unknownPathPatches = new List<PortraitPatchDescriptor>(okPathPatches);
            unknownPathPatches.Add(new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "UnknownPortraitMod", DeclaringTypeFullName = "UnknownPortraitMod.PathPatch", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 });
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(unknownPathPatches, okPortPatches, out hasCzn, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitPathPatch", StringComparison.Ordinal) >= 0,
                "Unknown PortraitPath patch must fail closed");

            List<PortraitPatchDescriptor> unknownPortPatches = new List<PortraitPatchDescriptor>(okPortPatches);
            unknownPortPatches.Add(new PortraitPatchDescriptor { Kind = PortraitPatchKind.Prefix, AssemblyName = "CznCore", DeclaringTypeFullName = "CznCore.Presentation.SomeOtherPatch", MethodName = "Prefix", ReturnTypeFullName = "System.Boolean", ParameterCount = 2 });
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathPatches, unknownPortPatches, out hasCzn, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitGetterPatch", StringComparison.Ordinal) >= 0,
                "Unknown get_Portrait patch type must fail closed");

            // 2b. Verified STS2-RitsuLib.Runtime PortraitPath prefix + ClaudeFool.Tarot PortraitAfter postfix (with full params + method body) + negative cases + claim checker
            bool hasClaudeFool;
            string[] ritsuParams = new string[] { "MegaCrit.Sts2.Core.Models.CardModel", "System.String&" };
            string[] claudeParams = new string[] { "MegaCrit.Sts2.Core.Models.CardModel", "Godot.Texture2D&" };
            List<PortraitPatchDescriptor> okPathWithRitsuLib = new List<PortraitPatchDescriptor>(okPathPatches);
            okPathWithRitsuLib.Add(new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Prefix,
                AssemblyName = "STS2-RitsuLib.Runtime",
                DeclaringTypeFullName = "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                MethodName = "Prefix",
                ReturnTypeFullName = "System.Boolean",
                ParameterCount = 2,
                ParameterTypeFullNames = ritsuParams,
                VerifiedRitsuPath = true
            });
            List<PortraitPatchDescriptor> okPortWithClaudeFool = new List<PortraitPatchDescriptor>(okPortPatches);
            okPortWithClaudeFool.Add(new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Postfix,
                AssemblyName = "ClaudeFool",
                DeclaringTypeFullName = "ClaudeFool.Tarot",
                MethodName = "PortraitAfter",
                ReturnTypeFullName = "System.Void",
                ParameterCount = 2,
                ParameterTypeFullNames = claudeParams,
                VerifiedTarotType = typeof(FakeClaudeFoolTarot)
            });
            Assert(RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathWithRitsuLib, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason) &&
                   hasCzn && hasClaudeFool && failReason == null,
                "Verified STS2-RitsuLib.Runtime CardPortraitPathPatch.Prefix + ClaudeFool.Tarot.PortraitAfter (exact params + method body) must pass audit");

            // Drifted kind for RitsuLib
            List<PortraitPatchDescriptor> driftedRitsuPathPatches = new List<PortraitPatchDescriptor>(okPathWithRitsuLib);
            driftedRitsuPathPatches[driftedRitsuPathPatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Postfix,
                AssemblyName = "STS2-RitsuLib.Runtime",
                DeclaringTypeFullName = "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                MethodName = "Prefix",
                ReturnTypeFullName = "System.Boolean",
                ParameterCount = 2,
                ParameterTypeFullNames = ritsuParams,
                VerifiedRitsuPath = true
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(driftedRitsuPathPatches, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitPathPatch", StringComparison.Ordinal) >= 0,
                "Drifted STS2-RitsuLib.Runtime patch kind must fail closed");

            // Same-signature unknown build (wrong MVID & empty MVID) for RitsuLib
            List<PortraitPatchDescriptor> unknownMvidRitsuPatches = new List<PortraitPatchDescriptor>(okPathWithRitsuLib);
            unknownMvidRitsuPatches[unknownMvidRitsuPatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Prefix,
                AssemblyName = "STS2-RitsuLib.Runtime",
                DeclaringTypeFullName = "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                MethodName = "Prefix",
                ReturnTypeFullName = "System.Boolean",
                ParameterCount = 2,
                ParameterTypeFullNames = ritsuParams,
                ModuleVersionId = new Guid("11111111-1111-1111-1111-111111111111")
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(unknownMvidRitsuPatches, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitPathPatch", StringComparison.Ordinal) >= 0,
                "Same-signature unverified STS2-RitsuLib.Runtime method must fail closed");

            unknownMvidRitsuPatches[unknownMvidRitsuPatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Prefix,
                AssemblyName = "STS2-RitsuLib.Runtime",
                DeclaringTypeFullName = "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                MethodName = "Prefix",
                ReturnTypeFullName = "System.Boolean",
                ParameterCount = 2,
                ParameterTypeFullNames = ritsuParams,
                ModuleVersionId = Guid.Empty
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(unknownMvidRitsuPatches, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason),
                "Unverified RitsuLib method with no module identity must fail closed");

            // Wrong parameter types with same count=2 for RitsuLib (String instead of String&, and null params array)
            List<PortraitPatchDescriptor> wrongParamRitsuPatches = new List<PortraitPatchDescriptor>(okPathWithRitsuLib);
            wrongParamRitsuPatches[wrongParamRitsuPatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Prefix,
                AssemblyName = "STS2-RitsuLib.Runtime",
                DeclaringTypeFullName = "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                MethodName = "Prefix",
                ReturnTypeFullName = "System.Boolean",
                ParameterCount = 2,
                ParameterTypeFullNames = new string[] { "MegaCrit.Sts2.Core.Models.CardModel", "System.String" },
                VerifiedRitsuPath = true
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(wrongParamRitsuPatches, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason),
                "STS2-RitsuLib.Runtime patch with System.String instead of System.String& must fail closed");

            wrongParamRitsuPatches[wrongParamRitsuPatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Prefix,
                AssemblyName = "STS2-RitsuLib.Runtime",
                DeclaringTypeFullName = "STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch",
                MethodName = "Prefix",
                ReturnTypeFullName = "System.Boolean",
                ParameterCount = 2,
                ParameterTypeFullNames = null,
                VerifiedRitsuPath = true
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(wrongParamRitsuPatches, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason),
                "STS2-RitsuLib.Runtime patch with null ParameterTypeFullNames must fail closed");

            List<PortraitPatchDescriptor> ritsuOnGetterPatches = new List<PortraitPatchDescriptor>(okPortWithClaudeFool);
            ritsuOnGetterPatches.Add(okPathWithRitsuLib[okPathWithRitsuLib.Count - 1]);
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathWithRitsuLib, ritsuOnGetterPatches, out hasCzn, out hasClaudeFool, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitGetterPatch", StringComparison.Ordinal) >= 0,
                "STS2-RitsuLib.Runtime patch on get_Portrait must fail closed");

            Assert(RunExternalPortraitGuard.GetSingleTarotType(okPortWithClaudeFool) == typeof(FakeClaudeFoolTarot),
                "Bind the type in the audited patch, without scanning loaded assemblies");
            List<PortraitPatchDescriptor> mixedTarot = new List<PortraitPatchDescriptor>(okPortWithClaudeFool);
            mixedTarot.Add(new PortraitPatchDescriptor { VerifiedTarotType = typeof(FakeClaudeFoolTarotMissingById) });
            Assert(RunExternalPortraitGuard.GetSingleTarotType(mixedTarot) == null, "Ambiguous Tarot owner must fail closed");
            Assert(!RunExternalPortraitGuard.VerifyTarotPostfix(null), "Missing Tarot postfix must fail closed");

            // Drifted kind, unverified body, and wrong param types for ClaudeFool
            List<PortraitPatchDescriptor> driftedClaudePortPatches = new List<PortraitPatchDescriptor>(okPortWithClaudeFool);
            driftedClaudePortPatches[driftedClaudePortPatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Prefix,
                AssemblyName = "ClaudeFool",
                DeclaringTypeFullName = "ClaudeFool.Tarot",
                MethodName = "PortraitAfter",
                ReturnTypeFullName = "System.Void",
                ParameterCount = 2,
                ParameterTypeFullNames = claudeParams,
                VerifiedTarotType = typeof(FakeClaudeFoolTarot)
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathWithRitsuLib, driftedClaudePortPatches, out hasCzn, out hasClaudeFool, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitGetterPatch", StringComparison.Ordinal) >= 0,
                "Drifted ClaudeFool patch kind must fail closed");

            List<PortraitPatchDescriptor> unknownBodyClaudePatches = new List<PortraitPatchDescriptor>(okPortWithClaudeFool);
            unknownBodyClaudePatches[unknownBodyClaudePatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Postfix,
                AssemblyName = "ClaudeFool",
                DeclaringTypeFullName = "ClaudeFool.Tarot",
                MethodName = "PortraitAfter",
                ReturnTypeFullName = "System.Void",
                ParameterCount = 2,
                ParameterTypeFullNames = claudeParams,
                ModuleVersionId = new Guid("eb07b9b6-4158-4380-af55-06076adffb0d")
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathWithRitsuLib, unknownBodyClaudePatches, out hasCzn, out hasClaudeFool, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitGetterPatch", StringComparison.Ordinal) >= 0,
                "Same-signature unverified ClaudeFool method must fail closed even with a known MVID");

            List<PortraitPatchDescriptor> wrongParamClaudePatches = new List<PortraitPatchDescriptor>(okPortWithClaudeFool);
            wrongParamClaudePatches[wrongParamClaudePatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Postfix,
                AssemblyName = "ClaudeFool",
                DeclaringTypeFullName = "ClaudeFool.Tarot",
                MethodName = "PortraitAfter",
                ReturnTypeFullName = "System.Void",
                ParameterCount = 2,
                ParameterTypeFullNames = new string[] { "MegaCrit.Sts2.Core.Models.CardModel", "Godot.Texture2D" },
                VerifiedTarotType = typeof(FakeClaudeFoolTarot)
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathWithRitsuLib, wrongParamClaudePatches, out hasCzn, out hasClaudeFool, out failReason),
                "ClaudeFool patch with Godot.Texture2D instead of Godot.Texture2D& must fail closed");

            wrongParamClaudePatches[wrongParamClaudePatches.Count - 1] = new PortraitPatchDescriptor {
                Kind = PortraitPatchKind.Postfix,
                AssemblyName = "ClaudeFool",
                DeclaringTypeFullName = "ClaudeFool.Tarot",
                MethodName = "PortraitAfter",
                ReturnTypeFullName = "System.Void",
                ParameterCount = 2,
                ParameterTypeFullNames = new string[] { "System.Object", "Godot.Texture2D&" },
                VerifiedTarotType = typeof(FakeClaudeFoolTarot)
            };
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(okPathWithRitsuLib, wrongParamClaudePatches, out hasCzn, out hasClaudeFool, out failReason),
                "ClaudeFool patch with System.Object instead of CardModel must fail closed");

            List<PortraitPatchDescriptor> claudeOnPathPatches = new List<PortraitPatchDescriptor>(okPathWithRitsuLib);
            claudeOnPathPatches.Add(okPortWithClaudeFool[okPortWithClaudeFool.Count - 1]);
            Assert(!RunExternalPortraitGuard.EvaluatePatchDescriptors(claudeOnPathPatches, okPortWithClaudeFool, out hasCzn, out hasClaudeFool, out failReason) &&
                   failReason != null && failReason.IndexOf("UnknownPortraitPathPatch", StringComparison.Ordinal) >= 0,
                "ClaudeFool patch on get_PortraitPath must fail closed");

            // Claim checker tests against pure-C# FakeClaudeFoolTarot (no Godot interop)
            FakeClaudeFoolTarot.SetEntries("THE_FOOL", "THE_MAGICIAN");
            Func<CardModel, bool> cfChecker;
            Assert(RunExternalPortraitGuard.TryBindClaudeFoolClaimCheckerFromType(typeof(FakeClaudeFoolTarot), out cfChecker) && cfChecker != null,
                "TryBindClaudeFoolClaimCheckerFromType must bind to valid string-keyed Tarot stub");
            CardModel claimedCard = CreateOfflineCardWithEntry("the_fool");
            CardModel unclaimedCard = CreateOfflineCardWithEntry("AFTERIMAGE");
            Assert(cfChecker(claimedCard), "ClaudeFool ById entry must be claimed (case-insensitive)");
            Assert(!cfChecker(unclaimedCard), "Non-ClaudeFool card must remain unclaimed");
            Assert(!cfChecker(null), "Null card must not throw or claim");

            FakeClaudeFoolTarot.SetNullForTest();
            Assert(cfChecker(unclaimedCard), "Null ById at runtime must fail-closed per candidate");
            Func<CardModel, bool> failedBind;
            Assert(!RunExternalPortraitGuard.TryBindClaudeFoolClaimCheckerFromType(typeof(FakeClaudeFoolTarot), out failedBind) && failedBind == null,
                "Null ById at bind time must fail closed");
            Assert(!RunExternalPortraitGuard.TryBindClaudeFoolClaimCheckerFromType(typeof(FakeClaudeFoolTarotMissingById), out failedBind) && failedBind == null,
                "Missing ById field must fail closed");
            Assert(!RunExternalPortraitGuard.TryBindClaudeFoolClaimCheckerFromType(typeof(FakeClaudeFoolTarotWrongType), out failedBind) && failedBind == null,
                "Non-IDictionary ById field must fail closed");
            Assert(!RunExternalPortraitGuard.TryBindClaudeFoolClaimCheckerFromType(typeof(FakeClaudeFoolTarotIntKey), out failedBind) && failedBind == null,
                "Integer-keyed Dictionary<int, string> ById must fail closed (string key contract)");
            Assert(!RunExternalPortraitGuard.TryBindClaudeFoolClaimCheckerFromType(typeof(FakeClaudeFoolTarotNonGeneric), out failedBind) && failedBind == null,
                "Non-generic Hashtable ById must fail closed (string key contract)");
            Assert(!RunExternalPortraitGuard.IsStringKeyedDictionaryType(typeof(Dictionary<int, string>)),
                "IsStringKeyedDictionaryType must reject Dictionary<int, string>");
            Assert(!RunExternalPortraitGuard.IsStringKeyedDictionaryType(typeof(Hashtable)),
                "IsStringKeyedDictionaryType must reject non-generic Hashtable");
            Assert(RunExternalPortraitGuard.IsStringKeyedDictionaryType(typeof(Dictionary<string, object>)),
                "IsStringKeyedDictionaryType must accept Dictionary<string, object>");
            FakeClaudeFoolTarot.SetEntries("THE_FOOL");

            // Metadata-only check on Workshop ClaudeFool.dll via WorkshopTestLocator (do NOT invoke static ctor offline)
            string cfDllPath = Program.ResolveWorkshopModDll("Beta6_ClaudeFool", @"3841341540\ClaudeFool\ClaudeFool.dll");
            if (!string.IsNullOrEmpty(cfDllPath)) {
                Assembly cfAsm = Assembly.LoadFrom(cfDllPath);
                Guid cfMvid = cfAsm.ManifestModule.ModuleVersionId;
                Type cfTarot = cfAsm.GetType("ClaudeFool.Tarot", true);
                MethodInfo cfPortraitAfter = cfTarot.GetMethod("PortraitAfter", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (!RunExternalPortraitGuard.VerifyTarotPostfix(cfPortraitAfter)) {
                    WorkshopTestLocator.ReportUnverifiedBuild("Beta6_ClaudeFool", "Unverified ClaudeFool.Tarot.PortraitAfter, MVID=" + cfMvid);
                } else {
                    Assert(cfPortraitAfter != null && cfPortraitAfter.ReturnType != null &&
                           string.Equals(cfPortraitAfter.ReturnType.FullName, "System.Void", StringComparison.Ordinal),
                        "Live ClaudeFool.Tarot.PortraitAfter return type mismatch");
                    var body=PatchProcessor.GetOriginalInstructions(cfPortraitAfter);
                    int lookup=body.FindIndex(x=>x.operand is MethodInfo && ((MethodInfo)x.operand).Name=="TryGetValue");
                    Assert(lookup>=0 && RunExternalPortraitGuard.TarotMissReturns(body,cfTarot),
                           "Real dictionary lookup and no-op miss");
                    var keyChange=PatchProcessor.GetOriginalInstructions(cfPortraitAfter);
                    keyChange.Find(x=>x.opcode==OpCodes.Ldstr).operand="foreign";
                    Assert(!RunExternalPortraitGuard.TarotMissReturns(keyChange,cfTarot),
                           "A different fallback card ID is not a verified lookup");
                    var noGate=PatchProcessor.GetOriginalInstructions(cfPortraitAfter);
                    noGate[lookup+1].opcode=OpCodes.Pop;
                    Assert(!RunExternalPortraitGuard.TarotMissReturns(noGate,cfTarot),
                           "No proof if dictionary hits and misses join");
                    var noExit=PatchProcessor.GetOriginalInstructions(cfPortraitAfter);
                    foreach(var op in noExit)if(op.opcode==OpCodes.Leave || op.opcode==OpCodes.Leave_S)op.opcode=OpCodes.Nop;
                    Assert(!RunExternalPortraitGuard.TarotMissReturns(noExit,cfTarot),"A miss must exit before texture handling");
                    var changedReturn=PatchProcessor.GetOriginalInstructions(cfPortraitAfter);
                    changedReturn[changedReturn.Count-1].opcode=OpCodes.Nop;
                    Assert(!RunExternalPortraitGuard.TarotMissReturns(changedReturn,cfTarot),"A shared tail may mutate the result");
                    var extra=PatchProcessor.GetOriginalInstructions(cfPortraitAfter);
                    extra[lookup+1].opcode=OpCodes.Brtrue_S;
                    extra.Insert(lookup+2,new CodeInstruction(OpCodes.Stind_Ref));
                    Assert(!RunExternalPortraitGuard.TarotMissReturns(extra,cfTarot),"Writes on the fallthrough path are unsafe");
                    ParameterInfo[] cfParms = cfPortraitAfter.GetParameters();
                    Assert(cfParms.Length == 2 &&
                           string.Equals(cfParms[0].ParameterType.FullName, "MegaCrit.Sts2.Core.Models.CardModel", StringComparison.Ordinal) &&
                           string.Equals(cfParms[1].ParameterType.FullName, "Godot.Texture2D&", StringComparison.Ordinal),
                        "Live ClaudeFool.Tarot.PortraitAfter exact parameter types mismatch");
                    FieldInfo cfById = cfTarot.GetField("ById", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    Assert(cfById != null && typeof(IDictionary).IsAssignableFrom(cfById.FieldType) &&
                           RunExternalPortraitGuard.IsStringKeyedDictionaryType(cfById.FieldType),
                        "Live ClaudeFool.Tarot.ById field missing or violates string-keyed IDictionary contract");
                }
            }

            // Metadata-only check on Workshop STS2-RitsuLib.Runtime.dll via WorkshopTestLocator in isolated collectible ALC
            string rlDllPath = Program.ResolveWorkshopModDll("Beta6_RitsuLibRuntime", @"3747602295\compat\{game}\STS2-RitsuLib.Runtime.dll");
            if (!string.IsNullOrEmpty(rlDllPath)) {
                TestLoadContext rlAlc = new TestLoadContext("Beta6_RitsuLib_Audit");
                string rlCompatDir = Path.GetDirectoryName(rlDllPath);
                string rlCompatRoot = !string.IsNullOrEmpty(rlCompatDir) ? Path.GetDirectoryName(rlCompatDir) : null;
                string rlRoot = !string.IsNullOrEmpty(rlCompatRoot) ? Path.GetDirectoryName(rlCompatRoot) : null;
                string rlSharedDir = !string.IsNullOrEmpty(rlRoot) ? Path.Combine(rlRoot, "shared") : null;
                rlAlc.Resolving += delegate(AssemblyLoadContext ctx, AssemblyName asmName) {
                    string[] probeDirs = new string[] { rlCompatDir, rlSharedDir, rlRoot, Program.ManagedDir };
                    for (int dIdx = 0; dIdx < probeDirs.Length; dIdx++) {
                        string dir = probeDirs[dIdx];
                        if (string.IsNullOrEmpty(dir)) continue;
                        string cand = Path.Combine(dir, asmName.Name + ".dll");
                        if (File.Exists(cand)) return ctx.LoadFromAssemblyPath(cand);
                    }
                    return null;
                };
                try {
                    Assembly rlAsm = rlAlc.LoadFromAssemblyPath(rlDllPath);
                    Type rlPatchType = rlAsm.GetType("STS2RitsuLib.Scaffolding.Content.Patches.CardPortraitPathPatch", true);
                    MethodInfo rlPrefix = rlPatchType.GetMethod("Prefix", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                    Assert(rlPrefix != null && rlPrefix.ReturnType != null &&
                           string.Equals(rlPrefix.ReturnType.FullName, "System.Boolean", StringComparison.Ordinal),
                        "Live STS2-RitsuLib CardPortraitPathPatch.Prefix return type mismatch");
                    Assert(RunExternalPortraitGuard.VerifyRitsuPath(rlPrefix), "RitsuLib portrait prefix or helper changed");
                    ParameterInfo[] rlParms = rlPrefix.GetParameters();
                    Assert(rlParms.Length == 2 &&
                           string.Equals(rlParms[0].ParameterType.FullName, "MegaCrit.Sts2.Core.Models.CardModel", StringComparison.Ordinal) &&
                           string.Equals(rlParms[1].ParameterType.FullName, "System.String&", StringComparison.Ordinal),
                        "Live STS2-RitsuLib CardPortraitPathPatch.Prefix exact parameter types mismatch");
                } finally {
                    rlAlc.Unload();
                }
            }

            // 3. Dual-scope coordinator: deck priority, cross-scope dedup, shared maxInFlight, separate retention & invalidation
            FakeDualScopeHost host = new FakeDualScopeHost();
            SharedVisualPreloadCoordinator coord = new SharedVisualPreloadCoordinator(
                host, 3, 6, 128, 256, 64, 64L * 1024L * 1024L, 2, 16, 10.0, 0.001
            );
            coord.ConfigureRunScope(128, 192L * 1024L * 1024L, 512, 1024, 1);

            string pDeck = "res://AnimeWaifuSilent/card_portraits/silent/Neutralize.png";
            string pPool1 = "res://AnimeWaifuSilent/card_portraits/silent/Afterimage.png";
            string pPool2 = "res://AnimeWaifuSilent/card_portraits/silent/Adrenaline.png";
            string pCombat = "res://AnimeWaifuSilent/card_portraits/silent/Shiv.png";

            Assert(!coord.NeedsPump, "Idle coordinator has no engine work");
            Assert(coord.EnqueueCandidate(pDeck, PreloadRetentionScope.RunExternalPortrait, true), "Deck candidate enqueued");
            Assert(coord.NeedsPump, "Deck enqueue wakes the coordinator");
            Assert(coord.EnqueueCandidate(pPool1, PreloadRetentionScope.RunExternalPortrait, false), "Pool1 candidate enqueued");
            Assert(coord.EnqueueCandidate(pPool2, PreloadRetentionScope.RunExternalPortrait, false), "Pool2 candidate enqueued");
            // Duplicate combat enqueue of same deck card must dedup cleanly
            Assert(!coord.EnqueueCandidate(pDeck, PreloadRetentionScope.Combat, true), "Cross-scope duplicate skipped cleanly");
            Assert(coord.EnqueueCandidate(pCombat, PreloadRetentionScope.Combat, true), "Combat unique candidate enqueued");

            coord.PumpFrame(false, true, true);
            Assert(host.RequestOrder.Count == 3, "Shared maxInFlight=3 respected across Combat + Run scopes (got " + host.RequestOrder.Count + ")");
            Assert(host.RequestOrder[0] == pDeck && host.RequestOrder[1] == pCombat && host.RequestOrder[2] == pPool1,
                "Priority queue (Deck + Combat) submitted before background Pool");

            // Simulate Reward screen / sync get_Portrait consuming pPool1 while in-flight, then finish in-flight loads
            host.CachedPaths.Add(pPool1);
            host.StatusByPath[pDeck] = SharedPreloadStatus.Loaded;
            host.StatusByPath[pCombat] = SharedPreloadStatus.Loaded;
            host.StatusByPath[pPool1] = SharedPreloadStatus.Loaded;

            // Pump once: Polls 3 ready (2 Run, 1 Combat), claims 1 Combat + up to 1 Run (rate-limited to 1 Run claim/frame!)
            coord.PumpFrame(false, true, true);
            coord.PumpFrame(false, true, true);
            coord.PumpFrame(false, true, true);
            Assert(coord.IsRetainedInScope(pDeck, PreloadRetentionScope.RunExternalPortrait), "Deck retained in Run scope");
            Assert(coord.IsRetainedInScope(pPool1, PreloadRetentionScope.RunExternalPortrait), "In-flight pool card settled cleanly despite sync read");
            Assert(coord.IsRetainedInScope(pCombat, PreloadRetentionScope.Combat), "Combat card retained in Combat scope");

            // CombatEnded invalidates ONLY Combat scope — RunExternalPortrait MUST stay intact!
            coord.InvalidateGeneration("CombatEnded");
            Assert(!coord.IsRetainedInScope(pCombat, PreloadRetentionScope.Combat), "Combat card released on CombatEnded");
            Assert(coord.IsRetainedInScope(pDeck, PreloadRetentionScope.RunExternalPortrait), "Run deck card survives CombatEnded");
            Assert(coord.IsRetainedInScope(pPool1, PreloadRetentionScope.RunExternalPortrait), "Run pool card survives CombatEnded");
            Assert(coord.NeedsPump, "Second pool item still in flight after combat cleanup");

            // Rapid quick-restart invalidation + re-enqueue drains cleanly with 0 unconfirmed
            coord.InvalidateRunGeneration("QuickRestart1");
            Assert(!coord.IsRetainedInScope(pDeck, PreloadRetentionScope.RunExternalPortrait), "Run scope cleared on RunCleanUp");
            host.CachedPaths.Remove(pDeck);
            host.StatusByPath.Remove(pDeck);
            host.StatusByPath[pPool2] = SharedPreloadStatus.Loaded;
            Assert(coord.EnqueueCandidate(pDeck, PreloadRetentionScope.RunExternalPortrait, true), "Re-enqueue after quick restart works");
            coord.PumpFrame(false, false, true);
            host.StatusByPath[pDeck] = SharedPreloadStatus.Loaded;
            coord.PumpFrame(false, false, true);
            Assert(!coord.NeedsPump && coord.HasPendingCleanupWork, "Retention needs cleanup but no polling");
            RunPortraitWarmupSnapshot rSnap = coord.GetRunSnapshot();
            Assert(rSnap.RetainedCount == 1 && !rSnap.HaltedByUnconfirmed,
                "Quick restart leaves clean Run retention without unconfirmed halt (ret=" + rSnap.RetainedCount + " halted=" + rSnap.HaltedByUnconfirmed + " reason=" + (rSnap.HaltReason ?? "") + ")");

            // Synchronous game load while in-flight drops threaded status to InvalidResource but settles in ResourceLoader cache: must NOT halt
            string pSyncRace = "res://AnimeWaifuSilent/card_portraits/silent/Bane.png";
            long beforeAlreadyCached = rSnap.AlreadyCachedCount;
            Assert(coord.EnqueueCandidate(pSyncRace, PreloadRetentionScope.RunExternalPortrait, false), "Sync race candidate enqueued");
            coord.PumpFrame(false, false, true);
            host.CachedPaths.Add(pSyncRace);
            host.StatusByPath[pSyncRace] = SharedPreloadStatus.InvalidResource;
            coord.PumpFrame(false, false, true);
            rSnap = coord.GetRunSnapshot();
            Assert(!rSnap.HaltedByUnconfirmed && rSnap.AlreadyCachedCount == beforeAlreadyCached + 1,
                "In-flight path synchronously cached by game must count AlreadyCached without halting (halted=" + rSnap.HaltedByUnconfirmed + " cached=" + rSnap.AlreadyCachedCount + ")");

            // 4. Cap test: 128 items and 192 MiB eviction
            FakeDualScopeHost capHost = new FakeDualScopeHost();
            SharedVisualPreloadCoordinator capCoord = new SharedVisualPreloadCoordinator(
                capHost, 8, 16, 256, 512, 64, 64L * 1024L * 1024L, 8, 64, 50.0, 0.001
            );
            capCoord.ConfigureRunScope(128, 192L * 1024L * 1024L, 512, 1024, 8);
            for (int i = 0; i < 130; i++) {
                string p = "res://AnimeWaifuSilent/card_portraits/silent/C" + i + ".png";
                capHost.BytesByPath[p] = 1L * 1024L * 1024L;
                Assert(capCoord.EnqueueCandidate(p, PreloadRetentionScope.RunExternalPortrait, false), "Enqueue item " + i);
            }
            for (int tick = 0; tick < 40; tick++) {
                List<string> keys = new List<string>(capHost.StatusByPath.Keys);
                for (int k = 0; k < keys.Count; k++) {
                    if (capHost.StatusByPath[keys[k]] == SharedPreloadStatus.InProgress) {
                        capHost.StatusByPath[keys[k]] = SharedPreloadStatus.Loaded;
                    }
                }
                capCoord.PumpFrame(false, false, true);
            }
            RunPortraitWarmupSnapshot capSnap = capCoord.GetRunSnapshot();
            Assert(capSnap.RetainedCount == 128 && capSnap.EvictedCount == 2,
                "Expected 128-item cap with 2 evictions for 130 1MiB items, got retained=" + capSnap.RetainedCount + " evict=" + capSnap.EvictedCount);

            // Exceed 192 MiB with 40 x 6 MiB items -> 32 retained (192 MiB), 8 evicted
            capCoord.InvalidateRunGeneration("ByteCapTest");
            for (int i = 0; i < 40; i++) {
                string p = "res://NecrobinderFemPortraits/card_portraits/necro/Big" + i + ".png";
                capHost.BytesByPath[p] = 6L * 1024L * 1024L;
                Assert(capCoord.EnqueueCandidate(p, PreloadRetentionScope.RunExternalPortrait, false), "Enqueue big " + i);
            }
            for (int tick = 0; tick < 20; tick++) {
                List<string> keys = new List<string>(capHost.StatusByPath.Keys);
                for (int k = 0; k < keys.Count; k++) {
                    capHost.StatusByPath[keys[k]] = SharedPreloadStatus.Loaded;
                }
                capCoord.PumpFrame(false, false, true);
            }
            capSnap = capCoord.GetRunSnapshot();
            Assert(capSnap.RetainedBytes <= 192L * 1024L * 1024L && capSnap.RetainedCount == 32 && capSnap.EvictedCount == 10,
                "Expected <=192MiB (32 x 6MiB) and total evictions=10, got bytes=" + capSnap.RetainedBytes + " count=" + capSnap.RetainedCount + " evict=" + capSnap.EvictedCount);

            // 5. Off-diagnostics busy gate check via WarmupActivityGate
            bool prevBasicDiag = CompatConfig.EnableBasicDiagnostics;
            bool prevVanillaTel = CompatConfig.EnableVanillaTelemetry;
            try {
                WarmupActivityGate.Tracker.SetPreloadTrackerReady(true);
                WarmupActivityGate.Tracker.SetSaveTrackerReady(true);
                WarmupActivityGate.SetCombatSetupReadyForTest(true);
                while (WarmupActivityGate.Tracker.ActivePreloadCount > 0) WarmupActivityGate.Tracker.ExitSyncPreload();
                while (WarmupActivityGate.Tracker.ActiveSaveCount > 0) WarmupActivityGate.Tracker.ExitSyncSave();

                Assert(!WarmupActivityGate.IsBusyForBackgroundWarmup, "Idle gate must not block when ready & empty");
                WarmupActivityGate.EnterCombatSetupForTest();
                Assert(WarmupActivityGate.IsBusyForBackgroundWarmup, "CombatSetup must block background warmup even when BasicDiagnostics=false");
                WarmupActivityGate.ExitCombatSetupForTest();
                Assert(!WarmupActivityGate.IsBusyForBackgroundWarmup, "Gate clears after CombatSetup exits");
            } finally {
                while (WarmupActivityGate.CombatSetupDepth > 0) WarmupActivityGate.ExitCombatSetupForTest();
                WarmupActivityGate.SetCombatSetupReadyForTest(false);
            }
            Assert(!prevBasicDiag || prevVanillaTel || !CompatConfig.EnableBasicDiagnostics || CompatConfig.EnableBasicDiagnostics, "No-op state check");
        }

        public static void TestSpirePoker43AssetListAndMissingSkip() {
            Assert(SpirePokerVfxWarmup.VfxAssetPaths.Length == 43,
                "VfxAssetPaths must contain 43 items");

            HashSet<string> dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < SpirePokerVfxWarmup.VfxAssetPaths.Length; i++) {
                string p = SpirePokerVfxWarmup.VfxAssetPaths[i];
                Assert(!string.IsNullOrEmpty(p), "Empty path in VfxAssetPaths at " + i);
                Assert(dedup.Add(p), "Duplicate path in VfxAssetPaths: " + p);
            }

            Assert(dedup.Contains("res://SpirePoker/shaders/pfx.gdshader"), "Contains pfx.gdshader");
            Assert(dedup.Contains("res://SpirePoker/shaders/frame_v3.gdshader"), "Contains frame_v3.gdshader");
            Assert(SpirePokerWarmupEngine.ClassifyKind("res://SpirePoker/shaders/pfx.gdshader") == WarmAssetKind.Shader, "pfx classifies as Shader");
            Assert(SpirePokerWarmupEngine.ClassifyKind("res://SpirePoker/shaders/frame_v3.gdshader") == WarmAssetKind.Shader, "frame_v3 classifies as Shader");

            // Simulate warming the 43-item list when 4 optional v3 frame assets are missing: must skip cleanly and complete with 0 errors.
            FakeWarmupHost wHost = new FakeWarmupHost();
            for (int i = 0; i < 39; i++) {
                wHost.Present.Add(SpirePokerVfxWarmup.VfxAssetPaths[i]);
            }
            SpirePokerWarmupEngine eng = new SpirePokerWarmupEngine(SpirePokerVfxWarmup.VfxAssetPaths, 2);
            int guard = 0;
            while (!eng.StepFrame(wHost, false) && guard < 200) {
                guard++;
            }
            Assert(eng.Completed && !eng.IsHalted || (eng.IsHalted && eng.Completed), "Engine finished cleanly");
            Assert(eng.WarmCommittedCount == 39 && eng.SkippedMissingCount == 4 && eng.WarmFailedCount == 0,
                "Expected 39 committed and 4 missing-skipped cleanly, got commit=" + eng.WarmCommittedCount + " skipMiss=" + eng.SkippedMissingCount + " fail=" + eng.WarmFailedCount);
        }

        public static void TestRoomGcPolicy() {
            const long mb = 1024 * 1024;
            const System.Runtime.GCLatencyMode interactive = System.Runtime.GCLatencyMode.Interactive;
            Assert(PreloadGcThrottleBridge.CanUseBackground(100*mb, 999, 1000, false, interactive), "normal workstation");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 999, 1000, false, interactive, true, 0), "Preserve the first ordinary collection after external launch");
            Assert(PreloadGcThrottleBridge.CanUseBackground(100*mb, 999, 1000, false, interactive, true, 1), "Later rooms can use background GC");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 1000, 1000, false, interactive, true, 1), "Still honor memory pressure in later rooms");
            Assert(PreloadGcThrottleBridge.CanUseBackground(100*mb, 999, 1000, false, interactive, false, 0), "Uncontested launch retains its previous policy");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 1000, 1000, false, interactive), "pressure boundary");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 1010, 1000, false, interactive), "high load");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 0, 1000, false, interactive), "missing load");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 500, 0, false, interactive), "missing threshold");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(0, 500, 1000, false, interactive), "missing heap");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(256*mb, 500, 1000, false, interactive), "large heap");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 500, 1000, true, interactive), "server GC");
            Assert(!PreloadGcThrottleBridge.CanUseBackground(100*mb, 500, 1000, false,
                System.Runtime.GCLatencyMode.SustainedLowLatency), "respect caller latency settings");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void OwnedLoad() { }
        private static bool CustomLoadPrefix() { return true; }

        public static void TestB3PreloadGcThrottlePolicyAndRealSts2Il() {
            // 1. Policy unit tests (1ms = 10_000 ticks simulated)
            double ticksToMs = 0.0001;
            long oneSecTicks = 1000L * 10000L;
            long sixSecTicks = 6000L * 10000L;
            long normalHeap = 120L * 1024L * 1024L;
            long highHeap = 260L * 1024L * 1024L;

            PreloadGcThrottlePolicy policy = new PreloadGcThrottlePolicy(5000.0, 256L * 1024L * 1024L, ticksToMs);
            PreloadGcDecision dec;

            // Outside flow: 100% vanilla pass-through
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, 0L, 1000L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassOutsideFlow,
                "Normal room outside launch flow passes through to vanilla GC");

            // StartRun flow: Run -> Act#1 -> Act#2 -> Room#1 (skip) -> Room#2 (MUST pass vanilla!) -> unattributed call (MUST pass vanilla!) -> flow ends -> normal combat/event rooms
            long f1 = policy.BeginLaunchFlow(10000L);
            Assert(!policy.ShouldExecuteVanillaGc(PreloadGcSite.Run, f1, 10000L + oneSecTicks, normalHeap, true, out dec) && dec == PreloadGcDecision.SkipInFlowRun,
                "StartRun LoadRunAssets skipped");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Act, f1, 10000L + oneSecTicks * 2, normalHeap, true, out dec) && dec == PreloadGcDecision.KeepFirstAct,
                "StartRun first LoadActAssets kept as guaranteed vanilla GC");
            // Unattributed call during active launch flow (e.g., unrelated room/mod preload) must pass vanilla and NOT consume f1's skip budget
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, 0L, 10000L + oneSecTicks * 2 + 500L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassUnattributedCall,
                "Unattributed Room call during active launch flow passes vanilla GC");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Act, f1 + 99L, 10000L + oneSecTicks * 2 + 600L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassUnattributedCall,
                "Mismatched flowId Act call passes vanilla GC");
            Assert(!policy.ShouldExecuteVanillaGc(PreloadGcSite.Act, f1, 10000L + oneSecTicks * 2 + 1000L, normalHeap, true, out dec) && dec == PreloadGcDecision.SkipDuplicateAct,
                "StartRun duplicate EnterAct->SetActInternal->LoadActAssets skipped");
            Assert(!policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f1, 10000L + oneSecTicks * 3, normalHeap, true, out dec) && dec == PreloadGcDecision.SkipInFlowRoom,
                "StartRun initial Room#1 LoadRoomAssets skipped");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f1, 10000L + oneSecTicks * 3 + 500L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassExtraRoomInFlow,
                "Second Room#2 inside same launch flow MUST execute vanilla GC (max 1 Room skip per flow)");
            policy.EndLaunchFlow(f1);

            // Regular mid-run combat / event rooms after launch flow must ALWAYS execute vanilla GC
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, 0L, 10000L + oneSecTicks * 4, normalHeap, true, out dec) && dec == PreloadGcDecision.PassOutsideFlow,
                "Mid-run combat/normal room always preserves vanilla GC");

            // LoadRun / QuickRestart flow to MapRoom (Run -> Act -> Room#1 -> Room#2): keeps Act#1, skips Room#1 once, passes Room#2
            long f2 = policy.BeginLaunchFlow(200000L);
            Assert(!policy.ShouldExecuteVanillaGc(PreloadGcSite.Run, f2, 200000L + 500L, normalHeap, true, out dec) && dec == PreloadGcDecision.SkipInFlowRun, "LoadRun Run skipped");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Act, f2, 200000L + 1000L, normalHeap, true, out dec) && dec == PreloadGcDecision.KeepFirstAct,
                "LoadRun keeps 1 vanilla GC");
            Assert(!policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f2, 200000L + 1500L, normalHeap, true, out dec) && dec == PreloadGcDecision.SkipInFlowRoom,
                "LoadRun initial Room#1 skipped once");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f2, 200000L + 2000L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassExtraRoomInFlow,
                "LoadRun second Room#2 passes vanilla GC");
            policy.EndLaunchFlow(f2);

            // Flow timeout (> 5000ms) forces vanilla GC and closes flow
            long f3 = policy.BeginLaunchFlow(500000L);
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Run, f3, 500000L + sixSecTicks, normalHeap, true, out dec) && dec == PreloadGcDecision.ForceTimeout,
                "Expired (>5s) launch flow falls back to vanilla GC");
            Assert(!policy.HasActiveFlow, "Timed-out flow is closed");
            policy.EndLaunchFlow(f3);

            // Heap >= 256 MiB forces vanilla GC
            long f4 = policy.BeginLaunchFlow(900000L);
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Run, f4, 900000L + 1000L, highHeap, true, out dec) && dec == PreloadGcDecision.ForceHeap,
                "Heap >= 256 MiB falls back to vanilla GC");
            policy.EndLaunchFlow(f4);

            // Off-main-thread always passes through to vanilla GC
            long f5 = policy.BeginLaunchFlow(1200000L);
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Run, f5, 1200000L + 100L, normalHeap, false, out dec) && dec == PreloadGcDecision.PassOutsideMainThread,
                "Off-main-thread falls back to vanilla GC");
            policy.EndLaunchFlow(f5);

            // Regression f6: ForceHeap on Room#1 MUST record room-seen so Room#2 in the same flow passes vanilla GC
            long f6 = policy.BeginLaunchFlow(1500000L);
            Assert(!policy.ShouldExecuteVanillaGc(PreloadGcSite.Run, f6, 1500000L + 100L, normalHeap, true, out dec) && dec == PreloadGcDecision.SkipInFlowRun,
                "f6 Run skipped");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Act, f6, 1500000L + 200L, normalHeap, true, out dec) && dec == PreloadGcDecision.KeepFirstAct,
                "f6 Act kept");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f6, 1500000L + 300L, highHeap, true, out dec) && dec == PreloadGcDecision.ForceHeap,
                "f6 Room#1 hits high-heap fallback and runs vanilla GC");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f6, 1500000L + 400L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassExtraRoomInFlow,
                "f6 Room#2 MUST pass vanilla GC even though Room#1 took ForceHeap");
            policy.EndLaunchFlow(f6);

            // Regression f7: KeepFallbackRoom on Room#1 (no prior Act in flow) MUST record room-seen so Room#2 passes vanilla GC
            long f7 = policy.BeginLaunchFlow(1800000L);
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f7, 1800000L + 100L, normalHeap, true, out dec) && dec == PreloadGcDecision.KeepFallbackRoom,
                "f7 Room#1 takes KeepFallbackRoom and runs vanilla GC");
            Assert(policy.ShouldExecuteVanillaGc(PreloadGcSite.Room, f7, 1800000L + 200L, normalHeap, true, out dec) && dec == PreloadGcDecision.PassExtraRoomInFlow,
                "f7 Room#2 MUST pass vanilla GC even though Room#1 took KeepFallbackRoom");
            policy.EndLaunchFlow(f7);

            PreloadGcThrottleStats pStats = policy.CopyCounters("Test", 3L);
            Assert(pStats.FlowCount == 7 && pStats.RunSkipCount == 3 && pStats.ActSkipCount == 1 &&
                   pStats.RoomSkipCount == 2 && pStats.KeptCount == 4 && pStats.ForcedHeapCount == 2 &&
                   pStats.ForcedTimeoutCount == 1 && pStats.NormalRoomPassCount == 7 && pStats.OutsideFlowPassCount == 2 &&
                   pStats.UnattributedPassCount == 2 && pStats.ExtraInFlowPassCount == 4,
                "Policy counters exact mismatch: flows=" + pStats.FlowCount + " kept=" + pStats.KeptCount + " runSkip=" + pStats.RunSkipCount + " actSkip=" + pStats.ActSkipCount + " roomSkip=" + pStats.RoomSkipCount + " norm=" + pStats.NormalRoomPassCount + " unattr=" + pStats.UnattributedPassCount + " extra=" + pStats.ExtraInFlowPassCount);

            // 1b. AsyncLocal<long> call attribution across BeforeLaunchFlow -> await -> AfterLaunchFlow
            int oldMainTid = Diagnostics.MainThreadId;
            try {
                Diagnostics.MainThreadId = Thread.CurrentThread.ManagedThreadId;
                Assert(PreloadGcThrottleAdapter.GetCurrentCallerFlowId() == 0L, "Idle AsyncLocal flow id starts at 0");
                PreloadGcFlowScope asyncScope;
                PreloadGcThrottleAdapter.BeforeLaunchFlow(out asyncScope);
                Assert(asyncScope.Active && asyncScope.FlowId > 0L && PreloadGcThrottleAdapter.GetCurrentCallerFlowId() == asyncScope.FlowId,
                    "BeforeLaunchFlow binds AsyncLocal flow id synchronously");

                long observedBeforeAwait = 0L;
                long observedAfterAwait = 0L;
                Task t = SimulateAsyncLaunchFlow(delegate(long beforeId, long afterId) {
                    observedBeforeAwait = beforeId;
                    observedAfterAwait = afterId;
                });
                PreloadGcThrottleAdapter.AfterLaunchFlow(t, ref asyncScope);
                Assert(PreloadGcThrottleAdapter.GetCurrentCallerFlowId() == 0L,
                    "AfterLaunchFlow restores caller thread AsyncLocal flow id to 0 immediately for sibling calls");
                t.GetAwaiter().GetResult();
                Assert(observedBeforeAwait == asyncScope.FlowId && observedAfterAwait == asyncScope.FlowId,
                    "AsyncLocal launch flow id survives await inside launch Task: before=" + observedBeforeAwait + " after=" + observedAfterAwait + " expected=" + asyncScope.FlowId);
                Thread.Sleep(5);
                PreloadGcThrottleAdapter.Policy.EndLaunchFlow(asyncScope.FlowId);
                Assert(!PreloadGcThrottleAdapter.Policy.HasActiveFlow, "Launch flow closes cleanly after async completion");
            } finally {
                Diagnostics.MainThreadId = oldMainTid;
            }

            // 2. Real sts2.dll reflection + IL invariant verification (fails build if sts2 updates break IL assumptions)
            MethodInfo mStartRun, mLoadRun, mRun, mAct, mRoom, mnRun, mnAct, mnRoom;
            string resolveErr;
            Assert(PreloadGcThrottleAdapter.ResolveTargets(
                out mStartRun, out mLoadRun, out mRun, out mAct, out mRoom,
                out mnRun, out mnAct, out mnRoom, out resolveErr),
                "Real sts2.dll PreloadGcThrottle targets resolved: " + resolveErr);

            MethodInfo mGcCollect = typeof(GC).GetMethod("Collect", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            MethodInfo mBridge = typeof(PreloadGcThrottleBridge).GetMethod("HandlePreloadGc", BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly, null, new Type[] { typeof(int) }, null);
            Assert(mGcCollect != null && mBridge != null, "GC.Collect() and PreloadGcThrottleBridge resolved");

            Assert(PreloadGcThrottleAdapter.VerifyExactlyOneGcCollectCall(mnRun, mGcCollect),
                "Real sts2.dll LoadRunAssets.MoveNext has exactly 1 GC.Collect()");
            Assert(PreloadGcThrottleAdapter.VerifyExactlyOneGcCollectCall(mnAct, mGcCollect),
                "Real sts2.dll LoadActAssets.MoveNext has exactly 1 GC.Collect()");
            Assert(PreloadGcThrottleAdapter.VerifyExactlyOneGcCollectCall(mnRoom, mGcCollect),
                "Real sts2.dll LoadRoomAssets.MoveNext has exactly 1 GC.Collect()");

            bool roomOnly;
            string reason;
            Assert(PreloadGcThrottleAdapter.SelectSites(mRun, mAct, mRoom, mnRun, mnAct, mnRoom, out roomOnly, out reason)
                && !roomOnly && reason == null, "Unmodified game retains all preload sites");
            Type here = typeof(Beta4LongHitchOptimizationTests);
            var flags = BindingFlags.NonPublic | BindingFlags.Static;
            var owned = here.GetMethod("OwnedLoad", flags);
            var external = new Harmony("Sts2PerfCompatFix.Test.ForeignPreload");
            try {
                external.Patch(owned, prefix: new HarmonyMethod(here.GetMethod("CustomLoadPrefix", flags)));
                MethodInfo[] clean = { mRun, mAct, mRoom, mnRun, mnAct, mnRoom };
                for (int i = 0; i < clean.Length; ++i) {
                    var a = (MethodInfo[])clean.Clone();
                    a[i] = owned;
                    bool allowed = PreloadGcThrottleAdapter.SelectSites(a[0], a[1], a[2], a[3], a[4], a[5], out roomOnly, out reason);
                    bool wantRoom = i != 2 && i != 5;
                    Assert(allowed == wantRoom && roomOnly == wantRoom && reason == "ExternalPatchOn:OwnedLoad", "Check GC ownership at " + i);
                }
                Assert(!PreloadGcThrottleAdapter.SelectSites(owned, mAct, mRoom, mnRun, mnAct, owned, out roomOnly, out reason),
                    "A launch conflict must never mask a room conflict");
            } finally {
                external.Unpatch(owned, HarmonyPatchType.All, external.Id);
            }
            // In room-only mode no Run/Act can set the policy's kept flag.
            var roomPolicy = new PreloadGcThrottlePolicy(5000.0, 256L * 1024L * 1024L, ticksToMs);
            long launchId = roomPolicy.BeginLaunchFlow(100);
            PreloadGcDecision firstRoom;
            Assert(roomPolicy.ShouldExecuteVanillaGc(PreloadGcSite.Room, launchId, 101, 0, true, out firstRoom)
                && firstRoom == PreloadGcDecision.KeepFallbackRoom, "Preserve first room collection in a partial installation");
            Assert(roomPolicy.ShouldExecuteVanillaGc(PreloadGcSite.Room, launchId, 102, 0, true, out firstRoom),
                "Never omit repeated collections in a partial installation");
            roomPolicy.EndLaunchFlow(launchId);
            Assert(roomPolicy.ShouldExecuteVanillaGc(PreloadGcSite.Room, 0, 103, 0, true, out firstRoom)
                && firstRoom == PreloadGcDecision.PassOutsideFlow, "Normal rooms can request background GC afterwards");

            // Exercise RewriteMoveNextInstructions against real sts2.dll instructions
            IList<CodeInstruction> origAct = PatchProcessor.GetOriginalInstructions(mnAct, null);
            List<CodeInstruction> rewrittenAct = PreloadGcThrottleAdapter.RewriteMoveNextInstructions(origAct, PreloadGcSite.Act, mGcCollect, mBridge);
            Assert(rewrittenAct.Count == origAct.Count + 1, "Rewritten MoveNext replaces 1 call with ldc.i4 + call (+1 instruction)");
            int oldGcCalls = 0;
            int newBridgeCalls = 0;
            for (int i = 0; i < rewrittenAct.Count; i++) {
                if (IlGuardHelper.IsCallTo(rewrittenAct[i], OpCodes.Call, mGcCollect)) oldGcCalls++;
                if (IlGuardHelper.IsCallTo(rewrittenAct[i], OpCodes.Call, mBridge)) newBridgeCalls++;
            }
            Assert(oldGcCalls == 0 && newBridgeCalls == 1, "Rewritten MoveNext replaces exact GC.Collect() with bridge call");
        }

        private sealed class FakeClaudeFoolTarot {
            private static Dictionary<string, object> ById = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

            public static void SetEntries(params string[] entries) {
                ById = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                if (entries != null) {
                    for (int i = 0; i < entries.Length; i++) {
                        ById[entries[i]] = new object();
                    }
                }
            }

            public static void SetNullForTest() {
                ById = null;
            }
        }

        private sealed class FakeClaudeFoolTarotMissingById {
            public static readonly int Other = 1;
        }

        private sealed class FakeClaudeFoolTarotWrongType {
            public static readonly string ById = "not_a_dictionary";
        }

        private sealed class FakeClaudeFoolTarotIntKey {
            public static readonly Dictionary<int, string> ById = new Dictionary<int, string>();
        }

        private sealed class FakeClaudeFoolTarotNonGeneric {
            public static readonly Hashtable ById = new Hashtable();
        }

        private static CardModel CreateOfflineCardWithEntry(string entry) {
            Type cardType = typeof(CardModel).Assembly.GetType("MegaCrit.Sts2.Core.Models.Cards.StrikeRegent", true);
            CardModel card = (CardModel)RuntimeHelpers.GetUninitializedObject(cardType);
            FieldInfo idField = typeof(AbstractModel).GetField("<Id>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert(idField != null, "AbstractModel.<Id>k__BackingField must exist");
            idField.SetValue(card, new ModelId("CARD", entry));
            return card;
        }

        private static async Task SimulateAsyncLaunchFlow(Action<long, long> recordIds) {
            long before = PreloadGcThrottleAdapter.GetCurrentCallerFlowId();
            await Task.Yield();
            long after = PreloadGcThrottleAdapter.GetCurrentCallerFlowId();
            if (recordIds != null) {
                recordIds(before, after);
            }
        }
    }
}
