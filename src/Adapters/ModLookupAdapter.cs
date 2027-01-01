using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    // Replace only literal conversions/lookups in the inspected methods. Never
    // cache a provider, a user setting, the GDScript dictionary or a texture.
    internal static class ModLookupAdapter {
        internal const string Loader = "STS2SkinChanger.Core.ManagedSkinModLoader";
        private const string Options = "claude_fool_opts";
        private const string TableBody = "A869E53A0E6B4EF6EE9FCD17610E3E70D8E56717AB36B15766E0E0DB88381CB4";

        private sealed class Miss { public long Generation = -1; }
        private static readonly ConditionalWeakTable<Assembly, Miss> Missing = new ConditionalWeakTable<Assembly, Miss>();
        private static StringName _options;
        [ThreadStatic] internal static int MissHits, NameHits;

        // Keep all of Merchant2CuteII's discovery order, version checks and
        // calls into a present SkinChanger. New assemblies are always queried.
        public static Type Resolve(Assembly assembly, string name) {
            HarmonyModuleCacheEngine engine = Volatile.Read(ref HarmonyModuleCacheBridge.ActiveEngine);
            if (name != Loader || engine == null || !engine.IsInstalled || engine.IsDisabled ||
                assembly.IsDynamic || assembly.IsCollectible) return assembly.GetType(name);
            long generation = engine.CurrentGeneration;
            Miss miss = Missing.GetOrCreateValue(assembly);
            if (Volatile.Read(ref miss.Generation) == generation) {
                MissHits++;
                return null;
            }
            Type type = assembly.GetType(name);
            if (type == null && engine.CurrentGeneration == generation)
                Volatile.Write(ref miss.Generation, generation);
            return type;
        }

        public static StringName GetOptionsKey(string name) {
            if (name != Options || Diagnostics.IsShuttingDown ||
                Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) return new StringName(name);
            NameHits++;
            return _options ?? (_options = new StringName(name));
        }

        internal static void Release() {
            StringName key = _options;
            _options = null;
            if (key != null) key.Dispose();
        }

        internal static void TryInstall(Assembly asm, PatchRegistry registry, bool merchant) {
            Type type = asm.GetType(merchant ? "Merchant2CuteII.script.Compat.SkinChangerCompatibility" : "ClaudeFool.Settings");
            if (type == null) return;
            string name = merchant ? "Discover" : "Table";
            string key = PatchRegistry.BuildModuleKey(merchant ? "MerchantSkinLookup" : "ClaudeOptionsKey", asm);
            if (registry.IsAdapterCompleted(key)) return;
            MethodInfo target = type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static |
                BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
            if (!CanPatch(target,merchant)) {
                registry.Record(key, name, HookInstallStatus.Unsupported, "Lookup changed");
                return;
            }
            MethodInfo patch = typeof(ModLookupAdapter).GetMethod("Rewrite", BindingFlags.Static | BindingFlags.NonPublic);
            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryTranspile(key, name, target, patch, applied)
                    ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        // Discover can gain more optional services without changing the
        // loader search. Match one literal + virtual call, never cache the
        // provider or touch the subsequent service/version checks.
        internal static int LoaderSite(List<CodeInstruction> il) {
            var get=typeof(Assembly).GetMethod("GetType",new Type[]{typeof(string)});
            int site=-1;
            for(int i=1;i<il.Count;i++) {
                if(il[i-1].opcode!=OpCodes.Ldstr || (il[i-1].operand as string)!=Loader)continue;
                if(site!=-1 || il[i].opcode!=OpCodes.Callvirt || !il[i].Calls(get) ||
                    il[i].labels.Count!=0 || il[i].blocks.Count!=0)return -1;
                site=i;
            }
            return site;
        }

        private static bool CanPatch(MethodInfo target,bool merchant) {
            if(!merchant)return IlGuardHelper.MatchesBody(target,TableBody);
            if(target==null || target.ReturnType!=typeof(void) || target.IsGenericMethod)return false;
            try { return LoaderSite(PatchProcessor.GetOriginalInstructions(target))>=0; }
            catch(Exception) { return false; }
        }

        [HarmonyPriority(Priority.Last)]
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod) {
            var il=new List<CodeInstruction>(instructions);
            string body=IlGuardHelper.ComputeCanonicalIlFingerprint(il,__originalMethod.DeclaringType);
            if (__originalMethod.Name=="Discover") {
                // Compare to this installed version, not a historical build.
                // If another transpiler already changed it, keep its sequence.
                int site=LoaderSite(il);
                if(site>=0 && IlGuardHelper.MatchesBody(__originalMethod,body))
                    il[site]=new CodeInstruction(OpCodes.Call,typeof(ModLookupAdapter).GetMethod("Resolve"));
                return il;
            }
            if(body!=TableBody)return il;
            MethodInfo from=typeof(StringName).GetMethod("op_Implicit",new Type[]{typeof(string)});
            MethodInfo to=typeof(ModLookupAdapter).GetMethod("GetOptionsKey");
            for (int i = 1; i < il.Count; i++) {
                if (il[i - 1].opcode != OpCodes.Ldstr || (il[i - 1].operand as string) != Options ||
                    !il[i].Calls(from) || il[i].labels.Count != 0 || il[i].blocks.Count != 0) continue;
                il[i] = new CodeInstruction(OpCodes.Call, to);
            }
            return il;
        }
    }
}
