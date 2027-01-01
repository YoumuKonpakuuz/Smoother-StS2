using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

namespace Sts2PerfCompatFix.Tests {
    public static partial class Program {
        private const string SheetRoot="res://NewHero/";

        private static void RunNextTests() {
            RunTest("ResourceHistory_DiscoveryBudget",TestDiscoveryBudget);
            RunTest("Sheet_UniqueTotalAndOverflow",TestUniqueJoins);
            RunTest("ResourceHistory_SubmittedFeedback",TestSubmittedFeedback);
            RunTest("ResourceHistory_LateMissHasPriority",TestLateMiss);
            RunTest("ResourceHistory_TagBoundsAndPriority",TestEvidenceTags);
            RunTest("Sheet_ActualOutcomesOnce",TestSheetOutcomes);
            RunTest("ResourceHistory_DeferralLimits",TestDeferralBoundaries);
            RunTest("Hints_ManagedStageWithEvidence",TestStageOwnershipPositive);
            RunTest("Sheet_UnselectedIsNotJoined",TestSheetRejectedJoin);
            RunTest("Hints_ExplicitBudgetUnaffectedByLearning",TestDeclarationQuota);
            RunTest("ResourceHistory_UnsubmittedGetsOneDeferral",TestTrialBudget);
            RunTest("Hints_StageOwnershipNeedsEvidence",TestStageOwnerProof);
            RunTest("Sheet_TextRoleAndPaths",TestSheetText);
            RunTest("Sheet_StrictAdditiveSemantics",TestSheetOwnership);
            RunTest("Sheet_MetadataAndCorruptPacks",TestTextureCatalog);
            RunTest("RunAssets_PreserveSequenceAndOriginalExceptions",TestLazyPlan);
            RunTest("RunAssets_JoinWithoutTakingOwnership",TestJoinedPlan);
            RunTest("ResourceHistory_RepeatTrialAndCost",TestTrialAging);
            RunTest("Residency_BattleBoundaryAndPressure",TestResidency);
            RunTest("Residency_StaleWrapperAndReuse",TestReplacement);
            RunTest("JIT_DormantDependenciesAndRecency",TestCurrentJobs);
            RunTest("JIT_DistinctClosedHandlesAcrossWorkers",TestClaims);
        }

        private static void TestSheetText() {
            var r=new SheetStatus("NewHero");
            var paths=TextureSheet.Parse(Encoding.UTF8.GetBytes("\uFEFF# 提示\r\n图标\\火花.png\r\nres://NewHero/图标/火花.png\nart/b.webp"),
                SheetRoot,"ONE",true,r);
            Assert(paths.SequenceEqual(new[]{SheetRoot+"图标/火花.png",SheetRoot+"art/b.webp"}) &&
                r.Active && r.Duplicate==1 && r.Invalid==0,"BOM, comments, unicode, relative paths and deduplication");
            var selected=new SheetStatus("NewHero");
            Assert(TextureSheet.Parse(Encoding.UTF8.GetBytes("@silent\nres://a/ok.jpg"),SheetRoot,"SILENT",false,selected).Count==1 &&
                selected.Active,"Explicit skin selector works independently of the defining assembly");
            var wrong=new SheetStatus("NewHero");
            Assert(TextureSheet.Parse(Encoding.UTF8.GetBytes("@SILENT\nart/b.webp"),SheetRoot,"OTHER",true,wrong).Count==0 &&
                !wrong.Active,"Inactive hero");
            Assert(TextureSheet.Parse(Encoding.UTF8.GetBytes("a.png"),SheetRoot,"ONE",false,wrong).Count==0,
                "A pack that does not define the hero must specify a role");
            foreach (string invalid in new[]{"a.png\n@SILENT","@ONE\n@TWO\na.png","@*\na.png","C:\\Temp\\file.png",
                    "art/a.gd","res://dir/a.tscn","res://dir/code.dll","res://dir/pack.pck","res://.godot/a.png","art/../a.png",
                    "user://foo.png","/a.png","https://example.invalid/test.png","{\"handlesStages\":true}","a\u0000.png",
                    new string('a',4097)}) {
                var bad=new SheetStatus("NewHero");
                Assert(TextureSheet.Parse(Encoding.UTF8.GetBytes(invalid),SheetRoot,"ONE",true,bad).Count==0 &&
                    bad.Invalid>0,"Invalid sidecar must be inert");
            }
            var limit=new SheetStatus("NewHero");
            var lines=string.Join("\n",Enumerable.Range(0,10).Select(i=>"a"+i+".png"));
            Assert(TextureSheet.Parse(Encoding.UTF8.GetBytes(lines),SheetRoot,"ONE",true,limit).Count==8 &&
                limit.Invalid==2,"Bounded, no queue flooding");
            Assert(TextureSheet.Parse(new byte[]{255,254,255,255},SheetRoot,"ONE",true,limit).Count==0,"Reject invalid UTF-8");
        }

