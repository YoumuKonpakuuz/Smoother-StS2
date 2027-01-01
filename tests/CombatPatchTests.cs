using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using HarmonyLib;

namespace Sts2PerfCompatFix.Tests {
    public static partial class Program {
        private static void RunCombatPatchChecks() {
            RunTest("Adaptive_InstalledDispatchOnly", TestInstalledDispatch);
            RunTest("Adaptive_CandidatesAreNotInvoked", TestPreparationOnly);
            RunTest("Adaptive_BoundsAndCancellation", TestOptionalLimits);
            RunTest("Adaptive_IgnoreTransientModules", TestTransientModules);
        }

        private static int _dispatchInvocations;
        private static class FakeDispatch {
            [MethodImpl(MethodImplOptions.NoInlining)]
            public static void Play() { _dispatchInvocations++; }
        }
        private static class HandlerFamily {
            public static int Wrap(int number) { _dispatchInvocations++;return number; }
            public static class ActivePatch {
                public static void Before() { _dispatchInvocations++; }
                public static void After() { _dispatchInvocations++; }
                public static async Task Resume() { await Task.Yield(); _dispatchInvocations++; }
                public static T Open<T>(T value) { return value; }
                public static int Property { get { return 7; } }
            }
            public static class NeverInstalled {
                public static void Other() { _dispatchInvocations++; }
            }
            public static class RewriteOnly {
                public static IEnumerable<CodeInstruction> Forward(IEnumerable<CodeInstruction> instructions) {
                    _dispatchInvocations++;
                    return instructions;
                }
            }
        }

        private static CombatPatchPlan CandidatePlan(params Module[] active) {
            return new CombatPatchPlan(active,delegate { return true; });
        }

        private static void TestInstalledDispatch() {
            var harmony=new Harmony("smoother.tests.active-dispatch");
            var api=typeof(FakeDispatch);
            var target=api.GetMethod("Play");
            var owner=typeof(HandlerFamily.ActivePatch);
            var prefix=owner.GetMethod("Before");
            var postfix=owner.GetMethod("After");
            var transpiler=typeof(HandlerFamily.RewriteOnly).GetMethod("Forward");
            try {
                harmony.Patch(target,new HarmonyMethod(prefix),new HarmonyMethod(postfix),new HarmonyMethod(transpiler));
                int baseline=_dispatchInvocations;
                var plan=CandidatePlan(owner.Module,owner.Module);
                var jobs=plan.FromDispatch(api);
                Assert(plan.Failures==0 && jobs.Contains(prefix) && jobs.Contains(postfix),"Installed callbacks must be available");
                Assert(jobs.Length==jobs.Distinct().Count() && jobs.Contains(typeof(HandlerFamily).GetMethod("Wrap")),
                       "Repeated callback owner only once, include direct helper");
                Assert(jobs.Any(m=>m.Name=="MoveNext" && typeof(IAsyncStateMachine).IsAssignableFrom(m.DeclaringType)),
                       "Async body is eligible");
                Assert(!jobs.Any(m=>m.IsSpecialName || m.IsGenericMethod || m.DeclaringType==typeof(Program) ||
                     m.DeclaringType==typeof(HandlerFamily.NeverInstalled) || m.DeclaringType==typeof(HandlerFamily.RewriteOnly)),
                     "No accessor, open generic, grandparent, unrelated nested type or transpiler");
                Assert(CandidatePlan().FromDispatch(api).Length==0 &&
                       CandidatePlan(typeof(string).Module).FromDispatch(api).Length==0 &&
                       CandidatePlan(owner.Module).FromDispatch(typeof(DummyTarget)).Length==0,
                       "Subscription, another module or another target cannot activate work");
                Assert(_dispatchInvocations==baseline,"Reading registrations cannot invoke user methods");
            } finally {
                harmony.Unpatch(target,HarmonyPatchType.All,harmony.Id);
            }
            Assert(CandidatePlan(owner.Module).FromDispatch(api).Length==0,"Uninstalled after Harmony cleanup");
        }

        private static bool _initializedForProbe;
        private static class InitializationFixture {
            internal static class Compilable {
                static Compilable() { _initializedForProbe=true; }
                public static void Method() { _dispatchInvocations++; }
            }
        }
        private static void TestPreparationOnly() {
            int baseline=_dispatchInvocations;
            var t=typeof(InitializationFixture.Compilable);
            var plan=CandidatePlan(t.Module);
            plan.AddOwner(t);
            var jobs=plan.Finish();
            var claims=new CompileClaims(1);
            Assert(jobs.Length==1 && jobs[0].Name=="Method","No type initializer as job");
            RuntimeHelpers.PrepareMethod(jobs[0].MethodHandle);
            Assert(!_initializedForProbe && baseline==_dispatchInvocations,"Preparation must not invoke or initialize");
            Assert(claims.Claim(jobs[0]) && !claims.Claim(t.GetMethod("Method")),"A hit in the common queue blocks the prediction");
        }

        private static void TestOptionalLimits() {
            var mod=typeof(string).Module;
            var bounded=CandidatePlan(mod);
            foreach(var t in new[]{typeof(string),typeof(Convert),typeof(DateTime),typeof(TimeSpan),typeof(Math)})bounded.AddOwner(t);
            var jobs=bounded.Finish();
            Assert(jobs.Length==CombatPatchPlan.PerModule && jobs.Length<CombatPatchPlan.MaxJobs,"A large module cannot consume all slots");
            int checks=0;
            var interrupted=new CombatPatchPlan(new[]{mod},delegate { return ++checks<20; });
            interrupted.AddOwner(typeof(string));
            Assert(interrupted.Finish().Length<20 && checks<28,"Cancellation cuts off method discovery");
            var closed=new CombatPatchPlan(new[]{mod},delegate { return false; });
            closed.AddOwner(typeof(string));
            Assert(closed.Finish().Length==0,"No work after stop");
        }

        private static void TestTransientModules() {
            var a=AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("OptionalTransient"),AssemblyBuilderAccess.RunAndCollect);
            var mod=a.DefineDynamicModule("Transient");
            var known=typeof(Program).Module;
            var map=CommonPreparation.UniqueActive(new Module[]{null,mod,known,known});
            Assert(map.Count==1 && map[known.ModuleVersionId]==known,"Ignore transient assembly and duplicate references");
            var plan=CandidatePlan(mod,typeof(string).Module);
            plan.AddOwner(typeof(List<int>));
            plan.AddOwner(typeof(List<>));
            Assert(plan.Finish().Length==0,"Do not infer arguments or follow a generic owner");
        }
    }
}
