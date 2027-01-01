using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Godot;

namespace Sts2PerfCompatFix {
    internal static partial class CacheDiscovery {
        internal const int MaxImpact=4, MaxImpactKiB=14*1024;
        internal static bool ImpactSize(int kib) {
            // The existing two-battle path owns small images. A single
            // coincidence must not promote one to several future trials.
            return kib>SmallImageKiB && kib<=6*1024;
        }
        internal static int TextureCharge(string path,object resource) {
            try {
                var texture=resource as CompressedTexture2D;
                if (texture==null || !GodotObject.IsInstanceValid(texture) ||
                    texture.ResourceLocalToScene || texture.ResourcePath!=path) return 0;
                return TextureIndex.ImpactEstimate(texture.GetWidth(),texture.GetHeight());
            } catch(Exception) { return 0; }
        }
        private static ImpactWindow _window;
        // A bounded before/after cache check. Elapsed time belongs to the
        // whole frame, not to any single resource observed in the interval.
        internal sealed class ImpactWindow {
            private long _previous, _gc, _started;
            private double _pace;
            private int _cursor;
            private bool _sweep,_measured;
            internal int Count, Examined, Found;
            internal double TotalUs, WorstUs;
            internal static bool Trigger(double elapsedMs,double pauseMs,double paceMs) {
                return pauseMs>=0 && elapsedMs<250 && elapsedMs-pauseMs>=Math.Max(24.0,paceMs*1.65);
            }
            internal void Open(long now,long gc) {
                _previous=now;
                _gc=gc;
            }
            internal bool Next(long now,long gc) {
                double elapsed=Stopwatch.GetElapsedTime(_previous,now).TotalMilliseconds;
                double pause=(gc-_gc)/10000.0;
                Open(now,gc);
                // Seed from the current battle. A normal 24/30 FPS cap or a
                // return from a long pause must not arm the first survey.
                if (elapsed<=0 || elapsed>=250 || pause<0) {
                    _measured=_sweep=false;
                    return false;
                }
                if (!_measured) {
                    _pace=Math.Max(1.0,Math.Min(120.0,elapsed));
                    _measured=true;
                    return false;
                }
                if (_sweep && Stopwatch.GetElapsedTime(_started,now).TotalMilliseconds>320) _sweep=false;
                if (!_sweep && Count<12 && Trigger(elapsed,pause,_pace) &&
                    (Count==0 || Stopwatch.GetElapsedTime(_started,now).TotalMilliseconds>=350)) {
                    Count++;
                    _started=now;
                    _cursor=0;
                    _sweep=true;
                }
                if (elapsed<=120) _pace+=.0625*(Math.Min(elapsed,_pace*1.5)-_pace);
                return _sweep;
            }
            internal bool Finished {get{return TotalUs>=10000 || (Count>=12 && !_sweep);}}
            internal void Advance(Item[] items,int end,long now) {
                if (Finished || !Next(now,GC.GetTotalPauseDuration().Ticks))return;
                long t=Stopwatch.GetTimestamp();
                // Spread the observation, never an actual load, over a
                // short window. Leave queues, scenes and scripts untouched.
                for(int n=0;n<32 && _cursor<end;++n) {
                    if(n!=0 && (n&3)==0 && Stopwatch.GetElapsedTime(t).TotalMicroseconds>=55)break;
                    var item=items[_cursor++];
                    if (!item.Absent || item.Inspected || (_detail && !TextureSheet.Allowed(item.Path)))continue;
                    Examined++;
                    if (!ResourceLoader.HasCached(item.Path))continue;
                    item.Inspected=true;
                    if (RunAssets.Reserved(item.Path) || SharedVisualPreloadManager.IsScheduled(item.Path) ||
                        SharedVisualPreloadManager.IsRetainedForCurrentGeneration(item.Path))continue;
                    try {
                        int kib=TextureCharge(item.Path,ResourceLoader.GetCachedRef(item.Path));
                        if (kib==0)continue;
                        item.ImpactKiB=kib;
                        Found++;
                    } catch(Exception) { }
                }
                if(_cursor>=end)_sweep=false;
                double cost=Stopwatch.GetElapsedTime(t).TotalMicroseconds;
                TotalUs+=cost; WorstUs=Math.Max(WorstUs,cost);
            }
        }

