using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    // Opening and ending snapshots, plus short checks following a long frame.
    // Include independent skins alongside character and dependency assets.
    internal static partial class CacheDiscovery {
        internal const string ReportName="smoother-first-use-v1.json";
        internal const int ReportLimit=64*1024;
        internal const int SmallImageKiB=1024;
        private const int MaxImagesKiB=2048;
        private static Index _index;
        private static string _hero;
        private static int _battles, _cursor, _limit, _ticks, _priority, _second;
        private static bool _waiting, _playing, _detail;
        private static bool _enabled;
        private static long _entryUs, _endUs, _pollUs, _maxTick;
        private static int _considered;

        // Discovery can only offer the lowest-priority existing short hold.
        // Re-check actual pack ownership, type, size, availability and live
        // scheduling. Never load a scene or a data resource from saved history.
        internal static SheetStatus Offer(ResourceHistory history,Assembly owner,ResourcePlan plan,
                                          HashSet<string> planned,Func<bool> expired) {
            if (history==null || System.Environment.GetEnvironmentVariable("STS2_CACHE_DISCOVERY")=="0" ||
                System.Environment.GetEnvironmentVariable("STS2_CACHE_TRIAL")=="0") return null;
            var trials=history.LateTrials().ToList();
            if (trials.Count==0) return null;
            var status=new SheetStatus("automatic") { Active=true };
            int remaining=MaxImagesKiB;
            long start=Stopwatch.GetTimestamp();
            Func<bool> stop=delegate {
                return expired() || Stopwatch.GetElapsedTime(start).TotalMilliseconds>12;
            };
            var packs=Capture(owner);
            foreach (var pack in packs) {
                if (stop() || remaining<=0) break;
                List<string> wanted=null;
                foreach (var t in trials) {
                    if (t.Key!=pack.Id || !UniqueOwner(packs,pack.Id,t.Value) || !TextureSheet.Allowed(t.Value) ||
                        planned.Contains(t.Value) || plan.HasPriorRequest(t.Value))continue;
                    if (wanted==null)wanted=new List<string>();
                    wanted.Add(t.Value);
                }
                if(wanted==null) continue;
                try {
                    if (!UsableFile(pack.File)) continue;
                    Dictionary<string,int> sizes;
                    using (var file=Open(pack.File))sizes=TextureIndex.Match(file,wanted,stop);
                    foreach (var path in wanted) {
                        int charge;
                        if (stop()) { status.TimedOut++;continue; }
                        if (!sizes.TryGetValue(path,out charge) || !AllowedCharge(charge,remaining) ||
                            !ResourceLoader.Exists(path,"Texture2D")) { status.Invalid++;continue; }
                        plan.OfferSheet(path,charge,status);
                        remaining-=charge;
                    }
                } catch(Exception) { status.Failed++; }
            }
            return status;
        }

        internal static bool AllowedCharge(int size,int remaining) {
            return size>0 && size<=SmallImageKiB && size<=remaining;
        }

        internal static void Start(Assembly owner,string hero,ImpactCheck checks) {
            if (_index!=null || Diagnostics.IsShuttingDown ||
                System.Environment.GetEnvironmentVariable("STS2_CACHE_DISCOVERY")=="0")return;
            bool detail=CompatConfig.EnableBasicDiagnostics;
            var paths=Capture(owner);
            if (paths.Count==0) return;
            var handoff=new Index {Checks=checks};
            _proposed=null;_deferred=null;
            _offered=_retainedOnEntry=0;_closed=false;_nextSample=0;
            var worker=new Thread(delegate() { Build(handoff,paths,detail); }) {
                IsBackground=true, Name="Smoother asset index", Priority=ThreadPriority.BelowNormal
            };
            _hero=hero;_index=handoff;_detail=detail;
            _enabled=true;_playing=_waiting=false;_battles=0;
            worker.Start();
        }
        internal static void Begin() {
            if (_index==null || !_enabled || _battles>=2) return;
            _battles++;
            _playing=false;
            _waiting=true;
            _ticks=_cursor=_limit=_priority=_second=0;
            _entryUs=_endUs=_pollUs=_maxTick=0;
        }
        private static bool PlayerReady() {
            var cm=CombatManager.Instance;
            if (cm==null || !cm.IsInProgress || cm.IsStarting || cm.IsEnding) return false;
            var run=RunManager.Instance.DebugOnlyGetState();
            if (run==null || run.Players.Count!=1) return false;
            var p=run.Players[0].PlayerCombatState;
            return p!=null && p.Phase==PlayerTurnPhase.Play;
        }

        private static void CheckOpening(Item[] items) {
            long start=Stopwatch.GetTimestamp();
            for(int i=0;i<items.Length;++i) {
                if ((i&15)==0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds>=(_detail?6.0:1.2))break;
                var item=items[i];
                item.Saw=false;
                item.Absent=!RunAssets.Reserved(item.Path) && !ResourceLoader.HasCached(item.Path);
                if(item.Priority)_priority++;
                _limit++;
            }
            _second=_priority;
            _entryUs=(long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            _playing=_limit>0;
        }
        internal static int PriorityShare(int priority,int limit) {
            int count=Math.Min(24,limit);
            return Math.Min(priority,Math.Max(16,count-(limit-priority)));
        }
        internal static void Tick(long frameStart) {
            if (!_waiting && !(_playing && (_detail || _window!=null)))return;
            try {
                var items=_index.Ready;
                if (_waiting) {
                    if (!PlayerReady()) {
                        if(_deferred!=null && _index.Checks!=null && _index.Checks.Result!=null) Submit(_deferred);
                        return;
                    }
                    _waiting=false;
                    // Do not wait on storage or snapshot an already active battle.
                    Ready();
                    if (items!=null) { CheckOpening(items);StartWindow(frameStart); }
                    return;
                }
                if (_window!=null) {
                    try { Usage(frameStart,false);_window.Advance(items,_limit,frameStart); }
                    catch(Exception) { _window=null; }
                }
                if (!_detail) return;
                // Extra detail only. A short effect may disappear before
                // the end of a full pass over a large set of unrelated packs.
                if (_ticks>=20000 || _pollUs>=400000) return;
                long t=Stopwatch.GetTimestamp();
                int count=Math.Min(24,_limit);
                int first=PriorityShare(_priority,_limit);
                for(int i=0;i<count;++i) {
                    if ((i&3)==0 && i!=0 && Stopwatch.GetElapsedTime(t).TotalMicroseconds>=65)break;
                    // Alternate groups so one slow call cannot starve skins.
                    bool priority=(i+1)*first/count!=i*first/count;
                    Item item;
                    if (priority) {
                        if (_cursor>=_priority)_cursor=0;
                        item=items[_cursor++];
                    } else {
                        if (_second>=_limit)_second=_priority;
                        item=items[_second++];
                    }
                    if (item.Absent && !item.Saw && ResourceLoader.HasCached(item.Path))item.Saw=true;
                }
                long us=(long)Stopwatch.GetElapsedTime(t).TotalMicroseconds;
                _pollUs+=us;
                if (us>_maxTick)_maxTick=us;
                _ticks++;
            } catch(Exception) { Stop(); }
        }
        private static void Stop() { _playing=_waiting=_enabled=false; }

        internal static void End() {
            _waiting=false;
            _deferred=null;
            try { FinishTrial(); } catch(Exception) { _proposed=null; }
            var ended=_window;
            _window=null;
            if (!_playing)return;
            _playing=false;
            try {
                long start=Stopwatch.GetTimestamp();
                int newItems=0,kept=0;
                var items=_index.Ready;
                for(int i=0;i<_limit;++i) {
                    if ((i&15)==0 && Stopwatch.GetElapsedTime(start).TotalMilliseconds>=(_detail?6.0:1.2))break;
                    var item=items[i];
                    if (!item.Absent || RunAssets.Managed(item.Path))continue;
                    bool now=ResourceLoader.HasCached(item.Path);
                    if (item.Saw || now) { ++item.Battles;newItems++; }
                    if (now) {
                        ++item.AtEnd;
                        if (_battles==2)item.NewInSecond=true;
                        kept++;
                    }
                }
                _endUs=(long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                _considered+=newItems;
                if (ended!=null && (_detail || ended.Found>0 || System.Environment.GetEnvironmentVariable("STS2_IMPACT_LOG")=="1"))
                    GD.Print("[Sts2PerfCompatFix] ImpactSurvey checks="+ended.Count+" examined="+ended.Examined+
                    " found="+ended.Found+" us="+(int)ended.TotalUs+" peakUs="+(int)ended.WorstUs);
                Diagnostics.EnqueueNote("FirstUse battle="+_battles+" checked="+_limit+
                    " priority="+_priority+" present="+newItems+" end="+kept+" openUs="+_entryUs+" endUs="+_endUs+
                    " pollUs="+_pollUs+" maxPollUs="+_maxTick);
            } catch(Exception) { Stop(); }
        }

        internal static byte[] Export(string hero,int battles,IEnumerable<Item> items) {
            if (battles<1 || battles>2 || ResourceHints.Root(hero)==null) return null;
            using(var stream=new MemoryStream()) {
                using(var w=new Utf8JsonWriter(stream)) {
                    w.WriteStartObject();
                    w.WriteString("schema","Smoother.FirstUse.v1");w.WriteString("hero",hero);
                    w.WriteNumber("battles",battles);
                    w.WriteStartArray("entries");
                    int n=0;
                    foreach(var r in items) {
                        if (r.Battles==0 || r.Battles>battles || r.AtEnd<0 || r.AtEnd>r.Battles ||
                            !Owned(r.Owner,r.Path) || r.Path.Length+r.Owner.Length>256)continue;
                        w.WriteStartObject();
                        w.WriteString("owner",r.Owner);w.WriteString("path",r.Path);
                        w.WriteNumber("battles",r.Battles);w.WriteNumber("end",r.AtEnd);
                        w.WriteEndObject();
                        if(++n>=32)break;
                    }
                    w.WriteEndArray();w.WriteEndObject();
                }
                return stream.Length<=ReportLimit?stream.ToArray():null;
            }
        }

        internal static void Flush(ResourceHistory history) {
            _window=null;
            _deferred=null;
            Index handoff=_index;
            if (handoff==null) { _proposed=null;return; }
            _index=null;
            handoff.Cancelled=true;
            _waiting=_playing=false;
            try {
                Item[] items=handoff.Ready;
                if(!_enabled || items==null || _battles==0 || history==null)return;
                int learned=0;
                foreach (var item in items) {
                    if(item.AtEnd>=2 && item.ImpactKiB==0 && !RunAssets.Reserved(item.Path) &&
                        history.RememberLate(item.Owner,item.Path,item.AtEnd)) ++learned;
                }
                int impact=SaveImpact(history,items);
                // Let ordinary observations and large images claim their slots first.
                int extended=history.RenewSmall(items,RunAssets.Reserved);
                bool saved=false;
                if (_detail && ModFiles.Current!=null) {
                    var bytes=Export(_hero,_battles,items);
                    if(bytes!=null)saved=ModFiles.Current.Write(ReportName,bytes);
                }
                if (_detail || learned!=0 || impact!=0 || extended!=0)
                    GD.Print("[Sts2PerfCompatFix] FirstUse packs="+handoff.SourceCount+" partial="+handoff.Partial+
                        " paths="+items.Length+" seen="+_considered+" learned="+learned+
                        " report="+saved+" scanUs="+handoff.ScanUs+" impact="+impact+" extended="+extended);
            } catch(Exception ex) { Diagnostics.EnqueueNote("FirstUse finish skipped "+ex.GetType().Name); }
            finally { _enabled=false;_considered=0;_hero=null;_proposed=null; }
        }
    }
}