        private static void TestSheetOwnership() {
            var p=new ResourcePlan();
            var r=new SheetStatus("NewHero");
            string a=SheetRoot+"self.png", b=SheetRoot+"auto.png";
            p.Add(a,ResourceSource.Declared,20,64,true);
            p.Add(b,ResourceSource.Learned,80,256,false);
            for (int i=0;i<95;i++) p.Add(SheetRoot+i+".tscn",ResourceSource.LegacyStage,40,1,false);
            p.OfferSheet(a,64,r);
            p.OfferSheet(b,64,r);
            p.OfferSheet(SheetRoot+"f.png",64,r);
            var chosen=p.Select();
            chosen.Single(t=>t.Path==b).Result=PrepareResult.Submitted;
            p.FinishSheets(null);
            Assert(chosen.Count==96 && chosen.All(x=>x.Source!=ResourceSource.Sheet) && p.IsManaged(a) &&
                !p.ReplacesStages && r.Joined==1 && r.Managed==1 && r.Budget==1,"Text cannot override or consume the existing budget");
            var n=new ResourcePlan();
            var q=new SheetStatus("NewHero");
            for(int i=0;i<16;i++) n.OfferSheet(SheetRoot+i+".png",2048,q);
            var subset=n.Select();
            Assert(subset.Count==4 && subset.Sum(x=>x.KiB)==8192,"Sheet byte limit");
            n.ClaimShort(a);n.Claim(b);
            n.EndFirstCombat();n.EndFirstCombat();
            Assert(!n.Reserved(a) && n.Reserved(b),"Release only short ownership");
        }

        private static byte[] PackFixture(bool withRoot, int format, int w, bool foreign) {
            const string remap="[remap]\ntype=\"CompressedTexture2D\"\npath=\"res://.godot/imported/example.ctex\"\n";
            byte[] meta=Encoding.UTF8.GetBytes(remap);
            var stream=new MemoryStream();
            using(var writer=new BinaryWriter(stream,Encoding.UTF8,true)) {
                writer.Write(0x43504447u);
                writer.Write(format);
                writer.Write(4);writer.Write(5);writer.Write(0);
                writer.Write(2);writer.Write(512L);
                if (format==3) writer.Write(104L);
                writer.Write(new byte[64]);
                writer.Write(2);
                int i=0;
                foreach (string name in new[]{(foreign?"Other":"NewHero")+"/img.png.import",".godot/imported/example.ctex"}) {
                    byte[] key=Encoding.UTF8.GetBytes((withRoot?"res://":"")+name);
                    writer.Write(key.Length);writer.Write(key);
                    writer.Write(i==0?0L:meta.Length);
                    writer.Write(i==0?(long)meta.Length:16L);
                    writer.Write(new byte[20]);
                    i++;
                }
                stream.Position=512;
                writer.Write(meta);writer.Write(0x32545347u);writer.Write(1);writer.Write(w);writer.Write(512);
            }
            return stream.ToArray();
        }

