using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    // Only a fire-and-forget helper f(seconds, action) that subscribes immediately
    // to the freshly returned timer. A stored timer can be restarted or inspected.
    // Never rewrite a global signal API or keep a delegate, node or timer here.
    internal static class TemporaryTimers {
        internal sealed class Site {
            internal Module Owner;
            internal int Token;
        }
        private const int MaxSites=32;
        private static volatile Site[] _pending;
        private static int _position, _applied, _skipped;
        private static long _scanMs;
        private static volatile bool _combatStarted;
        internal static void CombatStarted() { _combatStarted=true; }
        internal static bool MayInstall(bool inRun, bool changingRooms, bool seenCombat, bool fighting) {
            return !fighting && !(seenCombat && (inRun || changingRooms));
        }

        // Runs on the preparation worker after the JIT result is already visible.
        // Use metadata, not GetTypes or whole-assembly IL decoding.
        internal static void Discover(Module[] active) {
            if (active==null || Diagnostics.IsShuttingDown || !CompatConfig.EnableCombatAllocOptimization ||
                System.Environment.GetEnvironmentVariable("STS2_TEMPORARY_TIMERS")=="0") return;
            var found=new List<Site>();
            long start=Stopwatch.GetTimestamp();
            foreach (var mod in active) {
                if (Diagnostics.IsShuttingDown) return;
                if (found.Count>=MaxSites) break;
                try {
                    if (mod==null || mod.Assembly.IsDynamic || mod.Assembly.IsCollectible) continue;
                    if (!CompatConfig.EnableSpirePokerAdapter && mod.Assembly.GetName().Name=="SpirePoker") continue;
                    string path=mod.Assembly.Location;
                    if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\",StringComparison.Ordinal)) continue;
                    using (var input=new FileStream(path,FileMode.Open,System.IO.FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
                        if (input.Length>128L*1024*1024) continue;
                        using (var pe=new PEReader(input)) Find(pe,mod,found);
                    }
                } catch (Exception) { /* An unavailable assembly stays on its original path. */ }
            }
            _scanMs=(long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (!Diagnostics.IsShuttingDown) _pending=found.ToArray();
        }

        internal static void Find(PEReader pe, Module mod, List<Site> found) {
            if (!pe.HasMetadata) return;
            var md=pe.GetMetadataReader();
            if (md.GetGuid(md.GetModuleDefinition().Mvid)!=mod.ModuleVersionId) return;
            EntityHandle action=default(EntityHandle);
            bool timer=false,tree=false;
            foreach (TypeReferenceHandle h in md.TypeReferences) {
                var t=md.GetTypeReference(h);
                if (md.StringComparer.Equals(t.Name,"Action") && md.StringComparer.Equals(t.Namespace,"System")) action=h;
                if (md.StringComparer.Equals(t.Name,"SceneTreeTimer") && md.StringComparer.Equals(t.Namespace,"Godot")) timer=true;
                if (md.StringComparer.Equals(t.Name,"SceneTree") && md.StringComparer.Equals(t.Namespace,"Godot")) tree=true;
            }
            if (!timer || !tree || action.IsNil) return;
            int count=0;
            foreach (MethodDefinitionHandle h in md.MethodDefinitions) {
                if (count>=8 || found.Count>=MaxSites) break;
                var m=md.GetMethodDefinition(h);
                if ((m.Attributes & MethodAttributes.Static)==0 || m.RelativeVirtualAddress==0 ||
                    (m.ImplAttributes & MethodImplAttributes.CodeTypeMask)!=MethodImplAttributes.IL) continue;
                var sig=md.GetBlobReader(m.Signature);
                if (sig.Length<6 || sig.ReadByte()!=0 || sig.ReadCompressedInteger()!=2 ||
                    sig.ReadSignatureTypeCode()!=SignatureTypeCode.Void) continue;
                var seconds=sig.ReadSignatureTypeCode();
                if (seconds!=SignatureTypeCode.Single && seconds!=SignatureTypeCode.Double) continue;
                if (sig.ReadSignatureTypeCode()!=SignatureTypeCode.TypeHandle ||
                    !sig.ReadTypeHandle().Equals(action) || sig.RemainingBytes!=0) continue;
                found.Add(new Site { Owner=mod, Token=MetadataTokens.GetToken(h) });
                count++;
            }
        }
        private static bool Loaded(Assembly owner) {
            foreach (var mod in ModManager.Mods) {
                if (mod==null || mod.state!=ModLoadState.Loaded || mod.assemblies==null) continue;
                foreach (var a in mod.assemblies) if (object.ReferenceEquals(a,owner)) return true;
            }
            return false;
        }
        internal static bool Signature(MethodInfo method) {
            if (!CombatCodeWarmup.Eligible(method) || !method.IsStatic || method.ReturnType!=typeof(void) ||
                method.DeclaringType==null || method.DeclaringType.IsValueType ||
                method.DeclaringType.ContainsGenericParameters || method.IsSpecialName ||
                (method.CallingConvention & CallingConventions.VarArgs)!=0) return false;
            var args=method.GetParameters();
            return args.Length==2 && (args[0].ParameterType==typeof(float) || args[0].ParameterType==typeof(double)) &&
                args[1].ParameterType==typeof(Action);
        }

        // One candidate per frame during startup, including the first run's
        // loading screen. Fast players can leave the menu before JIT settles.
        // Never install during combat or after it until the next main menu.
        internal static void Pump(PatchRegistry registry) {
            var work=_pending;
            if (work==null || registry==null || Diagnostics.IsShuttingDown || !CombatCodeWarmup.Settled) return;
            try {
                var run=MegaCrit.Sts2.Core.Runs.RunManager.Instance;
                var combat=MegaCrit.Sts2.Core.Combat.CombatManager.Instance;
                bool fighting=WarmupActivityGate.CombatSetupDepth>0 ||
                    (combat!=null && (combat.IsStarting || combat.IsInProgress)) || SpirePokerVfxWarmup.IsCombatRoomActiveSafe();
                if (fighting) _combatStarted=true;
                if (!MayInstall(run!=null && run.IsInProgress,run!=null && run.IsChangingRooms,_combatStarted,fighting)) return;
                if (_position>=work.Length) {
                    _pending=null;
                    var report="TemporaryTimers candidates="+work.Length+" installed="+_applied+" skipped="+_skipped+" scanMs="+_scanMs;
                    if (_applied>0) GD.Print("[Sts2PerfCompatFix] "+report);
                    Diagnostics.EnqueueNote(report);
                    return;
                }
                if (Install(work[_position++],registry)) _applied++; else _skipped++;
            } catch (Exception e) {
                _skipped++;
                Diagnostics.EnqueueNote("TemporaryTimers skip "+e.GetType().Name);
            }
        }

        private static bool Install(Site site, PatchRegistry registry) {
            var method=site.Owner.ResolveMethod(site.Token) as MethodInfo;
            if (!Signature(method) || method.Module!=site.Owner || !Loaded(site.Owner.Assembly) ||
                Harmony.GetPatchInfo(method)!=null || Match(PatchProcessor.GetOriginalInstructions(method))<0) return false;
            string key="TemporaryTimer."+site.Owner.ModuleVersionId.ToString("N")+"."+site.Token.ToString("X");
            var trans=typeof(TemporaryTimers).GetMethod("Rewrite",BindingFlags.Static|BindingFlags.NonPublic);
            return registry.InstallAdapter(key,delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryTranspile(key,method.DeclaringType.FullName+"."+method.Name,method,trans,applied)
                    ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        internal static int Match(IList<CodeInstruction> code) {
            var create=typeof(SceneTree).GetMethod("CreateTimer",new[]{typeof(double),typeof(bool),typeof(bool),typeof(bool)});
            var signal=typeof(SceneTreeTimer).GetEvent("Timeout");
            var add=signal==null ? null : signal.GetAddMethod();
            if (create==null || add==null || create.ReturnType!=typeof(SceneTreeTimer) ||
                Harmony.GetPatchInfo(create)!=null || Harmony.GetPatchInfo(add)!=null) return -1;
            int start=-1, end=-1;
            for (int i=0;i<code.Count;i++) {
                if (code[i].Calls(create)) {
                    if (start>=0 || code[i].opcode!=OpCodes.Callvirt) return -1;
                    start=i;
                } else if (code[i].Calls(add)) {
                    if (end>=0 || code[i].opcode!=OpCodes.Callvirt) return -1;
                    end=i;
                }
            }
            if (start<0 || end<0 || code[start].blocks.Count!=0) return -1;
            if (end==start+2) {
                if (!code[start+1].IsLdarg(1)) return -1;
            } else if (end==start+4) {
                var target=code[start+2].operand as MethodInfo;
                var ctor=code[start+3].operand as ConstructorInfo;
                if (!code[start+1].IsLdloc() || code[start+2].opcode!=OpCodes.Ldftn ||
                    target==null || target.IsStatic || target.ReturnType!=typeof(void) || target.GetParameters().Length!=0 ||
                    code[start+3].opcode!=OpCodes.Newobj || ctor==null || ctor.DeclaringType!=typeof(Action)) return -1;
            } else return -1;
            for (int i=start+1;i<=end;i++) if (code[i].labels.Count!=0 || code[i].blocks.Count!=0) return -1;
            return end;
        }

        private static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions) {
            var code=new List<CodeInstruction>(instructions);
            int end=Match(code);
            if (end>=0) {
                code[end].opcode=OpCodes.Call;
                code[end].operand=typeof(TemporaryTimers).GetMethod("Subscribe",BindingFlags.Static|BindingFlags.NonPublic);
            }
            return code;
        }

        private static void Subscribe(SceneTreeTimer timer, Action action) {
            // No closure or stored timer. Keep the actual delegate, delay, pause
            // policy, exception handling and scheduling order of the caller.
            if (timer==null || action==null || Diagnostics.IsShuttingDown ||
                System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId) {
                timer.Timeout+=action;
                return;
            }
            var key=SceneTreeTimer.SignalName.Timeout;
            var callback=Callable.From(action);
            if (timer.Connect(key,callback,(uint)GodotObject.ConnectFlags.OneShot)!=Error.Ok &&
                !timer.IsConnected(key,callback)) timer.Timeout+=action;
        }
    }
}
