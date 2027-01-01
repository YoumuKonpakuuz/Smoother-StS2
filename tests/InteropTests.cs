using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using System.Text;
using System.Text.Json;

namespace Sts2PerfCompatFix.Tests {
    public static partial class Program {
        private static void RunInteropTests() {
            RunTest("Hints_OneLineAndAdvanced", TestDeclarations);
            RunTest("Hints_OwnershipVersionAndBounds", TestDeclarationGuards);
            RunTest("Hints_ManagedWinsAndSharedBudget", TestBudget);
            RunTest("Hints_SinglePlayerAndFallback", TestSessionPolicy);
            RunTest("Hints_MissFeedbackAndAging", TestResourceLearning);
            RunTest("Hints_CorruptAndOverLimitHistory", TestResourceDamage);
            RunTest("Hints_UnicodeAndUnobservedHeroes", TestUnicodeHistory);
            RunTest("ModStorage_AccountMigrationAndDowngrade", TestStorageMigration);
            RunTest("ModStorage_OptionalOperationsIndependent", TestMinimalStore);
            RunTest("ModStorage_DeniedReadWriteAndCorruption", TestStorageFailure);
            RunTest("ModStorage_AsyncLogRotationAndRefusal", TestStoredLog);
            RunTest("TypedAccess_ColdBindAndHotCalls", TestBoundCalls);
            RunTest("QuickRestart_AllocationFreeIdle", TestIdleGuard);
        }

        private const string RootPath="res://DemoHero/";
        private static ResourcePlan Hints(string data, bool own, string hero) {
            var plan=new ResourcePlan();
            ResourceHints.Parse(plan,RootPath,hero,own,Encoding.UTF8.GetBytes(data),
                delegate(string p){return !p.EndsWith("gone.png",StringComparison.Ordinal);},delegate{return false;});
            return plan;
        }

        private static void TestDeclarations() {
            const string data=@"{""version"":1,""resources"":[
                ""res://DemoHero/common.png"",
                {""path"":""res://DemoHero/flash.tscn"",""priority"":92,""kiB"":3200,""characters"":[""ONE"",""TWO""]},
                {""path"":""res://DemoHero/shield.png"",""managed"":true,""characters"":[""TWO""]}
            ]}";
            var basic = new ResourcePlan();
            ResourceHints.ReadAttributes(basic,RootPath,new[] {
                new AssemblyMetadataAttribute("Smoother.Resources.v1",RootPath+"show.tres"),
                new AssemblyMetadataAttribute("Smoother.Resources.v1","res://other/bad.tres"),
                new AssemblyMetadataAttribute("Unrelated",RootPath+"skip.png")
            },delegate{return true;},delegate{return false;});
            Assert(basic.Count==1 && basic.Rejected==1 && basic.Select()[0].Path==RootPath+"show.tres","One-line opt-in");
            var plan=Hints(data,true,"TWO");
            var result=plan.Select();
            Assert(result.Count==2 && result[0].Path==RootPath+"flash.tscn" && result[0].KiB==3200,
                "Priority and cost are used by the common planner");
            Assert(plan.IsManaged(RootPath+"shield.png") && !plan.ReplacesStages,"Explicit self-managed asset");
            Assert(Hints(data,true,"THREE").Count==1,"Only owner-wide entries match other characters");
            Assert(Hints(data,false,"ONE").Count==1 && Hints(data,false,"OTHER").Count==0,
                "A skin needs an explicit matching character");
            Assert(Hints("\uFEFF"+data,true,"ONE").Count==2,"UTF-8 BOM accepted");
            Assert(ResourceHints.Root("DemoHero")==RootPath && ResourceHints.Root("bad/id")==null &&
                ResourceHints.Root("..")==null && ResourceHints.Root("_demo-2")!=null,"Roots are derived from loaded IDs");
        }