        private static void TestTextureCatalog() {
            var wanted=new List<string>{SheetRoot+"img.png","res://not/in-this-pack.webp"};
            foreach (var v in new[]{2,3}) foreach(bool withRoot in new[]{false,true}) {
                using(var stream=new MemoryStream(PackFixture(withRoot,v,256,false))) {
                    var found=TextureIndex.Match(stream,wanted,delegate{return false;});
                    Assert(found.Count==1 && found[wanted[0]]==768,"Use import remap and CTEX dimensions from this pack");
                }
            }
            foreach(byte[] invalid in new[]{PackFixture(true,3,100,true),PackFixture(true,3,2048,false),
                    PackFixture(true,3,-5,false),PackFixture(true,1,32,false)}) {
                using(var stream=new MemoryStream(invalid))
                    Assert(TextureIndex.Match(stream,wanted,delegate{return false;}).Count==0,"Cross-mod, oversized or unsupported");
            }
            var bad=PackFixture(true,3,256,false);
            bad[20]=1;
            using(var stream=new MemoryStream(bad)) Assert(TextureIndex.Match(stream,wanted,delegate{return false;}).Count==0,"Encrypted directory");
            bad=PackFixture(true,3,256,false);bad[108]=255;bad[109]=255;
            using(var stream=new MemoryStream(bad)) Assert(TextureIndex.Match(stream,wanted,delegate{return false;}).Count==0,"Oversized path");
            using(var stream=new MemoryStream(PackFixture(true,3,256,false)))
                Assert(TextureIndex.Match(stream,wanted,delegate{return true;}).Count==0,"Time budget exhausted");
        }

        private static IEnumerable<string> OriginalAssets(Action onStart,bool fail) {
            onStart();yield return "a";yield return "a";yield return "b";
            if (fail) throw new InvalidOperationException("original");
        }
        private static void TestLazyPlan() {
            int starts=0,plans=0;
            Func<HashSet<string>,List<string>> plan=delegate(HashSet<string> seen){
                plans++;
                Assert(seen.SetEquals(new[]{"a","b"}),"Actual planned resources passed to planner");
                return new List<string>{"b","c","c"};
            };
            var stream=RunAssets.AppendOnce(OriginalAssets(delegate{starts++;},false),plan);
            Assert(starts==0 && plans==0,"No eager base enumeration");
            Assert(stream.SequenceEqual(new[]{"a","a","b","c"}) && starts==1 && plans==1,"Keep original duplicates and order");
            Assert(stream.SequenceEqual(new[]{"a","a","b","c"}) && starts==2 && plans==1,"No repeated optional work");
            bool thrown=false;
            try { RunAssets.AppendOnce(OriginalAssets(delegate{},true),plan).ToArray(); }
            catch (InvalidOperationException e) { thrown=e.Message=="original"; }
            Assert(thrown && plans==1,"An original error must propagate without launching optional work");
        }
        private static void TestJoinedPlan() {
            var p=new ResourcePlan();
            var r=new SheetStatus("NewHero");
            var seen=new HashSet<string>(StringComparer.Ordinal);
            string a=SheetRoot+"planned.png";
            p.OfferSheet(a,20,r);seen.Add(a);
            for (int i=0;i<10;i++) {
                var path=SheetRoot+i+".png";
                if (i<2) seen.Add(path);
                p.Add(path,ResourceSource.Learned,60,100,false);
            }
            var items=p.Select(seen);
            p.FinishSheets(seen);
            Assert(items.Count==8 && items.All(x=>!seen.Contains(x.Path)) && r.Joined==1 && p.Joined==3,
                "Already scheduled work leaves space for other high-value requests");
        }

        private static ResourceHistory TrialQueue(string key) {
            var h=new ResourceHistory();
            h.Start(key,new ResourcePlan(),delegate{return true;});
            h.BeginCombat();
            for(int i=0;i<8;i++)h.Miss(SheetRoot+"p"+i+".png",96,4000);
            h.Miss(SheetRoot+"z.png",96,800);
            return ResourceHistory.Read(h.Save());
        }

