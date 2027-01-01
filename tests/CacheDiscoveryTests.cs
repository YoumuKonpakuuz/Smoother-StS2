using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Sts2PerfCompatFix.Tests {
    public static partial class Program {
        private static void RunDiscoveryTests() {
            RunTest("Discovery_ValidatedRootAndAlias",TestDiscoveryPath);
            RunTest("Discovery_LimitedReaderAndOrder",TestDiscoveryIndex);
            RunTest("Discovery_TwoDifferentFightsOnly",TestDiscoveryWitness);
            RunTest("Discovery_DiagnosticSharesAndCoverage",TestPriorityShare);
            RunTest("Discovery_StandaloneSkinsAndAmbiguousPacks",TestDiscoverySkin);
            RunTest("Discovery_OneTrialAndNoAssetCacheInjection",TestDiscoveryOnce);
            RunTest("Discovery_SecondBattleCanRenewOnce",TestSecondLoad);
            RunTest("Discovery_NoSelfRenewalOrCrossOwner",TestRenewalProof);
            RunTest("Discovery_FreshHintsKeepPriority",TestFreshFirst);
            RunTest("Discovery_PrecedenceAndTinyBudget",TestDiscoveryQuota);
            RunTest("Discovery_SalvageLegacyAndRejectForgedHints",TestDiscoveryFormat);
            RunTest("Discovery_CompactEvidenceNoDurations",TestDiscoveryReport);
        }
        private const string Lite="res://new_hero/art/ink.png";
        private static string TestKey() { return new string('C',64); }
        private static void TestDiscoveryPath() {
            foreach(var s in new[]{Lite,"res://NewHero/fx/a.tres","res://NewHero/scenes/file.tscn","res://new-hero/art/x.webp"})
                Assert(CacheDiscovery.Owned("NewHero",s),"In-scope "+s);
            foreach(var s in new[]{null,"","res://Other/art/a.png","res://NewHero/../a.png","C:/folder/a.png",
                "user://NewHero/extra.png","res://NewHero/a.cs","res://NewHero/a.gd","res://.godot/a.png",
                "res://NewHero/.//a.png","res://NewHero/a?.tres","res://NewHero/\na.tres","res://NewHero/f<>.tscn",
                "res://NewHero/abc.tres#x","res://NewHero/f\".png","res://NewHero/x.png.import"})
                Assert(!CacheDiscovery.Owned("NewHero",s),"Outside scope "+s);
            Assert(!CacheDiscovery.Owned("../NewHero",Lite) && !CacheDiscovery.Owned(null,Lite),"Invalid manifest ID");
        }
        private static void TestDiscoveryIndex() {
            foreach(var v in new[]{2,3})foreach(bool root in new[]{true,false}) {
                var source=PackFixture(root,v,128,false);
                using (var s=new MemoryStream(source)){
                    Assert(CacheDiscovery.ListPack(s,"NewHero",()=>false).Contains(SheetRoot+"img.png"),"Recognize pack");
                    s.Position=0;
                    Assert(CacheDiscovery.ListPack(s,"Unrelated",()=>false).Count==0,"Not claimed by other pack");
                    s.Position=0;
                    Assert(CacheDiscovery.ListPack(s,"NewHero",()=>true).Count==0,"Expired");
                }
            }
            var a=new CacheDiscovery.Pack {Id="A",Rank=1};
            var b=new CacheDiscovery.Pack {Id="B",Rank=1};
            var c=new CacheDiscovery.Pack {Id="C",Rank=0};
            var data=new List<KeyValuePair<CacheDiscovery.Pack,List<string>>> {
                new KeyValuePair<CacheDiscovery.Pack,List<string>>(a,new List<string>{"a","b","d","both"}),
                new KeyValuePair<CacheDiscovery.Pack,List<string>>(b,new List<string>{"e","both"}),
                new KeyValuePair<CacheDiscovery.Pack,List<string>>(c,new List<string>{"c"})};
            Assert(string.Join("",CacheDiscovery.Choose(data,8).Select(x=>x.Path))=="caebd","Prioritize role, interleave and drop duplicate sources");
            Assert(CacheDiscovery.Choose(data,2).Length==2,"Hard bound");
        }
        private static void TestDiscoverySkin() {
            var skin=new CacheDiscovery.Pack {Id="NewHero",Rank=2};
            var plain=new CacheDiscovery.Pack {Id="Character",Rank=0};
            var other=new CacheDiscovery.Pack {Id="Core",Rank=1};
            var rows=new List<KeyValuePair<CacheDiscovery.Pack,List<string>>> {
                new KeyValuePair<CacheDiscovery.Pack,List<string>>(plain,Enumerable.Range(0,1000).Select(i=>"A"+i).ToList()),
                new KeyValuePair<CacheDiscovery.Pack,List<string>>(other,Enumerable.Range(0,1000).Select(i=>"B"+i).ToList()),
                new KeyValuePair<CacheDiscovery.Pack,List<string>>(skin,new List<string>{Lite})};
            var picked=CacheDiscovery.Choose(rows,640);
            Assert(picked.Length==640 && picked[0].Owner==plain.Id && picked.Any(i=>i.Owner==other.Id) &&
                picked.Any(i=>i.Path==Lite && !i.Priority) && picked.Take(639).All(i=>i.Priority),"Standalone pack must survive large character and dependency");
            var active=new List<CacheDiscovery.Pack> { skin,plain,other };
            Assert(CacheDiscovery.UniqueOwner(active,skin.Id,Lite),"Standalone skin in physical pack");
            active.Add(new CacheDiscovery.Pack {Id="new-hero",Rank=2});
            Assert(!CacheDiscovery.UniqueOwner(active,skin.Id,Lite),"Ambiguous namespace");
            active.Remove(skin);
            Assert(!CacheDiscovery.UniqueOwner(active,skin.Id,Lite),"No matching active owner");
            rows.RemoveRange(0,2);
            Assert(CacheDiscovery.Choose(rows,640).Single().Path==Lite,"Built-in character has no own mod");
        }
        private static void TestPriorityShare() {
            for(int total=1;total<=110;++total)for(int priority=0;priority<=total;++priority) {
                int count=Math.Min(24,total);
                int first=CacheDiscovery.PriorityShare(priority,total);
                int hits=0;
                for(int i=0;i<count;i++)if ((i+1)*first/count!=i*first/count)hits++;
                Assert(hits==first && hits<=priority && count-hits<=total-priority,"Check no item twice per tick");
                Assert((hits!=0)==(priority!=0) && (count>hits)==(total>priority),"Advance both nonempty groups");
            }
            Assert(CacheDiscovery.PriorityShare(534,2734)==16,"Large character package and independent pack cap");
        }
        private static ResourceHistory BeginHistory(byte[] bytes) {
            var h=ResourceHistory.Read(bytes);h.Start(TestKey(),new ResourcePlan(),p=>true);
            return h;
        }
        private static void TestDiscoveryWitness() {
            var h=BeginHistory(null);
            h.BeginCombat();
            Assert(!h.RememberLate("NewHero",Lite,2),"One battle in this run");
            h.BeginCombat();
            Assert(!h.RememberLate("NewHero",Lite,1),"Seen in one battle");
            Assert(!h.RememberLate("Other",Lite,2) && !h.RememberLate("NewHero","res://NewHero/fx.tres",2),"No arbitrary resource admission");
            Assert(h.RememberLate("NewHero",Lite,2) && !h.RememberLate("NewHero",Lite,2),"One trial per path");
            Assert(h.Changed && h.LateTrials().Count()==1,"Persisted candidate");
        }
        private static void TestDiscoveryOnce() {
            var first=BeginHistory(null);first.BeginCombat();first.BeginCombat();
            first.Miss(SheetRoot+"original.png",321,1907);
            first.RememberLate("NewHero",Lite,2);
            var h=ResourceHistory.Read(first.Save());
            var plan=new ResourcePlan();
            h.Start(TestKey(),plan,path=>true);
            Assert(h.LateTrials().Single().Value==Lite,"Read short trial");
            Assert(plan.Select().Single().Path==SheetRoot+"original.png","Never route a late observation to AssetCache");
            var before=h.Save();
            Assert(BeginHistory(before).LateTrials().Count()==1,"A menu-only start never spends a trial");
            h.BeginCombat();
            Assert(h.LateTrials().Count()==0 && BeginHistory(h.Save()).LateTrials().Count()==0,"One trial on first combat");
            var wrong=ResourceHistory.Read(before);
            wrong.Start(new string('B',64),new ResourcePlan(),x=>true);
            Assert(!wrong.LateTrials().Any(),"Role and active modules must match");
        }
        private static byte[] SmallTrialSource() {
            var h=BeginHistory(null);h.BeginCombat();h.BeginCombat();
            Assert(h.RememberLate("NewHero",Lite,2),"Two independent arrivals");
            return h.Save();
        }
        private static CacheDiscovery.Item LaterArrival() {
            return new CacheDiscovery.Item {Owner="NewHero",Path=Lite,AtEnd=1,Battles=1,NewInSecond=true};
        }
        private static void TestSecondLoad() {
            var h=BeginHistory(SmallTrialSource());
            h.HeldSmall(Lite);
            h.BeginCombat();h.BeginCombat();
            var second=LaterArrival();
            Assert(!h.LateTrials().Any(),"Hold cannot renew itself");
            Assert(h.RenewSmall(new[]{second,second},p=>false)==1,"Exactly one fresh arrival");
            Assert(h.RenewSmall(new[]{second},p=>false)==0,"Do not spend evidence twice");
            var next=BeginHistory(h.Save());
            Assert(next.LateTrials().Single().Value==Lite,"Bounded extension survives a restart");
            next.HeldSmall(Lite);next.BeginCombat();next.BeginCombat();
            Assert(next.RenewSmall(new[]{second},p=>false)==0,"Extension is not extendible");
            Assert(!BeginHistory(next.Save()).LateTrials().Any(),"Trial spent on next battle");
        }
        private static void TestRenewalProof() {
            for(int mode=0;mode<11;mode++) {
                var h=BeginHistory(SmallTrialSource());
                if(mode!=0 && mode!=1)h.HeldSmall(Lite);
                if(mode==1)h.HeldSmall(SheetRoot+"missing.png");
                if(mode==2)h.Start(new string('D',64),new ResourcePlan(),p=>true);
                h.BeginCombat();
                if(mode!=3)h.BeginCombat();
                var item=LaterArrival();
                if(mode==4)item.NewInSecond=false;
                if(mode==5)item.Owner="new_hero";
                if(mode==6)item.ImpactKiB=1400;
                if(mode==7)item.AtEnd=0;
                if(mode==8)item.Path=SheetRoot+"else.png";
                if(mode==9)h.ForgetPlan();
                Assert(h.RenewSmall(new[]{item},p=>mode==10)==0 && !h.LateTrials().Any(),"No independent extension "+mode);
            }
        }
        private static void TestFreshFirst() {
            var h=BeginHistory(SmallTrialSource());h.HeldSmall(Lite);h.BeginCombat();h.BeginCombat();
            for(int i=0;i<ResourceHistory.MaxLate;i++)
                Assert(h.RememberLate("NewHero",SheetRoot+"fresh"+i+".png",2),"New evidence first");
            Assert(h.RenewSmall(new[]{LaterArrival()},p=>false)==0,"Prior trial cannot displace a new pair");
            Assert(h.LateTrials().Count()==ResourceHistory.MaxLate && h.LateTrials().All(p=>p.Value!=Lite),"Small trial quota unchanged");
            string original=Encoding.UTF8.GetString(SmallTrialSource());
            string encoded=original.Replace(",0,0,2,0,4,",",0,0,2,2,4,");
            Assert(original!=encoded && !BeginHistory(Encoding.UTF8.GetBytes(encoded)).LateTrials().Any(),"Reject an invalid extension age");
        }
        private static void TestDiscoveryQuota() {
            var h=BeginHistory(null);h.BeginCombat();h.BeginCombat();
            h.Miss(Lite,101,1000);
            Assert(!h.RememberLate("NewHero",Lite,2),"A measured AssetCache miss wins");
            for(int i=0;i<10;i++)h.RememberLate("NewHero",SheetRoot+"x"+i+".png",2);
            Assert(h.LateTrials().Count()==6,"Cap repeated entries");
            Assert(CacheDiscovery.AllowedCharge(1024,1024) && !CacheDiscovery.AllowedCharge(1025,2048) &&
                !CacheDiscovery.AllowedCharge(0,2048) && !CacheDiscovery.AllowedCharge(400,399),"Tiny resource budget");
            var plan=new ResourcePlan();
            plan.Add(SheetRoot+"shield.png",ResourceSource.Declared,85,1024,false);
            plan.Add(SheetRoot+"mana.png",ResourceSource.Declared,85,1024,true);
            plan.OfferSheet(Lite,128,new SheetStatus("Existing"));
            Assert(plan.HasPriorRequest(Lite) && plan.HasPriorRequest(SheetRoot+"shield.png") &&
               plan.HasPriorRequest(SheetRoot+"mana.png"),"Never override declared or self-managed paths");
        }
        private static void TestDiscoveryFormat() {
            const string plain="[\"res://NewHero/art/card.png\",560,1800,1,0]";
            foreach (string broken in new[]{"[\""+Lite+"\",0,0,2,0,4,\"Other\"]","[\""+Lite+"\",0,0,1,0,4,\"NewHero\"]",
                        "[\"res://NewHero/a.gd\",0,0,2,0,4,\"NewHero\"]","[0,null,null,null,null,null,null]"}) {
                var data=Encoding.UTF8.GetBytes("{\""+TestKey()+"\":["+broken+","+plain+"]}");
                var h=ResourceHistory.Read(data);var plan=new ResourcePlan();h.Start(TestKey(),plan,path=>true);
                Assert(plan.Select().Count==1 && !h.LateTrials().Any(),"Keep good old rows");
            }
        }
        private static void TestDiscoveryReport() {
            var items=new List<CacheDiscovery.Item>();
            for(int i=0;i<55;i++)items.Add(new CacheDiscovery.Item {Path=SheetRoot+new string('图',188)+i+".tres",Owner="NewHero",Battles=1});
            items.Insert(0,new CacheDiscovery.Item {Path=Lite,Owner="NewHero",Battles=2,AtEnd=2});
            items.Insert(0,new CacheDiscovery.Item {Path=Lite,Owner="Other",Battles=1});
            var bytes=CacheDiscovery.Export("HERO",2,items);
            Assert(bytes!=null && bytes.Length<=CacheDiscovery.ReportLimit && CacheDiscovery.Export("bad/name",2,items)==null,"Report bounds");
            using(var doc=JsonDocument.Parse(bytes)) {
                var root=doc.RootElement;
                var entries=root.GetProperty("entries");
                var entry=entries[0];
                Assert(root.GetProperty("schema").GetString()=="Smoother.FirstUse.v1" && entries.GetArrayLength()==32,"Bounded contract");
                Assert(entry.GetProperty("path").GetString()==Lite && entry.GetProperty("owner").GetString()=="NewHero" &&
                    entry.GetProperty("end").GetInt32()==2 && !entry.EnumerateObject().Any(v=>v.Name=="us"),"No invented time");
            }
        }
    }
}