        private static void TestDeclarationGuards() {
            foreach (var path in new[]{"res://OtherHero/item.png","res://DemoHero2/item.png","user://item.png",
                "res://images/logo.png",RootPath+"./logo.png",RootPath+"s//logo.png",RootPath+"x/../bad.png",
                RootPath+"../a.png",RootPath+"bad.gd",RootPath+"s.dll",RootPath+"a.pck",RootPath+"a.cs",
                RootPath+"x#y.png",RootPath+"x\\y.png",RootPath+"x\ny.png",RootPath+"gone.png",
                RootPath+new string('x',260)+".png"}) {
                var p=Hints(JsonSerializer.Serialize(new {version=1,resources=new[]{path}}),true,"TEST");
                Assert(p.Count==0 && p.Rejected>0,"Reject invalid, missing or foreign path");
            }
            foreach (string invalid in new[]{"", "[]", "{broken", @"{""version"":2,""resources"":[""res://DemoHero/a.png""]}",
                new string(' ',ResourceHints.MaxBytes+1),JsonSerializer.Serialize(new {version=1,
                    resources=Enumerable.Repeat(RootPath+"x.png",ResourceHints.MaxEntries+1).ToArray()})})
                Assert(Hints(invalid,true,"A").Rejected>0,"Invalid or unsupported document cannot opt out");
            var p2=Hints(@"{""version"":1,""handlesStages"":true,""resources"":[null, 5,
                {""path"":""res://DemoHero/s.tscn"",""priority"":110},
                {""path"":""res://DemoHero/b.res"",""kiB"":-1},""res://DemoHero/ok.png""]}",true,"A");
            Assert(p2.Rejected==4 && p2.Count==1 && !p2.ReplacesStages,"Malformed entries isolated");
        }

        private static void TestBudget() {
            var plan=new ResourcePlan();
            string a=RootPath+"a.png",b=RootPath+"b.png";
            plan.Add(a,ResourceSource.Learned,89,90,false);
            plan.Add(a,ResourceSource.Declared,20,550,false);
            plan.Add(a,ResourceSource.Declared,55,520,false);
            plan.Add(a,ResourceSource.Learned,89,30,false);
            plan.Add(b,ResourceSource.LegacyStage,80,1024,false);
            plan.Add(b,ResourceSource.Declared,30,300,true);
            plan.Add(b,ResourceSource.Learned,80,50,false);
            Assert(plan.Count==1 && plan.IsManaged(b) && plan.Select()[0].Priority==55 &&
                plan.Select()[0].KiB==550,"Authored request wins. Managed assets suppress all sources");
            Assert(plan.Select()[0].Observed,"A declared hot texture uses evidence from actual misses");
            plan.Claim(a);
            Assert(plan.Reserved(a) && plan.Reserved(b),"Committed and self-managed requests also gate shared preload");
            for (int i=0;i<40;i++) {
                plan.Add(RootPath+"learn"+i+".png",ResourceSource.Learned,85,2048,false);
                plan.Add(RootPath+"extra"+i+".tscn",ResourceSource.Declared,40,2048,false);
            }
            var picked=plan.Select();
            Assert(picked.Sum(x=>x.KiB)<=ResourcePlan.BudgetKiB && picked.Count<=ResourcePlan.MaxNew &&
                picked.Count(x=>x.Source==ResourceSource.Learned)==4,"Enforce byte and count limits");
            var small=new ResourcePlan();
            for (int i=0;i<120;i++) small.Add(RootPath+i+".png",ResourceSource.Learned,60,32,false);
            Assert(small.Select().Count==ResourcePlan.MaxLearned,"Learned count limit");
            for (int i=0;i<140;i++) small.Add(RootPath+i+".tscn",ResourceSource.LegacyStage,30,1,false);
            Assert(small.Select().Count==ResourcePlan.MaxPaths,"One global cap");
            Assert(!small.Add(RootPath+"bad.gd",ResourceSource.Declared,80,1,false),"No code");
        }

        private static void TestSessionPolicy() {
            Assert(!RunAssets.Eligible(true,true,1) && !RunAssets.Eligible(false,true,2) &&
                !RunAssets.Eligible(false,false,1) && RunAssets.Eligible(false,true,1),"Single-player gate");
            const string replace=@"{""version"":1,""handlesStages"":true,""resources"":
                [{""path"":""res://DemoHero/v.tscn"",""characters"":[""ONE""]}]}";
            Assert(Hints(replace,true,"ONE").ReplacesStages,"Selected owner can take over");
            Assert(!Hints(replace,false,"ONE").ReplacesStages && !Hints(replace,true,"OTHER").ReplacesStages,
                "Skins and inactive entries cannot turn off fallback");
            var p=new ResourcePlan();
            ResourceHints.Parse(p,RootPath,"ONE",true,Encoding.UTF8.GetBytes(replace),
                delegate{throw new InvalidOperationException();},delegate{return true;});
            Assert(p.Count==0 && !p.ReplacesStages,"Spent discovery budget");
        }

        private static void TestResourceLearning() {
            string key=new string('A',64),a=RootPath+"a.png",b=RootPath+"b.exr";
            var history=new ResourceHistory();
            var p=new ResourcePlan();
            history.Start(key,p,delegate{return true;});
            history.Miss(a,200,2000);
            Assert(history.Samples==0,"Do not train outside fights");
            history.BeginCombat();
            history.Miss(a,200,20);
            history.Miss(a,200,20);
            history.Miss(b,500,ResourceHistory.SlowUs);
            history.Miss(RootPath+"script.tscn",10,8000);
            history.Miss(RootPath+"huge.png",4100,8000);
            history.Miss("user://bad.png",20,9000);
            var loaded=ResourceHistory.Read(history.Save());
            loaded.Start(key,p,delegate{return true;});
            Assert(p.Count==1 && p.Select()[0].Path==b,"One slow hit qualifies, two calls in the same fight do not");
            history.BeginCombat();
            history.Miss(a,200,10);
            loaded=ResourceHistory.Read(history.Save());
            var changed=new ResourcePlan();
            loaded.Start(new string('B',64),changed,delegate{return true;});
            Assert(changed.Count==0,"Do not mix builds or heroes");
            var repeat=new ResourcePlan();
            loaded.Start(key,repeat,delegate{return true;});
            Assert(repeat.Count==2,"Separate fights raise a repeated miss");
            var missing=new ResourcePlan();
            loaded.Start(key,missing,delegate{return false;});
            Assert(missing.Count==0,"Removed paths are not submitted");
            for (int i=0;i<ResourceHistory.MaxAge;i++) {
                loaded.Start(key,new ResourcePlan(),delegate{return true;});
                loaded.BeginCombat();
            }
            var aged=new ResourcePlan();
            loaded.Start(key,aged,delegate{return true;});
            Assert(aged.Count==0,"No permanently pinned speculation");
        }

        private static void TestResourceDamage() {
            string key=new string('C',64);
            foreach(byte[] bytes in new[]{null, new byte[ResourceHistory.MaxBytes+1], Encoding.UTF8.GetBytes("{"),
                Encoding.UTF8.GetBytes("{\""+key+"\":[[\"res://DemoHero/bad.gd\",1,1000,3,0]]}")}) {
                var p=new ResourcePlan();
                ResourceHistory.Read(bytes).Start(key,p,delegate{return true;});
                Assert(p.Count==0,"Untrusted history must be inert");
            }
            var history=new ResourceHistory();
            for (int i=0;i<12;i++) {
                history.Start(i.ToString("X64"),new ResourcePlan(),delegate{return true;});
                history.BeginCombat();
                for(int j=0;j<100;j++) history.Miss(RootPath+j+".png",128,1000);
            }
            using (var doc=JsonDocument.Parse(history.Save())) {
                Assert(doc.RootElement.EnumerateObject().Count()==ResourceHistory.MaxProfiles,"Owner cap");
                foreach (var pair in doc.RootElement.EnumerateObject())
                    Assert(pair.Value.GetArrayLength()==ResourceHistory.MaxEntries,"Per-profile cap");
            }
        }

        private static void TestUnicodeHistory() {
            var history=new ResourceHistory();
            for (int i=0;i<ResourceHistory.MaxProfiles;i++) {
                history.Start(i.ToString("X64"),new ResourcePlan(),delegate{return true;});
                history.BeginCombat();
                for(int j=0;j<ResourceHistory.MaxEntries;j++)
                    history.Miss("res://"+new string('图',240)+"/"+j+".png",256,990);
            }
            byte[] full=history.Save();
            Assert(full!=null && full.Length>128*1024 && full.Length<=ResourceHistory.MaxBytes,
                "Long escaped paths must fit the bounded file");
            var restored=ResourceHistory.Read(full);
            restored.Start(new string('E',64),new ResourcePlan(),delegate{return true;});
            restored.BeginCombat();
            Assert(!restored.Changed && restored.Save().SequenceEqual(full),"No unnecessary save or eviction");
            var plan=new ResourcePlan();
            restored.Start(0.ToString("X64"),plan,delegate{return true;});
            Assert(plan.Count==ResourceHistory.MaxEntries,"Least recent profile remains");
        }

        private sealed class ReadOnlyStore {
            public bool Exists(string name) { return name==ModFiles.Methods; }
            public byte[] ReadBytes(string name) { return AdaptiveFile.Encode(new[]{new string('k',65)}); }
        }
        private static void TestMinimalStore() {
            var minimal=new ModFiles(new ReadOnlyStore());
            Assert(!minimal.CanLog && minimal.OverrideLines()==null &&
                !minimal.Write(ModFiles.Methods,new byte[4]) && minimal.ReadMethods(null).Length==1,
                "A missing optional API must not disable cache reads");
        }

        private sealed class FakeStore {
            internal readonly Dictionary<string,byte[]> Files=new Dictionary<string,byte[]>();
            internal bool DenyWrite, ThrowRead;
            internal string Override;
            public byte[] ReadBytes(string name) {
                if (ThrowRead) throw new IOException();
                byte[] b;
                return Files.TryGetValue(name,out b) ? b : null;
            }
            public bool Exists(string name) { return Files.ContainsKey(name); }
            public IReadOnlyList<string> List(string folder) { return Files.Keys.ToList(); }
            public bool Delete(string name) { return Files.Remove(name); }
            public bool AppendText(string name,string text) {
                return WriteBytes(name,(ReadBytes(name)??Array.Empty<byte>()).Concat(Encoding.UTF8.GetBytes(text)).ToArray());
            }
            public bool WriteBytes(string name,byte[] bytes) {
                if (DenyWrite) return false;
                Files[name]=bytes;
                return true;
            }
            public bool ModFolderFileExists(string name) { return Override!=null; }
            public string ReadModFolderText(string name) { return Override; }
        }

        private static void TestStorageMigration() {
            var api=new FakeStore();
            var store=new ModFiles(api);
            string path=Path.GetTempFileName();
            try {
                var first=new string('a',65);
                var next=new string('b',65);
                AdaptiveFile.Write(path,new[]{first});
                var orig=File.ReadAllBytes(path);
                Assert(store.ReadMethods(path).Single()==first &&
                    orig.SequenceEqual(api.Files[ModFiles.Methods]),"Verified import, unchanged legacy cache");
                Assert(store.Write(ModFiles.Methods,AdaptiveFile.Encode(new[]{next})) &&
                    store.ReadMethods(path).Single()==next && orig.SequenceEqual(File.ReadAllBytes(path)),
                    "Prefer account data and leave downgrade path in place");
                Assert(new ModFiles(new FakeStore()).ReadMethods(path).Single()==first,
                    "Account data does not leak into another account");
                File.WriteAllText(path,"{\"EnableCardModelPileFastPath\":\"True\"}");
                byte[] prefs=store.ReadPreferences(path,false);
                Assert(prefs.SequenceEqual(File.ReadAllBytes(path)),"Import old preferences");
                File.WriteAllText(path,"{}");
                Assert(store.ReadPreferences(path,false).SequenceEqual(prefs),"Use the account copy");
                Assert(store.ReadPreferences(path,true).SequenceEqual(File.ReadAllBytes(path)),"Completed new migration takes priority");
                Assert(store.OverrideLines()==null,"No explicit override");
                api.Override="\uFEFF# Settings\r\nfoo=true\rbar=false";
                Assert(store.OverrideLines().SequenceEqual(new[]{"# Settings","foo=true","bar=false"}),"Decode shipped cfg");
            } finally { File.Delete(path); }
        }

        private static void TestStoredLog() {
            var api=new FakeStore();
            for (int i=0;i<12;i++) api.Files.Add("logs/hitch_diag_20261220_0900"+i.ToString("D2")+"_pid1.log",new byte[1]);
            api.Files.Add("logs/hitch_diag_manual.log",new byte[1]);
            api.Files.Add("hitch_diag_20261220_080000_pid5.log",new byte[1]);
            const string name="logs/hitch_diag_20261220_130000_pid300.log";
            using (var writer=new ModFiles(api).OpenLog(name)) {
                Assert(api.Files.Count==10 && api.Files.ContainsKey("logs/hitch_diag_manual.log") &&
                    api.Files.ContainsKey("hitch_diag_20261220_080000_pid5.log"),"Only rotate our older session logs");
                writer.WriteLine("first"); writer.WriteLine("second");writer.Flush();
                writer.WriteLine("third");writer.Flush();
                string written=Encoding.UTF8.GetString(api.Files[name]);
                Assert(written.Split(new[]{Environment.NewLine},StringSplitOptions.RemoveEmptyEntries)
                    .SequenceEqual(new[]{"first","second","third"}),"No lost or duplicated diagnostic batches");
                api.DenyWrite=true;
                bool refused=false;
                try { writer.WriteLine("fourth");writer.Flush(); } catch (IOException) { refused=true; }
                Assert(refused,"Durable commit must not be reported after denied write");
            }
        }

        private static void TestStorageFailure() {
            var api=new FakeStore { DenyWrite=true };
            var store=new ModFiles(api);
            string path=Path.GetTempFileName();
            try {
                var first=new string('a',65);
                AdaptiveFile.Write(path,new[]{first});
                Assert(store.ReadMethods(path).Single()==first && api.Files.Count==0,"Read-only import remains usable");
                api.DenyWrite=false;
                File.WriteAllText(path,"corrupt");
                Assert(store.ReadMethods(path).Length==0 && store.ReadPreferences(path,false)==null &&
                    api.Files.Count==0,"Never promote corrupt old files");
                AdaptiveFile.Write(path,new[]{first});
                api.Files.Add(ModFiles.Methods,new byte[32]);
                Assert(store.ReadMethods(path).Length==0,"Do not replace corrupt account data with stale history");
                api.ThrowRead=true;
                Assert(store.ReadMethods(path).Length==0,"Denied reads are nonfatal");
                Assert(AdaptiveFile.Read(path).Single()==first,"Storage failure leaves downgrade copy intact");
            } finally { File.Delete(path); }
        }

        private sealed class Indicator {
            public static bool Held, Triggered;
            public int Entered, Active;
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
            public void Process() {
                Entered++;
                if (Held && !Triggered) Active++;
            }
        }

        private static IEnumerable<CodeInstruction> GuardFixture(IEnumerable<CodeInstruction> code,ILGenerator generator) {
            return QuickRestartAdapter.GuardFields(code,generator,typeof(Indicator).GetField("Held"),
                typeof(Indicator).GetField("Triggered"));
        }

        private static void TestIdleGuard() {
            var h=new Harmony("sts2perf.tests.indicator."+Guid.NewGuid().ToString("N"));
            var process=typeof(Indicator).GetMethod("Process");
            var patch=typeof(Program).GetMethod("GuardFixture",BindingFlags.Static|BindingFlags.NonPublic);
            try {
                h.Patch(process,transpiler:new HarmonyMethod(patch));
                var indicator=new Indicator();
                for(int i=0;i<64;i++) indicator.Process();
                long before=GC.GetAllocatedBytesForCurrentThread();
                for(int i=0;i<10000;i++) indicator.Process();
                long alloc=GC.GetAllocatedBytesForCurrentThread()-before;
                Assert(indicator.Entered==0 && alloc<512,"Idle frames skip and do not box fields");
                Indicator.Held=true;
                indicator.Process();
                Indicator.Triggered=true;
                indicator.Process();
                Assert(indicator.Entered==1 && indicator.Active==1,"Pressed and triggered transitions");
            } finally {
                h.Unpatch(process,patch);
                Indicator.Held=Indicator.Triggered=false;
                QuickRestartAdapter.ResetIdleStateForTest();
            }
        }

        private class SampleBinding {
            internal string Value="example";
            internal int Number { get; private set; }
            internal ulong Id { get; set; }
            internal object Target { get; set; }
            internal bool Ready { get { return true; } }
            internal string Text { get { return Value; } }
            internal void Update() { Number++; }
            internal static void Set(string key,SampleBinding owner,object value) { owner.Value=key;owner.Target=value; }
            internal static void Apply(SampleBinding owner,object value) { owner.Target=value; }
        }

        private static void TestBoundCalls() {
            var t=typeof(SampleBinding);
            const BindingFlags instance=BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.Public;
            const BindingFlags shared=BindingFlags.Static|BindingFlags.NonPublic;
            var f=RegentCommon.BuildFieldGetter(t,t.GetField("Value",instance));
            var str=RegentCommon.BuildRefPropertyGetter(t,t.GetProperty("Text",instance));
            var num=RegentCommon.BuildIntPropertyGetter(t,t.GetProperty("Number",instance));
            var update=RegentCommon.BuildSingleObjectArgAction(t.GetMethod("Update",instance),t);
            var ok=BoundCalls.Bind<Func<object,bool>>("Boolean",new[]{t},t.GetProperty("Ready",instance).GetGetMethod(true));
            var apply=BoundCalls.Bind<Action<object,object>>("Texture",new[]{t,typeof(object)},t.GetMethod("Apply",shared));
            var set=BoundCalls.Bind<Action<string,object,object>>("State",new[]{t,typeof(object)},t.GetMethod("Set",shared));
            var make=BoundCalls.Bind<Func<ulong,object,object>>("Binding",new[]{t,typeof(object)},
                t.GetConstructor(instance,null,Type.EmptyTypes,null),t.GetProperty("Id",instance).GetSetMethod(true),
                t.GetProperty("Target",instance).GetSetMethod(true));
            var lookup=BoundCalls.Bind<Func<object,object,bool>>("Contains",
                new[]{typeof(Dictionary<string,object>),typeof(string),typeof(object)},
                typeof(Dictionary<string,object>).GetMethod("TryGetValue"));
            object target=new object();
            var b=(SampleBinding)make(7,target);
            Assert(b.Id==7 && b.Target==target && ok(b),"Object construction, property setters and boolean reads");
            set("ok",b,null);
            Assert(b.Target==null && (string)f(b)=="ok" && (string)str(b)=="ok","State and getters");
            apply(b,target);
            update(b);
            var dict=new Dictionary<string,object>{{"k",target}};
            Assert(b.Target==target && num(b)==1 && lookup(dict,"k") && !lookup(dict,"other"),"Typed update and out binding");
            Assert(BoundCalls.Bind<Action<object>>("Apply",new[]{t},t.GetMethod("Set",shared))==null,
                "Mismatched call is not installed");
            for (int i=0;i<100;i++) { update(b);num(b);lookup(dict,"k"); }
            long before=GC.GetAllocatedBytesForCurrentThread();
            for (int i=0;i<10000;i++) { update(b);num(b);lookup(dict,"k"); }
            long allocated=GC.GetAllocatedBytesForCurrentThread()-before;
            Assert(allocated<512,"Hot bound calls must not allocate per invocation");
        }
    }
}