        private static void TestSheetRejectedJoin() {
            var plan=new ResourcePlan();
            var h=TrialQueue(new string('A',64));
            h.Start(new string('A',64),plan,delegate{return true;});
            var report=new SheetStatus("NewHero");
            plan.OfferSheet(SheetRoot+"z.png",96,report);
            var selected=plan.Select();
            Assert(selected.Count==8 && selected.All(x=>x.Path!=SheetRoot+"z.png"),"Synthetic cap reached");
            plan.FinishSheets(null);
            Assert(report.Joined==0 && report.Budget==1,"A rejected proposal is not coverage");
        }

        private static void TestDeclarationQuota() {
            var key=new string('A',64);
            foreach(bool authorFirst in new[]{true,false}) {
                var p=new ResourcePlan();
                var history=TrialQueue(key);
                string path=SheetRoot+"z.png";
                if(authorFirst)p.Add(path,ResourceSource.Declared,50,512,false);
                history.Start(key,p,delegate{return true;});
                if(!authorFirst)p.Add(path,ResourceSource.Declared,50,512,false);
                var picked=p.Select();
                Assert(picked.Count==9 && picked.Count(i=>i.Source==ResourceSource.Learned)==8 &&
                    picked.Single(x=>x.Path==path).Observed && picked.Single(x=>x.Path==path).Priority==50,
                    "Evidence changes the load route, not the author quota");
            }
        }

        private static void TestTrialBudget() {
            string key=new string('A',64),target=SheetRoot+"z.png";
            var h=TrialQueue(key);var a=new ResourcePlan();
            h.Start(key,a,delegate{return true;});
            Assert(a.Select().Count==8,"Reached the learned path limit");
            h.BeginCombat();
            var retry=ResourceHistory.Read(h.Save());var b=new ResourcePlan();
            retry.Start(key,b,delegate{return true;});
            Assert(b.Select().Count==1 && b.Select()[0].Path==target,"One missed trial rolls to the next eligible run");
            retry.BeginCombat();
            var expired=ResourceHistory.Read(retry.Save());var c=new ResourcePlan();
            expired.Start(key,c,delegate{return true;});
            Assert(c.Select().Count==0,"No perpetual lookahead");
        }

        private static void TestStageOwnerProof() {
            const string start="{\"version\":1,\"handlesStages\":true,\"resources\":[";
            foreach(string row in new[]{"{\"path\":\"res://NewHero/stale.tscn\",\"managed\":true}",
                "{\"path\":\"res://NewHero/stale.png\",\"managed\":true}","\"res://NewHero/valid.png\""}) {
                var p=new ResourcePlan();
                ResourceHints.Parse(p,SheetRoot,"DEMO",true,Encoding.UTF8.GetBytes(start+row+"]}"),
                    delegate(string path){return path.EndsWith("valid.png");},delegate{return false;});
                Assert(!p.ReplacesStages,"Missing or unrelated assets cannot turn off legacy stages");
            }
        }

        private static void TestSheetOutcomes() {
            var p=new ResourcePlan();
            var first=new SheetStatus("Early");var other=new SheetStatus("Later");
            string s=SheetRoot+"shared.png", blocked=SheetRoot+"blocked.png";
            p.OfferSheet(s,320,first);p.OfferSheet(s,512,other);
            p.OfferSheet(blocked,64,first);
            p.Add(blocked,ResourceSource.Declared,50,512,true);
            var types=new[]{PrepareResult.Busy,PrepareResult.Cached,PrepareResult.Failed,
                PrepareResult.Held,PrepareResult.Submitted,PrepareResult.Budget};
            foreach (PrepareResult state in types) {
                string path=SheetRoot+state+".png";
                p.Add(path,ResourceSource.Declared,50,512,false);
                p.OfferSheet(path,64,first);
            }
            var selected=p.Select();
            var item=selected.Single(x=>x.Path==s);
            Assert(item.KiB==512 && selected.Count==7 && first.Joined==0,"Bound aliases, no speculative receipts");
            item.Result=PrepareResult.Held;
            foreach (var state in types) selected.Single(x=>x.Path==SheetRoot+state+".png").Result=state;
            p.FinishSheets(null);p.FinishSheets(null);
            Assert(first.Valid==8 && first.Held==1 && first.Joined==2 && first.Managed==1 &&
                first.Busy==1 && first.Cached==1 && first.Failed==1 && first.Budget==1 &&
                other.Valid==1 && other.Held==0 && other.Joined==1 && other.Budget==0,
                "Exactly one final outcome per hint, including shared owners");
        }