        // Main thread: decide eligibility against the original game and owner
        // plans. Only detached values for this run can reach the index worker.
        private static List<ResourceHistory.ImpactTrial> _proposed;
        private static SharedVisualPreloadCoordinator _deferred;
        private static int _offered,_retainedOnEntry;
        private static long _nextSample;
        private static bool _closed;

        internal sealed class ImpactCheck {
            internal ResourceHistory.ImpactTrial[] Requested;
            internal volatile List<ResourceHistory.ImpactTrial> Result;
            internal long CheckUs;
            internal bool Partial;
        }
        internal static ImpactCheck SelectChecks(ResourceHistory history,ResourcePlan plan,
            HashSet<string> scheduled,List<ResourceHint> selected) {
            if(history==null || !ImpactEnabled() ||
               System.Environment.GetEnvironmentVariable("STS2_IMPACT_TRIAL")=="0")return null;
            int slots,left;
            ResourcePlan.Remaining(selected,out slots,out left);
            // The compiled owner callback runs later. Keep its allowance free.
            if(OwnerCache.HasScheduledSources) { slots-=OwnerCache.MaxEntries;left-=OwnerCache.MaxKiB; }
            slots=Math.Min(MaxImpact,slots);
            left=Math.Min(MaxImpactKiB,left);
            if(slots<1 || left<=SmallImageKiB)return null;
            List<ResourceHistory.ImpactTrial> checks=null;
            foreach(var item in history.Impacts()) {
                if(item.KiB>left || scheduled.Contains(item.Path) || plan.HasPriorRequest(item.Path))continue;
                if(checks==null)checks=new List<ResourceHistory.ImpactTrial>();
                checks.Add(item);
                left-=item.KiB;
                if(--slots<=0)break;
            }
            return checks==null ? null:new ImpactCheck {Requested=checks.ToArray()};
        }

