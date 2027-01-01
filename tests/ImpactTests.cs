using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Diagnostics;

namespace Sts2PerfCompatFix.Tests {
    public static partial class Program {
        private static void RunImpactChecks() {
            RunTest("Impact_RespectsPacingAndManagedPauses",ImpactRate);
            RunTest("Impact_BackgroundPackValidationAndCancel",ImpactCheckWorker);
            RunTest("Impact_RespectExistingDeclarationsAndCaps",ImpactPriorities);
            RunTest("Impact_CommonCapsAndResume",ImpactCapsAndResume);
            RunTest("Impact_SameInstanceMultipleObservations",ImpactReferences);
            RunTest("Impact_ExpiryAndBackwardCompatibility",ImpactExpiry);
            RunTest("Impact_NoForeignOrCachedRequests",ImpactForeignWork);
            RunTest("Impact_PackedImageCapsSeparateFromSheets",ImpactCap);
            RunTest("Impact_OneTrialAndProfileRotation",ImpactOnce);
            RunTest("Impact_RejectSuspectHistoryAndAliases",ImpactBadData);
            RunTest("Impact_SpareMemoryDoesNotDisplaceCards",ImpactSpareSlots);
            RunTest("Impact_SmallImagesStayOnRepeatedPath",ImpactSmall);
            RunTest("Impact_ClassAndSizeRecheckedAfterAsyncClaim",ImpactActualSize);
            RunTest("Impact_QueuedOnActualSetupAndDrained",ImpactDrain);
            RunTest("Impact_NewCardOverridesCancelledTrial",ImpactPromote);
        }
        private static void ImpactReferences() {
            var r=new ResourceHistory.ImpactTrial {Path=Lite, Queued=true};
            r.Note(41,3,false);r.Note(41,4,false);
            Assert(!r.Renew,"No signal without an opening count");
            r.Note(41,2,true);r.Note(42,6,false);r.Note(41,2,false);
            Assert(r.Observed==0,"Ignore replacement object or unchanged reference count");
            r.Note(41,3,false); Assert(!r.Renew,"One transient sample");
            r.Note(41,5,false); Assert(r.Renew,"Two samples on the same instance");
            r.Queued=false;Assert(!r.Renew,"Foreign queue entry");
            r.Queued=true;r.Age=ResourceHistory.MaxAge-1;Assert(!r.Renew,"No perpetual renewal");
        }
        private static void ImpactExpiry() {
            var h=BeginHistory(null);
            h.BeginCombat();
            Assert(h.RememberImpact("NewHero",Lite,1536),"Admit once");
            for(int i=0;i<ResourceHistory.MaxAge;i++) {
                var prev=BeginHistory(h.Save());
                var t=prev.Impacts().Single();
                Assert(t.Age==i,"Remember exact age");
                t.Queued=true;t.Note(10,1,true);t.Note(10,3,false);t.Note(10,2,false);
                prev.BeginCombat();
                if(t.Renew)Assert(prev.RememberImpact(t.Owner,t.Path,t.KiB,t.Age+1),"Renew with evidence");
                h=prev;
            }
            Assert(!BeginHistory(h.Save()).Impacts().Any(),"Age cap drops otherwise successful trial");
            Assert(!h.RememberImpact("NewHero",Lite,1536,ResourceHistory.MaxAge),"Reject invalid age");
            var mixed=BeginHistory(null);
            mixed.BeginCombat();mixed.RememberImpact("NewHero",Lite,1536,1);
            mixed.Miss(SheetRoot+"measured.png",250,1660);
            var decoded=BeginHistory(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(mixed.Save()).Replace(",1,1,5,",",1,4,5,")));
            Assert(!decoded.Impacts().Any() && Encoding.UTF8.GetString(decoded.Save()).Contains("measured.png"),"Bad optional row keeps measured trace");
        }
        private static void ImpactForeignWork() {
            var host=new FakeSharedPreloadHost();
            host.Statuses[Lite]=SharedPreloadStatus.InProgress;
            var q=ImpactQueue(host,4);
            q.EnqueueSpare(Lite,2048);q.PumpFrame(false);q.PumpFrame(false);
            Assert(host.RequestedPaths.Count==0 && host.LoadThreadedGetPaths.Count==0,"Never claim a foreign loader");
            q.InvalidateGeneration("switch");
            host.Statuses[Lite]=SharedPreloadStatus.InvalidResource;host.Cached.Add(Lite);
            q.EnqueueSpare(Lite,2048);q.PumpFrame(false);
            Assert(host.RequestedPaths.Count==0&&host.LoadThreadedGetPaths.Count==0,"Never resubmit a cached texture");
        }
        private static void ImpactCapsAndResume() {
            foreach(int fps in new[]{24,30,60,120,144,240}) {
                long t=Stopwatch.Frequency;
                var w=new CacheDiscovery.ImpactWindow();
                w.Open(t,0);
                long step=Stopwatch.Frequency/fps;
                for(int i=0;i<120;i++) Assert(!w.Next(t+=step,0),"Normal frame cap");
                Assert(!w.Next(t+=Stopwatch.Frequency,0),"Resuming after a pause");
                Assert(!w.Next(t+=step,0),"First resumed frame");
                Assert(w.Count==0,"No opportunity on a stable pacing interval");
                for(int i=0;i<8;i++)w.Next(t+=step,0);
                Assert(w.Next(t+=Stopwatch.Frequency/10,0) && w.Count==1,"A real long frame triggers a check");
                Assert(!w.Next(t+=Stopwatch.Frequency,0),"Discard an old partially completed scan");
            }
        }
        private static void ImpactCheckWorker() {
            var root=Path.Combine(Path.GetTempPath(),"smoother-index-"+Guid.NewGuid().ToString("N"));
            var path=Path.Combine(root,"NewHero.pck");
            Directory.CreateDirectory(root);
            try {
                File.WriteAllBytes(path,PackFixture(true,3,2048,false));
                var pack=new CacheDiscovery.Pack { Id="NewHero",File=path };
                var data=new List<CacheDiscovery.Pack> {pack};
                var img=new ResourceHistory.ImpactTrial { Owner="NewHero",Path=SheetRoot+"img.png",KiB=6144 };
                Func<CacheDiscovery.ImpactCheck> work=()=>new CacheDiscovery.ImpactCheck { Requested=new[]{img} };
                var valid=work(); int count=0;
                var job=System.Threading.Tasks.Task.Run(delegate {
                    CacheDiscovery.Validate(valid,data,delegate {
                        if (++count==1)System.Threading.Thread.Sleep(22);
                        return false;
                    });
                });
                Assert(job.Wait(3000) && valid.Result!=null && valid.Result.Single()==img && valid.CheckUs>=12000,
                    "Cold pack lookup may exceed the old main-thread deadline");
                var cancelled=work();
                CacheDiscovery.Validate(cancelled,data,()=>true);
                Assert(cancelled.Result==null,"Do not publish a cancelled run");
                var changed=work();
                File.WriteAllBytes(path,PackFixture(true,3,256,false));
                CacheDiscovery.Validate(changed,data,()=>false);
                Assert(changed.Result.Count==0,"Revalidate dimensions against actual import");
                var invalid=work();
                File.WriteAllBytes(path,new byte[5]);
                CacheDiscovery.Validate(invalid,data,()=>false);
                Assert(invalid.Result.Count==0,"Reject a foreign pack signature");
                File.WriteAllBytes(path,new byte[]{0x47,0x44,0x50,0x43,0x03});
                var shortFile=work();
                CacheDiscovery.Validate(shortFile,data,()=>false);
                Assert(shortFile.Result.Count==0 && shortFile.Partial,"Truncated PCK is contained within this check");
                File.Delete(path);
                var missing=work();
                CacheDiscovery.Validate(missing,data,()=>false);
                Assert(missing.Result.Count==0,"A missing pack cannot authorize a load");
                File.WriteAllBytes(path,PackFixture(true,3,2048,false));
                var second=work();
                data.Add(new CacheDiscovery.Pack {Id="New_Hero",File=path});
                CacheDiscovery.Validate(second,data,()=>false);
                Assert(second.Result.Count==0,"Ambiguous alternate spelling must not authorize a load");
            } finally {
                if(File.Exists(path))File.Delete(path);
                Directory.Delete(root,false);
            }
        }
        private static void ImpactPriorities() {
            var h=BeginHistory(null);h.BeginCombat();
            Assert(h.RememberImpact("NewHero",Lite,2048),"History fixture");
            var replay=BeginHistory(h.Save());
            var scheduled=new HashSet<string>();
            Func<ResourcePlan,CacheDiscovery.ImpactCheck> select=p=>CacheDiscovery.SelectChecks(replay,p,scheduled,p.Select(scheduled));
            Assert(select(new ResourcePlan()).Requested.Single().Path==Lite,"Unclaimed and verified at next stage");
            scheduled.Add(Lite);
            Assert(select(new ResourcePlan())==null,"Original game list first");
            scheduled.Clear();
            var managed=new ResourcePlan();
            managed.Add(Lite,ResourceSource.Declared,99,1024,true);
            Assert(select(managed)==null,"Managed by author");
            var sheet=new ResourcePlan();sheet.OfferSheet(Lite,2048,new SheetStatus("manual"));
            Assert(select(sheet)==null,"Existing sheet first");
            var full=new ResourcePlan();
            full.Add(SheetRoot+"other.png",ResourceSource.Declared,95,ResourcePlan.BudgetKiB,false);
            Assert(select(full)==null,"Combined byte budget");
        }
        private static void ImpactRate() {
            Assert(CacheDiscovery.ImpactWindow.Trigger(44,0,7),"Active frame");
            Assert(!CacheDiscovery.ImpactWindow.Trigger(44,26,6),"GC dominated");
            Assert(!CacheDiscovery.ImpactWindow.Trigger(44,0,33),"Regular 30 FPS");
            Assert(!CacheDiscovery.ImpactWindow.Trigger(400,0,7),"Ignore suspension");
            Assert(!CacheDiscovery.ImpactWindow.Trigger(13,0,5),"Never profile light frames");
        }
        private static void ImpactCap() {
            Assert(TextureIndex.ImpactEstimate(2048,512)==6144 && TextureIndex.Estimate(2048,512)==0,"Keep the public sheet cap");
            Assert(TextureIndex.ImpactEstimate(512,512)==1536 && TextureIndex.ImpactEstimate(256,256)==0,"Small images follow prior evidence");
            Assert(TextureIndex.ImpactEstimate(0,1024)==0 && TextureIndex.ImpactEstimate(1600,1500)==0 &&
                TextureIndex.ImpactEstimate(5000,128)==0 && TextureIndex.ImpactEstimate(128,999999)==0,"Limit malformed and oversized images");
            string path=SheetRoot+"img.png";
            foreach(int version in new[]{2,3})foreach(bool root in new[]{true,false}) {
                using(var pack=new MemoryStream(PackFixture(root,version,2048,false))){
                    var wanted=new List<string> {path};
                    Assert(TextureIndex.MatchImpact(pack,wanted,()=>false)[path]==6144,"Imported texture");
                    pack.Position=0;Assert(TextureIndex.Match(pack,wanted,()=>false).Count==0,"Regular cap unaffected");
                    pack.Position=0;Assert(TextureIndex.MatchImpact(pack,wanted,()=>true).Count==0,"Deadline");
                }
                using(var pack=new MemoryStream(PackFixture(root,version,2048,true)))
                    Assert(TextureIndex.MatchImpact(pack,new List<string>{path},()=>false).Count==0,"Does not belong to the selected pack");
            }
        }
        private static void ImpactOnce() {
            var h=BeginHistory(null);
            Assert(!h.RememberImpact("NewHero",Lite,1200),"No battle");
            h.BeginCombat();
            Assert(h.RememberImpact("NewHero",Lite,5700) && !h.RememberImpact("NewHero",Lite,5700),"Commit only once");
            Assert(h.RememberImpact("NewHero",SheetRoot+"a.png",5400),"Second candidate");
            Assert(!h.RememberImpact("NewHero",SheetRoot+"big.png",3900),"Total memory cap");
            Assert(h.RememberImpact("NewHero",SheetRoot+"b.png",1060) && h.RememberImpact("NewHero",SheetRoot+"c.png",1060),"Four candidates");
            Assert(!h.RememberImpact("NewHero",SheetRoot+"d.png",1060),"Count cap");
            byte[] bytes=h.Save();
            var replay=ResourceHistory.Read(bytes);
            replay.Start(new string('D',64),new ResourcePlan(),p=>true);
            Assert(!replay.Impacts().Any(),"Different character has no trial");
            var plan=new ResourcePlan();
            replay.Start(TestKey(),plan,p=>true);
            Assert(!replay.LateTrials().Any() && replay.Impacts().Count()==4 && plan.Select().Count==0,"Separate and no game cache submission");
            Assert(replay.Impacts().Single(i=>i.Path==Lite).KiB==5700,"Retain cost");
            replay.BeginCombat();
            Assert(!replay.Impacts().Any() && !BeginHistory(replay.Save()).Impacts().Any(),"Consumed once");
        }
        private static void ImpactBadData() {
            var h=BeginHistory(null);
            h.BeginCombat();
            Assert(!h.RememberImpact("NewHero",Lite,1024)&&!h.RememberImpact("NewHero",Lite,6145),"Cost bounds");
            Assert(!h.RememberImpact("Other",Lite,1999)&&!h.RememberImpact("NewHero",SheetRoot+"a.gd",1999),"No script or cross-mod");
            h.BeginCombat();
            Assert(h.RememberLate("NewHero",Lite,2)&&!h.RememberImpact("NewHero",Lite,1600),"Existing small trial has priority");
            string text=Encoding.UTF8.GetString(h.Save());
            foreach(var bad in new[]{"[\"res://NewHero/a.tscn\",1536,0,1,0,5,\"NewHero\"]","[\"res://NewHero/a.png\",7000,0,1,0,5,\"NewHero\"]",
                "[\"res://NewHero/a.png\",1536,0,1,0,5,\"Other\"]","[\"res://NewHero/a.png\",{},0,1,0,5,\"NewHero\"]",
                "[\"res://NewHero/a.png\",1536,0,2,0,5,\"NewHero\"]","[\"res://NewHero/a.png\",1536,1,1,0,5,\"NewHero\"]"}) {
                var next=BeginHistory(Encoding.UTF8.GetBytes(text.Replace("[[","["+bad+",[")));
                Assert(!next.Impacts().Any() && next.LateTrials().Count()==1,"Isolate malformed optional row");
            }
        }
        private static SharedVisualPreloadCoordinator ImpactQueue(FakeSharedPreloadHost host,int capacity) {
            var q=new SharedVisualPreloadCoordinator(host,3,6,32,64,capacity,65536L,3,48,6.0,0.001);
            foreach(string p in new[]{Lite,"res://a.png","res://b.png","res://c.png"})host.Existing.Add(p);
            return q;
        }
        private static void LoadResident(SharedVisualPreloadCoordinator q,FakeSharedPreloadHost h,string path){
            q.PumpFrame(false);
            Assert(h.OutstandingRequests.Contains(path),"Issued request");
            h.Statuses[path]=SharedPreloadStatus.Loaded;q.PumpFrame(false);q.PumpFrame(false);
        }
        private static void ImpactSpareSlots() {
            var h=new FakeSharedPreloadHost();var q=ImpactQueue(h,1);
            q.EnqueueCandidate("res://a.png");LoadResident(q,h,"res://a.png");
            if(q.EnqueueSpare(Lite,2048))LoadResident(q,h,Lite);
            Assert(q.IsRetainedForCurrentGeneration("res://a.png")&&!q.IsRetainedForCurrentGeneration(Lite),"Never evict a portrait");
            h=new FakeSharedPreloadHost();q=ImpactQueue(h,2);
            q.EnqueueCandidate("res://a.png");LoadResident(q,h,"res://a.png");
            Assert(q.EnqueueSpare(Lite,2048),"Use available space");LoadResident(q,h,Lite);
            Assert(q.IsRetainedForCurrentGeneration(Lite),"Retain during battle");
            q.EnqueueCandidate("res://b.png");LoadResident(q,h,"res://b.png");
            Assert(q.IsRetainedForCurrentGeneration("res://a.png")&&q.IsRetainedForCurrentGeneration("res://b.png")&&
                !q.IsRetainedForCurrentGeneration(Lite),"Later cards evict optional trials first");
        }
        private static void ImpactSmall() {
            // Sizes are rounded up in KiB. Each estimate has at most one automatic path.
            for(int n=1;n<6500;n++) {
                bool small=CacheDiscovery.AllowedCharge(n,2048);
                bool large=CacheDiscovery.ImpactSize(n);
                Assert(!(small && large) && ((small||large)==(n<=6144)),"Disjoint and complete size limits");
            }
            Assert(TextureIndex.ImpactEstimate(407,429)==0 && TextureIndex.Estimate(407,429)==1024,
                "An exact 1 MiB image uses the old path");
            Assert(TextureIndex.ImpactEstimate(400,437)==1025,"First eligible larger size");
            var h=BeginHistory(null);h.BeginCombat();
            Assert(!h.RememberImpact("NewHero",Lite,627) && !h.RememberImpact("NewHero",Lite,1024),
                "No short-circuit for a small image after one slow frame");
            Assert(h.RememberImpact("NewHero",Lite,1025),"Larger image trial");
            h.BeginCombat();
            Assert(h.RememberLate("NewHero",SheetRoot+"small.png",2),"Ordinary small trial");
            var raw=Encoding.UTF8.GetString(h.Save());
            Assert(raw.Contains(",1025,"),"Fixture contains a large trial");
            var migrated=BeginHistory(Encoding.UTF8.GetBytes(raw.Replace(",1025,",",627,")));
            Assert(!migrated.Impacts().Any() && migrated.LateTrials().Count()==1,
                "Discard an optional small trial from an earlier prototype in isolation");
        }
        private static void ImpactActualSize() {
            foreach(int received in new[]{0,1024,2047,2048,4096,8192}) {
                var h=new FakeSharedPreloadHost { TrialCharge=received };
                var q=ImpactQueue(h,4);
                Assert(!q.EnqueueSpare(Lite,1024) && !q.EnqueueSpare(Lite,6145),"Reject invalid planned size");
                Assert(q.EnqueueSpare(Lite,2048),"Correct trial");
                LoadResident(q,h,Lite);
                Assert(h.TrialChecks==1 && q.IsRetainedForCurrentGeneration(Lite)==(received==2048),
                    "No retention if path, class or estimated charge changed");
                Assert(h.OutstandingRequests.Count==0 && h.LoadThreadedGetPaths.Count==1,"Settled even after change");
                q.InvalidateGeneration("fresh");
                Assert(q.EnqueueCandidate("res://a.png"),"Ordinary portrait request");
                LoadResident(q,h,"res://a.png");
                Assert(h.TrialChecks==1 && q.IsRetainedForCurrentGeneration("res://a.png"),"No new checks on normal portraits");
            }
        }
        private static void ImpactDrain() {
            var h=new FakeSharedPreloadHost();var q=ImpactQueue(h,3);
            Assert(q.EnqueueSpare(Lite,2048)&&!q.EnqueueSpare(Lite,2048),"One submission per resource");
            q.CloseSpareWindow();q.PumpFrame(false);
            Assert(h.RequestedPaths.Count==0,"No submissions after first playable frame");
            q.InvalidateGeneration("new combat");
            Assert(q.EnqueueSpare(Lite,2048),"New generation");
            q.PumpFrame(false);
            Assert(h.OutstandingRequests.Contains(Lite)&&!h.LoadThreadedGetPaths.Contains(Lite),"No synchronous wait");
            q.InvalidateGeneration("early return");
            h.Statuses[Lite]=SharedPreloadStatus.Loaded;
            for(int i=0;i<5;i++)q.PumpFrame(false);
            Assert(h.LoadThreadedGetPaths.Count==1&&h.OutstandingRequests.Count==0&&!q.IsRetainedForCurrentGeneration(Lite),"Drain old ticket exactly once");
        }
        private static void ImpactPromote() {
            var h=new FakeSharedPreloadHost();var q=ImpactQueue(h,3);
            Assert(q.EnqueueSpare(Lite,2048),"Trial");
            q.EnqueueCandidate(Lite);
            q.CloseSpareWindow();q.PumpFrame(false);
            Assert(h.RequestedPaths.SequenceEqual(new[]{Lite}),"Prioritize real demand without double request");
        }
    }
}