        private static void TestDeferralBoundaries() {
            string key=new string('B',64), a=SheetRoot+"z.png";
            foreach (var state in new[]{PrepareResult.Busy,PrepareResult.Cached,PrepareResult.Failed,
                PrepareResult.Submitted,PrepareResult.Budget}) {
                var h=TrialQueue(key);var plan=new ResourcePlan();
                h.Start(key,plan,s=>s!=SheetRoot+"p1.png");
                plan.Select().Single(x=>x.Path==a).Result=state;
                h.BeginCombat();
                Assert(h.Deferred==(state==PrepareResult.Budget ? 1:0),"Defer only budget, not a busy or handled request");
                var loaded=ResourceHistory.Read(h.Save());var second=new ResourcePlan();
                loaded.Start(key,second,delegate{return true;});
                var next=second.Select();
                Assert(next.Count==(state==PrepareResult.Budget ? 1:0),"Carry bit only on eligible trials");
                if(next.Count==1)next[0].Result=PrepareResult.Budget;
                loaded.BeginCombat();
                var expired=ResourceHistory.Read(loaded.Save());var third=new ResourcePlan();
                expired.Start(key,third,delegate{return true;});
                Assert(third.Select().Count==0,"Budget starvation cannot extend a trial forever");
            }
            foreach (string reason in new[]{"gone","managed","already"}) {
                var h=TrialQueue(key);var p=new ResourcePlan();
                if(reason=="managed")p.Add(a,ResourceSource.Declared,50,512,true);
                h.Start(key,p,path=>reason!="gone" || path!=a);
                p.Select(reason=="already"?new HashSet<string>{a}:null);
                h.BeginCombat();
                Assert(h.Deferred==0,"No carry for "+reason);
            }
            var capped=TrialQueue(key);var crowd=new ResourcePlan();
            for(int i=0;i<12;i++)crowd.Add(SheetRoot+"stage"+i+".tscn",ResourceSource.Declared,99,2048,false);
            capped.Start(key,crowd,delegate{return true;});
            Assert(crowd.Select().Count==12,"Total bytes still bounded");
            capped.BeginCombat();
            Assert(capped.Deferred==9,"All skipped one-off requests are identifiable at byte limit");
            var old=ResourceHistory.Read(Encoding.UTF8.GetBytes("{\""+key+"\":["+
                "[\""+a+"\",128,900,1,1], [\""+SheetRoot+"invalid.png\",100,900,1,0,true]]}"));
            var after=new ResourcePlan();old.Start(key,after,delegate{return true;});
            Assert(after.Select().Count==0,"Old spent trials and invalid carry data stay inactive");
        }

        private static void TestStageOwnershipPositive() {
            const string json="{\"version\":1,\"handlesStages\":true,\"resources\":[{\"path\":\"res://NewHero/stage.tscn\",\"managed\":true}]}";
            var p=new ResourcePlan();
            int calls=0;
            ResourceHints.Parse(p,SheetRoot,"DEMO",true,Encoding.UTF8.GetBytes(json),
                delegate(string path){ calls++;return path==SheetRoot+"stage.tscn"; },delegate{return false;});
            Assert(p.ReplacesStages && calls==1 && p.IsManaged(SheetRoot+"stage.tscn") && p.Count==0,
                "An owner can still manage its own real scene without Smoother loading it");
            var skin=new ResourcePlan();
            ResourceHints.Parse(skin,SheetRoot,"DEMO",false,Encoding.UTF8.GetBytes(json),
                delegate{throw new Exception("must not probe a skin");},delegate{return false;});
            Assert(!skin.ReplacesStages && skin.Rejected==0,"No stage authority on a skin");
        }

