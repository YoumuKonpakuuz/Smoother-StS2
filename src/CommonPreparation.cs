using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    // The game thread snapshots assembly references once after startup. Workers use
    // only these references to prepare compiled-in and learned metadata.
    // No scene calls or assembly discovery on a worker.
    internal sealed class CommonPreparation {
        private readonly Module[] _modules;
        private readonly Type[] _types;
        private int _next, _started, _base, _extra, _generic, _miss, _errors, _typeMiss;
        private readonly int _baseCount, _total, _staticCount;
        private readonly string[] _adaptive;
        private readonly AdaptiveMap _index;
        private readonly bool _captureAvailable;
        private int _learned, _closed, _absent, _ignored;
        private readonly HashSet<ushort> _existing;

        private int _modJobs, _missing;
        private const int ModSlot=6;

        internal static Module[] CaptureActive() {
            var active=new HashSet<Module>();
            foreach(var mod in ModManager.Mods) {
                if(mod.state!=ModLoadState.Loaded || mod.assemblies==null)continue;
                foreach(var a in mod.assemblies) {
                    if(a==null || a==typeof(CommonPreparation).Assembly || a.IsCollectible || a.IsDynamic)continue;
                    active.Add(a.ManifestModule);
                }
            }
            var result=new Module[active.Count];
            active.CopyTo(result);
            return result;
        }

        internal static Module[] MatchActive(Module[] standard, Module[] active, Guid[] expected) {
            if(standard.Length>expected.Length)throw new InvalidOperationException("Plan identities");
            var candidates=new Module[expected.Length];
            Array.Copy(standard,candidates,standard.Length);
            var unique=new Dictionary<Guid,Module>();
            foreach(var m in active) {
                if(m==null || m.Assembly.IsDynamic || m.Assembly.IsCollectible)continue;
                Guid key=m.ModuleVersionId;
                Module existing;
                if(!unique.TryGetValue(key,out existing))unique[key]=m;
                else if(existing!=m)unique[key]=null;
            }
            for(int i=standard.Length;i<expected.Length;i++)unique.TryGetValue(expected[i],out candidates[i]);
            return CheckModules(candidates,expected);
        }

        internal CommonPreparation(Module game, Module[] active) {
            var platform = new Module[] {
                game, typeof(Godot.GodotObject).Module, typeof(object).Module,
                typeof(System.Linq.Enumerable).Module, typeof(System.Text.Json.JsonSerializer).Module,
                typeof(System.Text.RegularExpressions.Regex).Module
            };
            _modules=MatchActive(platform,active,CommonCodePlan.Ids);
            _index=new AdaptiveMap(platform,active);
            _adaptive=AdaptiveCapture.Load(_index,out _captureAvailable);
            foreach(var m in _modules)if(m==null)_missing++;
            _existing = new HashSet<ushort>(CombatCodeProfile.Rows);
            _baseCount = _modules[0]==game && CombatCodeProfile.Matches(game.ModuleVersionId) ? CombatCodeProfile.Rows.Length : 0;
            _staticCount = _baseCount + CommonCodePlan.Jobs.Length/2;
            _total = _staticCount + _adaptive.Length;
            _types = new Type[CommonCodePlan.TypeCount+1];
            LoadTypes();
        }

        // Reject just the changed module. A generic that refers to it will
        // also be unavailable. No type or method is selected by name alone.
        internal static Module[] CheckModules(Module[] actual, Guid[] expected) {
            if (actual.Length!=expected.Length) throw new InvalidOperationException("Module table");
            var modules = new Module[actual.Length];
            for (int i = 0; i < actual.Length; i++) {
                var m = actual[i];
                if (m!=null && !m.Assembly.IsDynamic && !m.Assembly.IsCollectible &&
                    m.ModuleVersionId==expected[i]) modules[i] = m;
            }
            return modules;
        }
        internal static int WorkerCount(int logical) {
            return Math.Min(3, Math.Max(1, logical/4));
        }

        // Types form a topologically sorted table. The encoded number is a
        // module slot and a 24-bit metadata row. Index zero signals no owner.
        private void LoadTypes() {
            int[] entries = CommonCodePlan.Types;
            int p = 0;
            for (int i = 1; i < _types.Length; i++) {
                if (!CombatCodeWarmup.WaitForSlot(0)) return;
                int code = entries[p++], count = entries[p++], at = p;
                p += count;
                if (count<0 || count>8 || p>entries.Length)throw new InvalidOperationException("Type table");
                try {
                    var module = _modules[code>>24];
                    if (module==null) continue;
                    Type type = module.ResolveType(0x02000000 | (code&0xFFFFFF));
                    if (type.Module!=module || type==typeof(void) || type.IsPointer || type.IsByRef) continue;
                    if (count>0) {
                        if (!type.IsGenericTypeDefinition) continue;
                        var parts = new Type[count];
                        bool ready = true;
                        for(int k=0;k<count;k++) {
                            int id = entries[at+k];
                            if(id<=0 || id>=i || _types[id]==null) { ready=false; break; }
                            parts[k] = _types[id];
                        }
                        if (!ready) continue;
                        type = type.MakeGenericType(parts);
                    }
                    if (!type.ContainsGenericParameters)_types[i] = type;
                } catch (Exception) { /* unsupported instantiation */ }
                finally {if (_types[i]==null) _typeMiss++;}
            }
            if(p!=entries.Length)throw new InvalidOperationException("Type table length");
        }

        internal static MethodInfo Resolve(Module m, int row, Type owner) {
            if (m==null || row<1 || row>0xFFFFFF) return null;
            var method = m.ResolveMethod(0x06000000 | row) as MethodInfo;
            if (method==null || method.IsGenericMethod || method.Module!=m || method.DeclaringType==null) return null;
            if (owner!=null) {
                if (!owner.IsConstructedGenericType || owner.ContainsGenericParameters ||
                    owner.Module!=m || method.DeclaringType!=owner.GetGenericTypeDefinition()) return null;
                method = MethodBase.GetMethodFromHandle(method.MethodHandle,owner.TypeHandle) as MethodInfo;
                if (method==null || method.DeclaringType!=owner || method.Module!=m) return null;
            }
            return CombatCodeWarmup.Eligible(method) ? method : null;
        }

        private void Work(int lane) {
            // A worker failure cannot unwind the game process.
            try { WorkBlocks(lane); }
            catch(Exception) { Interlocked.Increment(ref _errors); }
        }

        // Merge stores new observations first. Give the user's recent combat code
        // an early turn even when leaving the menu before the common plan finishes.
        // Interleave the two ordered streams until one runs out, then drain the other.
        internal static int JobAt(int ticket,int standard,int learned) {
            int paired=Math.Min(standard,learned);
            if(ticket<2*paired)
                return (ticket>>1)+((ticket&1)==0 ? standard : 0);
            return ticket-paired+(standard<learned ? standard : 0);
        }

        private void WorkBlocks(int lane) {
            int original=0, extra=0, generic=0, mods=0, missed=0, failed=0;
            int prepared=0,closed=0,ignored=0,absent=0;
            while(CombatCodeWarmup.WaitForSlot(lane)) {
                int ticket = Interlocked.Increment(ref _next) - 1;
                if(ticket >= _total) break;
                int i=JobAt(ticket,_staticCount,_adaptive.Length);
                if(i>=_staticCount) {
                    try {
                        var target=_index.Decode(_adaptive[i-_staticCount]);
                        if(target==null) {absent++;continue;}
                        if(!CombatCodeWarmup.WaitForSlot(0))break;
                        RuntimeHelpers.PrepareMethod(target.MethodHandle);
                        prepared++;
                        if(target.IsGenericMethod)closed++;
                    } catch(Exception) {ignored++;}
                    continue;
                }
                int entry=i-_baseCount;
                int code=entry<0 ? CombatCodeProfile.Rows[i] : CommonCodePlan.Jobs[entry*2];
                int type=entry<0 ? 0 : CommonCodePlan.Jobs[entry*2+1];
                if (entry>=0 && _baseCount!=0 && type==0 && code<=ushort.MaxValue && _existing.Contains((ushort)code))continue;
                try {
                    var owner=_types[type];
                    if(type!=0 && owner==null) {missed++;continue;}
                    var method=Resolve(_modules[code>>24], code&0xFFFFFF, owner);
                    if (method==null) {missed++;continue;}
                    if(!CombatCodeWarmup.WaitForSlot(0))break;
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);
                    if(entry<0)original++;
                    else {extra++;if(type!=0)generic++;if((code>>24)>=ModSlot)mods++;}
                } catch (Exception) { failed++; }
            }
            Interlocked.Add(ref _learned,prepared);
            Interlocked.Add(ref _closed,closed);
            Interlocked.Add(ref _ignored,ignored);
            Interlocked.Add(ref _absent,absent);
            if(original+extra+prepared>0)Interlocked.Increment(ref _started);
            Interlocked.Add(ref _base,original);
            Interlocked.Add(ref _extra,extra);
            Interlocked.Add(ref _generic,generic);
            Interlocked.Add(ref _modJobs,mods);
            Interlocked.Add(ref _miss,missed);
            Interlocked.Add(ref _errors,failed);
        }

        internal static string Summary(bool available,int history,int learned,int skipped,int standard,
            int threads,double ms,bool cancelled,int errors) {
            return string.Format(CultureInfo.InvariantCulture,
                "CodeWarmup adaptive={0} history={1} learned={2} historySkipped={3} remaining={4} standard={5} threads={6} elapsedMs={7:F1} cancelled={8} errors={9}",
                available ? "on" : "unavailable",history,learned,skipped,history-learned-skipped,
                standard,threads,ms,cancelled,errors);
        }

        internal string Prepare(int limit,long start,out string summary) {
            // This runs on the existing low priority worker. Only that
            // worker waits for peers. The game thread never waits for us.
            var peers=new List<Thread>(Math.Max(0,limit-1));
            for(int i=1;i<limit && !CombatCodeWarmup.Stopping;i++) {
                try {
                    int lane=i;
                    var t=new Thread(delegate() { Work(lane); }) { IsBackground=true, Priority=ThreadPriority.BelowNormal, Name="Smoother shared JIT" };
                    t.Start();
                    peers.Add(t);
                } catch (Exception) { break; }
            }
            Work(0);
            // Lane zero runs until the queue is exhausted. Peers that hold a
            // ticket must be allowed to finish it before the summary is made.
            CombatCodeWarmup.DrainPeers();
            foreach(var t in peers)t.Join();
            double ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bool cancelled=CombatCodeWarmup.Stopping;
            summary=Summary(_captureAvailable,_adaptive.Length,_learned,_absent+_ignored,
                _base+_extra,_started,ms,cancelled,_errors);
            return string.Format(CultureInfo.InvariantCulture,
                "CodeWarmup prepared={0} skip={1} cancelled={2} error={3} elapsed={4:F1} common={5} generic={6} threads={7} unsupportedTypes={8} modJobs={9} missingModules={10} learned={11} closed={12} absent={13} ignored={14}",
                _base,_miss,cancelled,_errors==0?"none":_errors.ToString(CultureInfo.InvariantCulture),
                ms,_extra,_generic,_started,_typeMiss,_modJobs,_missing,_learned,_closed,_absent,_ignored);
        }
    }
}
