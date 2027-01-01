using System;
using System.Collections.Generic;
using System.Reflection;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    // AssetCache may dispose its managed wrapper when the room changes. A native
    // reference lets CacheMode.Reuse find the texture again. Never serve a cached
    // result ourselves or take ownership of an engine/mod wrapper.
    internal static class CombatTextureReuse {
        private const string Key="CombatTextureReuse";
        private static TextureResidency _slots;
        private static Godot.Collections.Array _refs;
        private static WeakReference<RunState> _run;
        private static bool _combat;

        internal static void Install(PatchRegistry registry) {
            if(!CompatConfig.EnableSharedVisualPreload || registry==null || registry.IsAdapterCompleted(Key))return;
            string error;
            Type[] args={typeof(string)};
            var method=MethodLookup.ResolveNonGenericMethodExact(typeof(AssetCache),"LoadAsset",
                BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly,false,typeof(Resource),args,out error);
            if(method==null) {
                registry.Record(Key,"AssetCache.LoadAsset",HookInstallStatus.Unsupported,error);
                return;
            }
            var pre=typeof(CombatTextureReuse).GetMethod("Before",BindingFlags.Static|BindingFlags.NonPublic);
            var post=typeof(CombatTextureReuse).GetMethod("Observe",BindingFlags.Static|BindingFlags.NonPublic);
            registry.InstallAdapter(Key,delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryPatchExact(Key,"AssetCache.LoadAsset",method,false,typeof(Resource),
                    args,pre,post,null,applied)?AdapterInstallResult.Completed:AdapterInstallResult.Failed;
            });
        }

        // Optional evidence only. Failure to bind must leave the existing
        // miss and lifetime hooks independent and fully operational.
        internal static void InstallConsumption(PatchRegistry registry) {
            const string name="TextureDemand";
            if(!CompatConfig.EnableSharedVisualPreload || registry==null || !registry.IsAdapterCompleted(Key) ||
                registry.IsAdapterCompleted(name))return;
            Type[] args={typeof(string)};
            string error;
            var method=MethodLookup.ResolveNonGenericMethodExact(typeof(AssetCache),"GetAsset",
                BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly,false,typeof(Resource),args,out error);
            if (method==null) {
                registry.Record(name,"AssetCache.GetAsset",HookInstallStatus.Unsupported,error);
                return;
            }
            var post=typeof(CombatTextureReuse).GetMethod("Returned",BindingFlags.Static|BindingFlags.NonPublic);
            registry.InstallAdapter(name,delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryPatchExact(name,"AssetCache.GetAsset",method,false,typeof(Resource),
                    args,null,post,null,applied)?AdapterInstallResult.Completed:AdapterInstallResult.Failed;
            });
        }

        private static void Returned(AssetCache __instance,string __0,Resource __result,bool __runOriginal) {
            if (!__runOriginal || !_combat || System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId ||
                !RunAssets.WantsConsumption || !(__result is CompressedTexture2D)) return;
            // A returned wrapper is evidence of demand only. Do not inspect,
            // retain, replace or release it here, even if another mod owns it.
            try {
                if (ReferenceEquals(__instance,PreloadManager.Cache)) RunAssets.ReturnedTexture(__0);
            } catch (Exception) { }
        }

        internal static void Begin() {
            if (System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId) return;
            try {
                RunState current=RunManager.Instance.DebugOnlyGetState();
                RunState previous;
                if(current==null || current.Players.Count!=1) { Release();return; }
                if(_run==null || !_run.TryGetTarget(out previous) || !ReferenceEquals(current,previous)) {
                    Release();
                    _run=new WeakReference<RunState>(current);
                }
                if (_combat) return;
                if (_slots==null) _slots=new TextureResidency();
                _slots.Begin();
                _combat=true;
                RunAssets.BeginCombat();
            } catch(Exception) { Release(); }
        }
        internal static void End() {
            if (!_combat || System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId) return;
            _combat=false;
            CacheDiscovery.End();
            RunAssets.EndGlyphSurvey();
            try {
                if (_refs!=null && _slots!=null) _slots.End(ReleaseSlot);
            } catch (Exception) { Release(); }
        }
        private static void ReleaseSlot(int slot) { _refs[slot]=default(Variant); }

        // Estimated bytes including mipmap headroom. No eviction during play.
        internal static int Charge(int width,int height,int count,int used) {
            if(width<=0 || height<=0 || width>1024 || height>1024 || count>=32 || used<0)return 0;
            int bytes=width*height*6;
            return bytes<=(1<<20) && used<=(8<<20)-bytes ? bytes : 0;
        }
        private static void Before(out long __state) {
            __state=_combat && System.Environment.CurrentManagedThreadId==Diagnostics.MainThreadId
                ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        }

        private static void Observe(AssetCache __instance,string __0,Resource __result,long __state,bool __runOriginal) {
            if(!__runOriginal || __state==0 || !_combat || System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId ||
                !SharedVisualPreloadManager.IsActive || !(__result is CompressedTexture2D))return;
            try {
                int us=(int)Math.Min(50000,System.Diagnostics.Stopwatch.GetElapsedTime(__state).TotalMicroseconds);
                var tex=(CompressedTexture2D)__result;
                if(!RunAssets.IsPath(__0,"res://") || !GodotObject.IsInstanceValid(tex) ||
                    tex.ResourceLocalToScene || tex.ResourcePath!=__0 || RunAssets.Managed(__0))return;
                int width=tex.GetWidth(), height=tex.GetHeight();
                if(!ReferenceEquals(ResourceLoader.GetCachedRef(__0),tex))return;
                if (ReferenceEquals(__instance,PreloadManager.Cache))
                    RunAssets.ObserveTexture(__0,width,height,us);
                if (RunAssets.Reserved(__0) || _slots==null) return;
                int slot=_slots.Observe(__0,tex.GetInstanceId(),width,height);
                if (slot<0) return;
                if (_refs==null) {
                    _refs=new Godot.Collections.Array();
                    _refs.Resize(TextureResidency.Capacity);
                }
                using (var value=Variant.From(tex)) _refs[slot]=value;
            } catch(Exception) { Release(); }
        }
        internal static void Release() {
            if(System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId)return;
            _combat=false;
            _run=null;
            var refs=_refs;
            var ledger=_slots;
            _refs=null;
            _slots=null;
            try {
                if(refs!=null) {
                    refs.Dispose();
                    if (ledger!=null) Diagnostics.EnqueueNote("CombatTextures released="+ledger.Count+
                        " reused="+ledger.Reused+" estimatedBytes="+ledger.Bytes+" evicted="+ledger.Evicted);
                }
            } catch(Exception) { }
        }
    }
}