        private static void TestDiscoveryBudget() {
            string key=new string('D',64);
            string first=SheetRoot+"p0.png", second=SheetRoot+"p1.png";
            foreach(bool late in new[]{false,true}) {
                var h=TrialQueue(key);
                var plan=new ResourcePlan();
                plan.Add(first,ResourceSource.Declared,50,128,true);
                if(!late)for(int i=1;i<256;i++)
                    Assert(plan.Add(SheetRoot+"f"+i+".png",ResourceSource.Declared,50,128,true),"Fill candidates");
                var originals=new HashSet<string>{second};
                int probes=0;
                h.Start(key,plan,delegate{probes++;return true;},delegate{return late;},originals);
                plan.Select(originals);h.BeginCombat();
                Assert(h.Deferred==7 && (!late || probes==0),"Only eligible budget losses roll over");
                var loaded=ResourceHistory.Read(h.Save());var next=new ResourcePlan();
                loaded.Start(key,next,delegate{return true;});
                var chosen=next.Select();
                Assert(chosen.Count==7 && chosen.All(t=>t.Path!=first && t.Path!=second),
                    "Do not extend self-managed or already planned paths");
                loaded.BeginCombat();
                var third=new ResourcePlan();
                loaded.Start(key,third,delegate{return true;});
                Assert(third.Select().Count==0,"Discovery gate cannot pin a one-off permanently");
            }
        }
        private static void TestUniqueJoins() {
            var p=new ResourcePlan();string path=SheetRoot+"shared.png",queued=SheetRoot+"extra.png";
            p.Add(path,ResourceSource.Declared,90,64,false);
            var left=new SheetStatus("Left");var right=new SheetStatus("Right");
            p.OfferSheet(path,64,left);p.OfferSheet(path,64,right);
            for(int i=0;i<32;i++)p.OfferSheet(SheetRoot+i+".png",64,new SheetStatus("Other"));
            p.OfferSheet(queued,64,left);p.OfferSheet(SheetRoot+"over.png",64,right);
            var planned=new HashSet<string>{queued};
            p.Select(planned).Single(t=>t.Path==path).Result=PrepareResult.Held;
            p.FinishSheets(planned);
            Assert(p.Joined==2 && left.Joined==2 && left.Budget==0 && right.Joined==1 && right.Budget==1,
                "Receipts are per claimant and the plan counts each covered path once");
        }

        private static void TestSubmittedFeedback() {
            var key=new string('A',64);
            var h=TrialQueue(key);
            string path=SheetRoot+"p0.png";
            var p=new ResourcePlan();
            p.Add(path,ResourceSource.Declared,70,96,false);
            h.Start(key,p,delegate{return true;});
            var selected=p.Select();
            Assert(selected.Count==9 && selected.Single(x=>x.Path==path).Observed,"Authored trial joins the run queue");
            foreach (var i in selected) i.Result=i.Path.EndsWith("p3.png") ? PrepareResult.Busy : PrepareResult.Submitted;
            h.ReturnedAsset(path);
            Assert(h.Returned==0,"No demand before the first combat");
            h.BeginCombat();
            h.ReturnedAsset(path);
            h.ReturnedAsset(path);
            h.ReturnedAsset(null);
            h.ReturnedAsset(SheetRoot+"p3.png");
            h.ReturnedAsset("res://Elsewhere/art.png");
            h.BeginCombat();
            h.ReturnedAsset(path);
            Assert(h.Returned==1 && h.Pending==7 && h.MissedAfterSubmit==0,"Count a submitted path once, even across battles");
            var next=ResourceHistory.Read(h.Save());var q=new ResourcePlan();
            next.Start(key,q,delegate{return true;});
            var trial=q.Select().Single();
            Assert(trial.Path==path,"Only confirmed demand earns one extra run");
            trial.Result=PrepareResult.Submitted;
            next.BeginCombat();next.ReturnedAsset(path);
            next.Start(key,new ResourcePlan(),delegate{throw new Exception("No perpetual demand bonus");});
            Assert(next.Pending==0 && next.Returned==0 && next.MissedAfterSubmit==0,"No carry across run boundaries");
        }

