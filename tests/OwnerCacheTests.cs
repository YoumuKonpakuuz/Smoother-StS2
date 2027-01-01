using System;
using System.Collections.Generic;
using Sts2PerfCompatFix;

namespace Sts2PerfCompatFix.Tests {
    internal static class OwnerTestClass {
        public const string Characters="@self";
        public const int KiBPerEntry=512;
        public static Godot.Resource Prepare(string hero,int slot) {
            throw new InvalidOperationException("Discovery must not call the owner");
        }
    }
    internal static class MutableOwner {
        public static string Characters { get { throw new InvalidOperationException("Not a constant"); } }
        public const int KiBPerEntry=1024;
        public static Godot.Resource Prepare(string hero,int slot) { return null; }
    }
    internal static class OtherOwner {
        public const string Characters="SILENT,FOOL";
        public const int KiBPerEntry=256;
        public static object Prepare(string hero,int slot) { return null; }
    }

    public static partial class Program {
        private static void RunOwnerTests() {
            RunTest("Cache_ExplicitRoleAndCompiledOwner",TestCacheBinding);
            RunTest("Cache_OnlyRemainingBudget",TestCacheBudget);
            RunTest("Cache_AuthorTemplateIsDiscoverableAndEmpty",TestKitContract);
            RunTest("Cache_FailureDuplicatesAndReentry",TestCacheFaults);
            RunTest("Cache_BoundedFairnessAndEnd",TestCacheScheduling);
        }

        private static void TestKitContract() {
            var a=typeof(Program).Assembly;
            var t=a.GetType(OwnerCache.Contract,false,false);
            Assert(t!=null,"Published source template must compile under the exact public protocol name");
            Assert(OwnerCache.Bind(a,t,"res://Example/","EXAMPLE",false)==null,"Do not target another character");
            var source=OwnerCache.Bind(a,t,"res://Example/","EXAMPLE",true);
            Assert(source!=null && source.Cost==1024 && object.ReferenceEquals(source.Get("EXAMPLE",0),null),
                "Empty kit adapter must be inert until the author supplies their actual getter");
        }
        private static void TestCacheBinding() {
            Assert(OwnerCache.Matches("FOOL,SILENT","SILENT",false),"Exact external ID");
            foreach(var value in new[]{"@self","SILENT,","FOOL, SILENT","FOOL,*,SILENT","silent","SILENT,@"})
                Assert(!OwnerCache.Matches(value,"SILENT",false),"Invalid or unrelated role "+value);
            var t=typeof(OwnerTestClass);
            const string root="res://Test/";
            Assert(OwnerCache.Bind(t.Assembly,t,root,"TEST",true).Cost==512,"Discover without execution");
            Assert(OwnerCache.Bind(t.Assembly,t,root,"TEST",false)==null,"Unrelated owner");
            Assert(OwnerCache.Bind(typeof(string).Assembly,t,root,"TEST",true)==null,"Forwarded type rejected");
            Assert(OwnerCache.Bind(t.Assembly,typeof(MutableOwner),root,"TEST",true)==null,"Do not read dynamic config");
            Assert(OwnerCache.Bind(t.Assembly,typeof(OtherOwner),root,"FOOL",true)==null,"Reject ambiguous return");
        }
        private static void TestCacheBudget() {
            var list=new List<ResourceHint>();
            var asm=typeof(Program).Assembly;
            list.Add(new ResourceHint{Source=ResourceSource.Declared,KiB=4096,Observed=true});
            list.Add(new ResourceHint{Source=ResourceSource.Learned,KiB=1024});
            list.Add(new ResourceHint{Source=ResourceSource.Sheet,KiB=512});
            list.Add(new ResourceHint{Source=ResourceSource.Font,KiB=1});
            var p=OwnerCache.Schedule(asm,"TEST",list);
            Assert(p.Slots==ResourcePlan.MaxNew-3 && p.KiB==ResourcePlan.BudgetKiB-5632,"Original plan retains all charges");
            list.Add(new ResourceHint {Source=ResourceSource.Declared,KiB=p.KiB});
            Assert(OwnerCache.Schedule(asm,"TEST",list)==null,"Cannot exceed per-run memory estimate");
            list.Clear();
            for(int i=0;i<ResourcePlan.MaxNew;i++)list.Add(new ResourceHint{Source=ResourceSource.Learned,KiB=1});
            Assert(OwnerCache.Schedule(asm,"TEST",list)==null,"No slot left");
            list.Clear();
            for(int i=0;i<ResourcePlan.MaxPaths;i++)list.Add(new ResourceHint{Source=ResourceSource.Font,KiB=1});
            Assert(OwnerCache.Schedule(asm,"TEST",list)==null,"Legacy limit");
        }
        private static void TestCacheFaults() {
            var a=new OwnerCache.Source {Root="a",Cost=512};
            var b=new OwnerCache.Source {Root="b",Cost=1024};
            var both=new[]{a,b};
            var report=OwnerCache.Execute(both,"HERO",10,8192,()=>false,(src,hero,i)=>{
                if(src==a)throw new Exception("broken callback");
                var nested=OwnerCache.Execute(both,hero,10,8192,()=>false,(q,c,j)=>11);
                Assert(nested.Calls==0,"No recursive callback");
                return 99;
            });
            Assert(report.Calls==3 && report.Ready==1 && report.Duplicates==1 &&
                report.Errors==1 && report.KiB==2560 && !OwnerCache.Calling,"Isolated, charged and stopped");
            bool failed=false;
            try { OwnerCache.Execute(both,"X",2,4096,delegate{throw new Exception();},(src,q,i)=>0); }
            catch(Exception){failed=true;}
            Assert(failed && !OwnerCache.Calling,"Guard cleared after exception");
        }
        private static void TestCacheScheduling() {
            var a=new OwnerCache.Source { Root="a",Cost=512 };
            var b=new OwnerCache.Source { Root="b",Cost=1024 };
            var seq=new List<string>();
            var r=OwnerCache.Execute(new[]{a,b},"SILENT",3,4096,()=>false,(s,h,i)=>{
                seq.Add(s.Root+i);return (ulong)seq.Count;
            });
            Assert(string.Join(",",seq)=="a0,b0,a1" && r.Ready==3 && r.Limited==1,"Bounded round robin");
            r=OwnerCache.Execute(new[]{b,a},"TEST",2,512,()=>false,(s,h,i)=>42);
            Assert(r.Ready==1 && r.KiB==512,"Large request cannot block a small request");
            r=OwnerCache.Execute(new[]{a},"TEST",8,8192,()=>true,(s,h,i)=>1);
            Assert(r.Calls==0 && r.Limited==1,"Already out of time");
            r=OwnerCache.Execute(new[]{a},"TEST",8,8192,()=>false,(s,h,i)=>0);
            Assert(r.Calls==1 && r.Ready==0 && r.KiB==0,"Owner finished");
            r=OwnerCache.Execute(new[]{a,b},"TEST",20,8192,()=>false,(s,h,i)=>(ulong)((s==a?1:100)+i));
            Assert(r.Ready==8 && r.Calls==8,"Hard cap");
        }
    }
}
