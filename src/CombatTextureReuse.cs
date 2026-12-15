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
        private static readonly Dictionary<string,ulong> Ids=new Dictionary<string,ulong>(StringComparer.Ordinal);
        private static Godot.Collections.Array _refs;
        private static WeakReference<RunState> _run;
        private static bool _combat;
        private static int _bytes,_reused;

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
            var post=typeof(CombatTextureReuse).GetMethod("Observe",BindingFlags.Static|BindingFlags.NonPublic);
            registry.InstallAdapter(Key,delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryPatchExact(Key,"AssetCache.LoadAsset",method,false,typeof(Resource),
                    args,null,post,null,applied)?AdapterInstallResult.Completed:AdapterInstallResult.Failed;
            });
        }

        internal static void Begin() {
            _combat=false;
            try {
                RunState current=RunManager.Instance.DebugOnlyGetState();
                RunState previous;
                if(current==null || current.Players.Count!=1) { Release();return; }
                if(_run==null || !_run.TryGetTarget(out previous) || !ReferenceEquals(current,previous)) {
                    Release();
                    _run=new WeakReference<RunState>(current);
                }
                _combat=true;
            } catch(Exception) { Release(); }
        }
        internal static void End() { _combat=false; }

        // Estimated bytes including mipmap headroom. No eviction during play.
        internal static int Charge(int width,int height,int count,int used) {
            if(width<=0 || height<=0 || width>1024 || height>1024 || count>=32 || used<0)return 0;
            int bytes=width*height*6;
            return bytes<=(1<<20) && used<=(8<<20)-bytes ? bytes : 0;
        }
        private static void Observe(string __0,Resource __result) {
            if(!_combat || System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId ||
                !SharedVisualPreloadManager.IsActive || !(__result is CompressedTexture2D))return;
            try {
                var tex=(CompressedTexture2D)__result;
                if(!RunAssets.IsPath(__0,"res://") || !GodotObject.IsInstanceValid(tex) ||
                    tex.ResourceLocalToScene || tex.ResourcePath!=__0)return;
                ulong old;
                if(Ids.TryGetValue(__0,out old)) {
                    if(old==tex.GetInstanceId())_reused++;
                    return;
                }
                int charge=Charge(tex.GetWidth(),tex.GetHeight(),Ids.Count,_bytes);
                if(charge==0 || !ReferenceEquals(ResourceLoader.GetCachedRef(__0),tex))return;
                if(_refs==null)_refs=new Godot.Collections.Array();
                using(var v=Variant.From(tex))_refs.Add(v);
                Ids.Add(__0,tex.GetInstanceId());
                _bytes+=charge;
            } catch(Exception) { _combat=false; }
        }
        internal static void Release() {
            if(System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId)return;
            _combat=false;
            _run=null;
            var refs=_refs;
            _refs=null;
            try {
                if(refs!=null) {
                    refs.Dispose();
                    Diagnostics.EnqueueNote("CombatTextures released="+Ids.Count+" reused="+_reused+" estimatedBytes="+_bytes);
                }
            } catch(Exception) { }
            Ids.Clear();
            _bytes=_reused=0;
        }
    }
}