        private static void TestLateMiss() {
            string key=new string('B',64);
            var h=TrialQueue(key);var p=new ResourcePlan();
            h.Start(key,p,delegate{return true;});
            var selected=p.Select();foreach(var i in selected)i.Result=PrepareResult.Submitted;
            h.BeginCombat();
            string early=selected[0].Path, late=selected[1].Path;
            h.ReturnedAsset(early);
            h.Miss(late,96,2400);h.ReturnedAsset(late);
            h.BeginCombat();h.Miss(early,96,3000);h.Miss(early,96,2600);
            Assert(h.Returned==0 && h.Pending==6 && h.MissedAfterSubmit==2 && h.Samples==3,
                "A later synchronous miss overrides a prior return and a missed getter cannot claim success");
            var next=ResourceHistory.Read(h.Save());var q=new ResourcePlan();
            next.Start(key,q,delegate{return true;});
            var selectedNext=q.Select();
            Assert(selectedNext.Count==3 && selectedNext.Count(x=>x.Path==early || x.Path==late)==2,
                "Real misses and the deferred path survive, unobserved one-offs retire");
        }

        private static void TestEvidenceTags() {
            string key=new string('B',64);
            var rows=new[]{"a.png\",96,900,2,1,2","b.png\",96,900,2,1","c.png\",96,900,2,0,3",
                "d.png\",96,900,1,0,2","e.png\",96,900,1,1,3","f.png\",96,900,2,1,1",
                "g.png\",96,900,2,1,9","h.png\",96,900,1,1,true"};
            var bytes=Encoding.UTF8.GetBytes("{\""+key+"\":["+
                string.Join(",",rows.Select(r=>"[\""+SheetRoot+r+"]"))+"]}");
            var h=ResourceHistory.Read(bytes);
            var p=new ResourcePlan();h.Start(key,p,delegate{return true;});
            Assert(p.Select().Select(x=>x.Path).SequenceEqual(new[]{SheetRoot+"a.png",SheetRoot+"b.png",SheetRoot+"c.png"}),
                "Rank demand over neutral over late miss and skip incompatible tags without losing old rows");
            h.ForgetPlan();
            h.BeginCombat();
            Assert(h.Pending==0,"An abandoned plan cannot claim submission");
        }