        // Background index worker, before the wider directory scan. Never
        // call Godot or enumerate a live mod, history or plan on this thread.
        internal static void Validate(ImpactCheck work,List<Pack> packs,Func<bool> cancelled) {
            if(work==null)return;
            long start=Stopwatch.GetTimestamp();
            var result=new List<ResourceHistory.ImpactTrial>();
            try {
                Func<bool> stop=delegate {
                    return cancelled() || Stopwatch.GetElapsedTime(start).TotalMilliseconds>150;
                };
                foreach(var pack in packs) {
                    if(stop())break;
                    List<string> wanted=null;
                    foreach(var trial in work.Requested) {
                        if(trial.Owner!=pack.Id || !TextureSheet.Allowed(trial.Path) ||
                            !UniqueOwner(packs,pack.Id,trial.Path))continue;
                        if(wanted==null)wanted=new List<string>();
                        wanted.Add(trial.Path);
                    }
                    if(wanted==null)continue;
                    try {
                        if(!UsableFile(pack.File))continue;
                        Dictionary<string,int> charges;
                        using(var file=Open(pack.File))charges=TextureIndex.MatchImpact(file,wanted,stop);
                        foreach(var item in work.Requested) {
                            int size;
                            if(item.Owner==pack.Id && charges.TryGetValue(item.Path,out size) && size==item.KiB)
                                result.Add(item);
                        }
                    } catch(Exception) {work.Partial=true;}
                }
                if(stop())work.Partial=true;
            } catch(Exception) {work.Partial=true;}
            work.CheckUs=(long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if(!cancelled())work.Result=result;
        }

        internal static void Submit(SharedVisualPreloadCoordinator coordinator) {
            if (_index==null || _index.Checks==null || !_waiting || _battles!=1 || _proposed!=null)return;
            var work=_index.Checks;
            var verified=work.Result;
            if(verified==null) { _deferred=coordinator;return; }
            _deferred=null;
            _proposed=verified;
            try {
                foreach(var trial in _proposed) {
                    if(!RunAssets.Reserved(trial.Path) && coordinator.EnqueueSpare(trial.Path,trial.KiB)) {
                        _offered++;
                        trial.Queued=true;
                    }
                }
                GD.Print("[Sts2PerfCompatFix] ImpactPlan found="+work.Requested.Length+" proposed="+_proposed.Count+
                    " workerUs="+work.CheckUs+" partial="+work.Partial);
            } catch(Exception) { }
        }

        // An increase in native references suggests demand from another
        // owner. A draw is unconfirmed. Do not retain the managed wrapper
        // or explicitly adjust any native reference count.
        private static void Usage(long now,bool opening) {
            if (_proposed==null || _closed || _battles!=1 || (!opening && now<_nextSample))return;
            _nextSample=now+Stopwatch.Frequency/8;
            bool pending=false;
            foreach(var trial in _proposed) {
                if (!trial.Queued || trial.Observed>=2)continue;
                if (!SharedVisualPreloadManager.IsRetainedForCurrentGeneration(trial.Path))continue;
                if (opening)_retainedOnEntry++;
                if (trial.Age>=ResourceHistory.MaxAge-1)continue;
                try {
                    var value=ResourceLoader.GetCachedRef(trial.Path) as CompressedTexture2D;
                    if(value==null || !GodotObject.IsInstanceValid(value))continue;
                    trial.Note(value.GetInstanceId(),value.GetReferenceCount(),opening);
                    if(trial.Observed<2)pending=true;
                } catch(Exception) { }
            }
            if(!pending)_nextSample=long.MaxValue;
        }
        private static void Ready() {
            // A slow or cancelled disk lookup is never awaited. The first
            // playable window closes admission even when nothing is ready.
            if (_deferred!=null) {
                _deferred=null;
                GD.Print("[Sts2PerfCompatFix] ImpactPlan skipped=late");
            }
            if (_proposed==null || _battles!=1)return;
            SharedVisualPreloadManager.CloseSpareWindow();
            Usage(Stopwatch.GetTimestamp(),true);
        }
        private static void FinishTrial() {
            if (_proposed==null || _battles!=1 || _closed)return;
            _closed=true;
            int retained=0,renew=0;
            foreach(var t in _proposed) {
                if(t.Queued && SharedVisualPreloadManager.IsRetainedForCurrentGeneration(t.Path))retained++;
                if(t.Renew)renew++;
            }
            GD.Print("[Sts2PerfCompatFix] ImpactTrial proposed="+_proposed.Count+" offered="+_offered+
                " ready="+_retainedOnEntry+" end="+retained+" reuse="+renew);
        }

        internal static bool ImpactEnabled() {
            return System.Environment.GetEnvironmentVariable("STS2_IMPACT_IMAGES")!="0" &&
                System.Environment.GetEnvironmentVariable("STS2_CACHE_DISCOVERY")!="0";
        }
        private static void StartWindow(long now) {
            if (_battles!=1 || _limit==0 || !ImpactEnabled())return;
            _window=new ImpactWindow();
            _window.Open(now,GC.GetTotalPauseDuration().Ticks);
        }
        private static int SaveImpact(ResourceHistory history,Item[] items) {
            int saved=0,left=MaxImpactKiB;
            if(_closed && _proposed!=null)foreach(var t in _proposed) {
                if(t.Renew && !RunAssets.Reserved(t.Path) &&
                    history.RememberImpact(t.Owner,t.Path,t.KiB,t.Age+1)) {
                    left-=t.KiB;
                    if(++saved==MaxImpact)return saved;
                }
            }
            foreach(var item in items) {
                if (item.ImpactKiB==0 || item.ImpactKiB>left || RunAssets.Reserved(item.Path))continue;
                if (history.RememberImpact(item.Owner,item.Path,item.ImpactKiB)) {
                    left-=item.ImpactKiB;
                    if (++saved==MaxImpact)break;
                }
            }
            return saved;
        }
    }
}
