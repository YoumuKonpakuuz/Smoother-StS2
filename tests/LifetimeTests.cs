using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.PortableExecutable;
using HarmonyLib;

namespace Sts2PerfCompatFix.Tests {
    // Examine IL without starting Godot or executing third-party callbacks.
    internal static class DelayFixture {
        internal static void Forward(double seconds,Action job) {
            ((Godot.SceneTree)Godot.Engine.GetMainLoop()).CreateTimer(seconds).Timeout+=job;
        }
        internal static void Wrapped(float seconds,Action job) {
            ((Godot.SceneTree)Godot.Engine.GetMainLoop()).CreateTimer(seconds).Timeout+=delegate { job(); };
        }
        internal static Godot.SceneTreeTimer Held;
        internal static void Escapes(double seconds,Action job) {
            Held=((Godot.SceneTree)Godot.Engine.GetMainLoop()).CreateTimer(seconds);
            Held.Timeout+=job;
        }
        internal static void Several(double seconds,Action job) {
            var tree=(Godot.SceneTree)Godot.Engine.GetMainLoop();
            tree.CreateTimer(seconds).Timeout+=job;
            tree.CreateTimer(seconds*2).Timeout+=job;
        }
        internal static void Foreign(Godot.SceneTreeTimer t,Action job) { t.Timeout+=job; }
        internal static void Other(float seconds,Action job) { }
        internal static void Unrelated(int id,Action job) { }
        internal static void Generic<T>(double seconds,Action job) { }
        internal static void Job() { }
        internal static void Changed(double seconds,Action job) {}
    }

    public static partial class Program {
        private static void RunLifetimeTests() {
            RunTest("Timer_FastLaunchAndCombatBoundaries",delegate {
                Assert(TemporaryTimers.MayInstall(true,true,false,false),"Fast run loading remains eligible");
                Assert(!TemporaryTimers.MayInstall(true,true,true,false),"Between rooms after combat");
                Assert(!TemporaryTimers.MayInstall(true,false,true,false),"Mid-run after combat");
                Assert(!TemporaryTimers.MayInstall(false,false,false,true),"Setup");
                Assert(TemporaryTimers.MayInstall(false,false,true,false),"Back in menu");
            });
            RunTest("Timer_ImmediateFreshSubscriptionOnly",TestTimerSites);
            RunTest("Timer_ForeignLabelsAndSharedTimers",TestTimerRefusals);
            RunTest("Timer_ModuleIdentityAndNarrowSignature",TestTimerMetadata);
            RunTest("Timer_TranspilePreservesCallSite",TestTimerRewrite);
        }

        private static MethodInfo DelayMethod(string name) {
            return typeof(DelayFixture).GetMethod(name,BindingFlags.Static|BindingFlags.NonPublic);
        }
        private static List<CodeInstruction> DelayCode(string name) {
            return PatchProcessor.GetOriginalInstructions(DelayMethod(name));
        }
        private static void TestTimerSites() {
            foreach(string name in new[]{"Forward","Wrapped"}) {
                var mi=DelayMethod(name);
                var list=DelayCode(name);
                int i=TemporaryTimers.Match(list);
                Assert(TemporaryTimers.Signature(mi)&&i>=0&&list[i].Calls(
                       typeof(Godot.SceneTreeTimer).GetEvent("Timeout").GetAddMethod()),"Eligible immediate timer "+name);
            }
            foreach(string name in new[]{"Foreign","Unrelated","Job","Generic"})
                Assert(!TemporaryTimers.Signature(DelayMethod(name)),"Reject signature "+name);
            Assert(!TemporaryTimers.Signature(null),"Null candidate");
        }
        private static void TestTimerRefusals() {
            foreach(string name in new[]{"Escapes","Several","Other","Foreign"})
                Assert(TemporaryTimers.Match(DelayCode(name))<0,"Leave timer alone "+name);
            var list=DelayCode("Forward");
            int i=TemporaryTimers.Match(list);
            list[i].labels.Add(default(Label));
            Assert(TemporaryTimers.Match(list)<0,"Branch can enter the original call");
            list[i].labels.Clear();
            list[i].blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            Assert(TemporaryTimers.Match(list)<0,"Exception boundary");
            list[i].blocks.Clear();
            list.Insert(i-1,new CodeInstruction(OpCodes.Dup));
            Assert(TemporaryTimers.Match(list)<0,"A timer copy can escape");
        }
        private static void TestTimerMetadata() {
            var m=typeof(DelayFixture).Module;
            using(var input=File.OpenRead(m.Assembly.Location))
            using(var pe=new PEReader(input)) {
                var selected=new List<TemporaryTimers.Site>();
                TemporaryTimers.Find(pe,typeof(Action).Module,selected);
                Assert(selected.Count==0,"Module does not match disk");
                TemporaryTimers.Find(pe,m,selected);
                foreach(string n in new[]{"Forward","Wrapped"})
                    Assert(selected.Exists(x=>x.Owner==m&&x.Token==DelayMethod(n).MetadataToken),"Find owner "+n);
                foreach(string n in new[]{"Foreign","Job","Generic","Unrelated"})
                    Assert(!selected.Exists(x=>x.Token==DelayMethod(n).MetadataToken),"Skip unrelated "+n);
            }
        }
        private static void TestTimerRewrite() {
            var rewrite=typeof(TemporaryTimers).GetMethod("Rewrite",BindingFlags.NonPublic|BindingFlags.Static);
            foreach(string name in new[]{"Forward","Wrapped","Escapes","Several","Other"}) {
                var old=DelayCode(name);
                var result=new List<CodeInstruction>((IEnumerable<CodeInstruction>)rewrite.Invoke(null,new object[]{DelayCode(name)}));
                Assert(old.Count==result.Count,"No new instructions");
                int idx=TemporaryTimers.Match(old);
                for(int j=0;j<old.Count;j++) {
                    if(j==idx)Assert(result[j].opcode==OpCodes.Call && ((MethodInfo)result[j].operand).DeclaringType==typeof(TemporaryTimers),"Only subscription changed");
                    else Assert(old[j].opcode==result[j].opcode && object.Equals(old[j].operand,result[j].operand),"Original sequence "+j);
                }
                Assert(TemporaryTimers.Match(result)<0,"Cannot double apply");
            }
        }
    }
}