        private static void TestTrialAging() {
            var h=new ResourceHistory();
            var key=new string('A',64);
            h.Start(key,new ResourcePlan(),delegate{return true;});h.BeginCombat();
            h.Miss(SheetRoot+"once.png",200,1000);
            h.Miss(SheetRoot+"small.png",100,500);
            h.Miss(SheetRoot+"large.png",4096,500);
            h.BeginCombat();h.Miss(SheetRoot+"large.png",4096,500);h.Miss(SheetRoot+"small.png",100,500);
            var first=new ResourcePlan();
            h.Start(key,first,delegate{return true;});
            var ordered=first.Select();
            Assert(ordered.Count==3 && ordered.FindIndex(e=>e.Path.Contains("small")) < ordered.FindIndex(e=>e.Path.Contains("large")),
                "For equivalent stalls, use the cheaper candidate first");
            h.BeginCombat();
            var second=new ResourcePlan();
            h.Start(key,second,delegate{return true;});
            Assert(second.Count==2 && second.Select().All(e=>!e.Path.Contains("once")),"One outlier gets one trial");
        }
        private static void TestResidency() {
            var ledger=new TextureResidency();
            var releases=new List<int>();
            ledger.Begin();
            for(int i=0;i<32;i++) Assert(ledger.Observe("a"+i,(ulong)i+1,128,128)==i,"Slot assignment");
            Assert(ledger.Observe("full",45,128,128)<0 && ledger.Count==32,"No mid-fight eviction");
            ledger.End(releases.Add);
            ledger.Begin();
            ledger.Observe("a0",1,128,128);
            ledger.End(releases.Add);
            Assert(releases.Count==0,"No early drop of the last fight's resources");
            ledger.Begin();
            ledger.End(releases.Add);
            Assert(releases.Count==4 && !releases.Contains(0) && ledger.Bytes==28*128*128*6,"Bounded cold eviction favours reuse");
            ledger.Begin();
            int slot=ledger.Observe("replacement",53,128,128);
            Assert(releases.Contains(slot) && ledger.Count==29 && ledger.Evicted==4,"Recycle released slots");
        }
        private static void TestReplacement() {
            var ledger=new TextureResidency();
            ledger.Begin();
            int first=ledger.Observe("icon",41,100,100);
            Assert(ledger.Observe("icon",41,100,100)==-1 && ledger.Reused==1,"No double ownership");
            Assert(ledger.Observe("icon",42,100,100)==-1 && ledger.Count==1,"Leave replacement alone mid-fight");
            int cleared=-1;
            ledger.End(delegate(int slot){cleared=slot;});
            Assert(cleared==first && ledger.Count==0 && ledger.Bytes==0,"Stale native reference released at boundary");
            ledger.Begin();
            Assert(ledger.Observe("icon",42,100,100)==first,"Replaced wrapper eligible again");
        }
        private static void TestCurrentJobs() {
            var map=new AdaptiveMap(new[]{typeof(object).Module},null);
            string a=map.Encode(typeof(List<int>).GetMethod("Clear"));
            string b=map.Encode(typeof(List<long>).GetMethod("Clear"));
            string c=map.Encode(typeof(string).GetMethod("Trim",Type.EmptyTypes));
            int target=a.IndexOf('[')+1;
            string missing=a.Substring(0,target)+new string('0',32)+a.Substring(target+32);
            Assert(map.ModulesPresent(a) && !map.ModulesPresent(missing),"Check generic components as well as owner");
            string[] old={a,missing,b,c};
            Assert(map.ForSession(new[]{a,missing,a,b}).SequenceEqual(new[]{a,b}),"Only unique active jobs");
            var current=AdaptiveCapture.Prioritize(map,old,new List<string>{c,c,b});
            Assert(current.SequenceEqual(new[]{c,b,a,missing}),"Recent main-thread misses take precedence without erasing disabled mods");
            Assert(ReferenceEquals(current,AdaptiveCapture.Prioritize(map,current,new List<string>{c,b})),
                "No write needed for unchanged history");
        }
        private static void TestClaims() {
            var jobs=new CompileClaims(16);
            var a=typeof(List<string>).GetMethod("Clear");
            var b=typeof(List<object>).GetMethod("Clear");
            int taken=0;
            Thread[] workers=new Thread[4];
            for (int i=0;i<workers.Length;i++) {
                workers[i]=new Thread(delegate(){for(int n=0;n<100;n++) if(jobs.Claim(a))Interlocked.Increment(ref taken);});
                workers[i].IsBackground=true;
                workers[i].Start();
            }
            foreach (var worker in workers) Assert(worker.Join(3000),"Claim worker stopped");
            Assert(taken==1,"Only one worker may claim the same method");
            Assert(jobs.Claim(b),"Do not merge different closed declaring types even if handles are shared");
            var open=typeof(Enumerable).GetMethod("Empty");
            Assert(jobs.Claim(open.MakeGenericMethod(typeof(string))) && jobs.Claim(open.MakeGenericMethod(typeof(object))) &&
                !jobs.Claim(open.MakeGenericMethod(typeof(string))),"Generic method arguments matter");
            jobs.Retry(a);
            Assert(jobs.Claim(a),"A failed preparation can be retried");
        }
    }
}
