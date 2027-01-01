using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Linq;
using MegaCrit.Sts2.Core.Assets;
using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    // A compiled, opt-in convention for author-owned lazy caches. No callback
    // names come from a PCK, text hint, log or saved history. Our plan never
    // stores their objects, creates instances or takes over their fallback.
    internal static class OwnerCache {
        internal const string Contract="SmootherIntegration.OwnerCacheV1";
        internal const int MaxEntries=8, MaxModules=4, MaxPerModule=6, MaxKiB=8192;
        private const BindingFlags PublicStatic=BindingFlags.Public|BindingFlags.Static|BindingFlags.DeclaredOnly;
        internal static bool Calling { get; private set; }

        internal sealed class Source {
            internal string Root;
            internal int Cost;
            internal Func<string,int,Resource> Get;
        }
        internal sealed class Result {
            internal int Calls, Ready, Duplicates, Errors, Limited, Entries, KiB;
        }

        internal static bool Matches(string characters,string hero,bool ownsHero) {
            if (string.IsNullOrEmpty(characters) || string.IsNullOrEmpty(hero) || characters.Length>512) return false;
            if (characters=="@self") return ownsHero;
            var roles=characters.Split(',');
            if (roles.Length>16) return false;
            bool found=false;
            foreach (string role in roles) {
                if (string.IsNullOrWhiteSpace(role) || role.Length>96 || role.Trim()!=role ||
                    role=="*" || role[0]=='@') return false;
                if (role==hero) found=true;
            }
            return found;
        }
        internal static Source Bind(Assembly asm,Type type,string root,string hero,bool ownsHero) {
            if (asm==null || type==null || type.Assembly!=asm || asm.IsDynamic || asm.IsCollectible ||
                !type.IsAbstract || !type.IsSealed || type.IsGenericType || type.IsNested || root==null) return null;
            var roles=type.GetField("Characters",PublicStatic);
            var cost=type.GetField("KiBPerEntry",PublicStatic);
            if (roles==null || !roles.IsLiteral || roles.FieldType!=typeof(string) ||
                !Matches((string)roles.GetRawConstantValue(),hero,ownsHero) ||
                cost==null || !cost.IsLiteral || cost.FieldType!=typeof(int)) return null;
            int kib=(int)cost.GetRawConstantValue();
            if (kib<1 || kib>MaxKiB) return null;
            var method=type.GetMethod("Prepare",PublicStatic,null,new[]{typeof(string),typeof(int)},null);
            if (method==null || method.ReturnType!=typeof(Resource) || !CombatCodeWarmup.Eligible(method) ||
                (method.CallingConvention & CallingConventions.VarArgs)!=0) return null;
            var args=method.GetParameters();
            if (args.Length!=2 || args[0].ParameterType!=typeof(string) || args[1].ParameterType!=typeof(int)) return null;
            var callback=(Func<string,int,Resource>)method.CreateDelegate(typeof(Func<string,int,Resource>));
            return new Source { Root=root, Cost=Math.Max(512,kib), Get=callback };
        }

        private static ulong Invoke(Source source,string hero,int index) {
            Resource value=source.Get(hero,index);
            if (object.ReferenceEquals(value,null)) return 0;
            if (!GodotObject.IsInstanceValid(value) || value is Script || value.ResourceLocalToScene)
                throw new InvalidOperationException("Expected a valid shared resource");
            string path=value.ResourcePath;
            if (!string.IsNullOrEmpty(path) && !RunAssets.IsPath(path,source.Root))
                throw new InvalidOperationException("Expected a local resource or an in-memory resource");
            return value.GetInstanceId();
        }

        internal static Result Execute(IList<Source> providers,string hero,int slots,int kib,
                                       Func<bool> stop,Func<Source,string,int,ulong> invoke) {
            var result=new Result();
            if (Calling || slots<=0 || kib<=0 || providers.Count==0) return result;
            var ids=new HashSet<ulong>();
            int bound=Math.Min(MaxEntries,slots),free=Math.Min(MaxKiB,kib);
            Calling=true;
            try {
                // Round-robin: a large provider must not monopolize all slots.
                int count=Math.Min(providers.Count,MaxModules);
                var finished=new bool[count];
                for (int i=0;i<MaxPerModule;++i) {
                    for (int j=0;j<count;++j) {
                        if (finished[j]) continue;
                        if (result.Entries>=bound || stop()) { result.Limited++;return result; }
                        var src=providers[j];
                        if (src.Cost>free) { finished[j]=true;result.Limited++;continue; }
                        ulong id;
                        result.Calls++;
                        try { id=invoke(src,hero,i); }
                        catch (Exception) {
                            // A failing factory may already have created an object.
                            result.Errors++;finished[j]=true;id=0;
                        }
                        if (id==0 && !finished[j]) { finished[j]=true;continue; }
                        result.Entries++;free-=src.Cost;result.KiB+=src.Cost;
                        if (id==0) continue;
                        if (!ids.Add(id)) { result.Duplicates++;finished[j]=true;continue; }
                        result.Ready++;
                    }
                }
                return result;
            } finally { Calling=false; }
        }

        private static Ticket _ticket;
        internal static bool HasScheduledSources { get { return _ticket!=null; } }
        internal sealed class Ticket {
            internal List<Source> Owners;
            internal string Hero;
            internal int Slots, KiB;
        }

        // Resolve on the first combat setup, after run assets and owner
        // initialization. The ordinary game load path remains unchanged.
        internal static void Cancel() { _ticket=null; }
        internal static Ticket Schedule(Assembly owner,string hero,List<ResourceHint> selected) {
            int slots,kib;
            ResourcePlan.Remaining(selected,out slots,out kib);
            if (owner==null || string.IsNullOrEmpty(hero) || slots<=0 || kib<512) return null;
            return new Ticket { Hero=hero, Slots=slots, KiB=kib };
        }
        internal static void Plan(Assembly owner,string hero,List<ResourceHint> selected) {
            if (Calling || System.Environment.GetEnvironmentVariable("STS2_OWNER_CACHE")=="0") return;
            var ticket=Schedule(owner,hero,selected);
            if (ticket==null) return;
            ticket.Owners=Discover(owner,hero);
            if (ticket.Owners!=null) _ticket=ticket;
        }
        internal static void BeginCombat() {
            if (System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId) return;
            var ticket=_ticket;
            _ticket=null;
            if (ticket==null || Calling || Diagnostics.IsShuttingDown ||
                !CompatConfig.EnableSharedVisualPreload || System.Environment.GetEnvironmentVariable("STS2_OWNER_CACHE")=="0") return;
            try {
                if (!PreloadManager.Enabled) return;
                ticket.Owners.RemoveAll(s=>!StillLoaded(s));
                if (ticket.Owners.Count>0) Prepare(ticket.Owners,ticket.Hero,ticket.Slots,ticket.KiB);
            } catch (Exception ex) { Diagnostics.EnqueueNote("OwnerCache skipped "+ex.GetType().Name); }
        }
        private static bool StillLoaded(Source source) {
            foreach (var mod in ModManager.Mods) {
                if (mod==null || mod.state!=ModLoadState.Loaded || mod.assemblies==null || mod.manifest==null) continue;
                if (mod.assemblies.Contains(source.Get.Method.Module.Assembly) &&
                    ResourceHints.Root(mod.manifest.id)==source.Root) return true;
            }
            return false;
        }
        private static List<Source> Discover(Assembly owner,string hero) {
            long start=Stopwatch.GetTimestamp();
            List<Source> sources=null;
            int checkedCount=0;
            foreach (var mod in ModManager.Mods) {
                if (mod==null || mod.state!=ModLoadState.Loaded || mod.manifest==null || mod.assemblies==null) continue;
                foreach(var asm in mod.assemblies) {
                    if (++checkedCount>128 || Stopwatch.GetElapsedTime(start).TotalMilliseconds>8) break;
                    if (asm==null || asm.IsDynamic || asm.IsCollectible || asm==typeof(OwnerCache).Assembly) continue;
                    try {
                        Type type=asm.GetType(Contract,false,false);
                        if (type==null) continue;
                        var source=Bind(asm,type,ResourceHints.Root(mod.manifest.id),hero,mod.assemblies.Contains(owner));
                        if (source==null) continue;
                        if (sources==null) sources=new List<Source>();
                        if (!sources.Exists(x=>x.Root==source.Root || x.Get==source.Get)) sources.Add(source);
                    } catch (Exception ex) { Diagnostics.EnqueueNote("OwnerCache binding skipped "+ex.GetType().Name); }
                }
                if (checkedCount>128 || Stopwatch.GetElapsedTime(start).TotalMilliseconds>8 || (sources!=null && sources.Count==MaxModules)) break;
            }
            return sources;
        }
        private static void Prepare(List<Source> sources,string hero,int slots,int kib) {
            long calls=Stopwatch.GetTimestamp();
            var result=Execute(sources,hero,slots,kib,delegate {
                return Diagnostics.IsShuttingDown || Stopwatch.GetElapsedTime(calls).TotalMilliseconds>=8;
            },Invoke);
            GD.Print("[Sts2PerfCompatFix] OwnerCache hero="+hero+" sources="+sources.Count+" calls="+result.Calls+
                " ready="+result.Ready+" duplicate="+result.Duplicates+" failed="+result.Errors+
                " limited="+result.Limited+" chargedKiB="+result.KiB+" us="+(long)(Stopwatch.GetElapsedTime(calls).TotalMilliseconds*1000));
        }
    }
}
