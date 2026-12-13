using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using Label = System.Reflection.Emit.Label;

namespace Sts2PerfCompatFix {
    internal static class SpirePokerRuntimeAdapter {
        private static readonly Dictionary<string, string> TargetBodies = new Dictionary<string, string>(StringComparer.Ordinal) {
            { "MoveNext", "E07AA023E08D807C66451C134CDA9CCB4300F163A274E4F5A196736342FC1986" },
            { "OnNodeRemoved", "8F2E878F96ABCC8E9AD9769DC20D8FCF93B36CB0F492EDB9A19AB656E2F26388" },
            { "Attach", "55A70BC1B03AA7828808F47EBA32E35067646CF3DEEB541C99BADA4E215FA2F5" },
            { "AfterReload", "926F72258798D9B8B771E2FD9FAFAEA07D9DFA09E342D1C093DBED1F5529E6C5" },
            { "<Attach>b__0", "2C85BD5554B089D4AADFBA09DCA13CF0A4C67320613EC675047155F6E4DD58AB" },
            { "<Attach>b__1", "3181086B07636E08F9C0B90E0B6E12EE4BCA3EF5B45D474CE7ECDFA2D61FCB24" },
            { "<Attach>b__2", "815DF2544C6BBB4B42B8243D53257EC758C1BAB1AB0C9528B8DB04C5057568B3" },
            { "<Attach>b__3", "815DF2544C6BBB4B42B8243D53257EC758C1BAB1AB0C9528B8DB04C5057568B3" },
            { "Tick", "4A3CC03C5858B46A83D66161D28B6BA39A27DF218805D04BD161FFEADD7FEEFF" },
        };

        private sealed class CardAttachment {
            public Action<CardModel> Handler;
            public bool Retired;
            public bool RefreshQueued;
        }

        private static readonly ConditionalWeakTable<NCard, CardAttachment> Attachments =
            new ConditionalWeakTable<NCard, CardAttachment>();
        private static readonly ConditionalWeakTable<object, CardAttachment> Callbacks =
            new ConditionalWeakTable<object, CardAttachment>();
        private static readonly WeakReference<ShaderMaterial> IdleMaterial = new WeakReference<ShaderMaterial>(null);
        private static bool _idleGlowWritten;

        private const BindingFlags StaticMethod = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
        private const BindingFlags InstanceMethod = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        internal static void TryInstall(Assembly assembly, PatchRegistry registry) {
            if (!CompatConfig.EnableSpirePokerAdapter || assembly == null || registry == null ||
                registry.CheckRestartRequiredForModReload("SpirePoker", assembly)) return;

            InstallImpactWait(assembly, registry);
            InstallCardFrames(assembly, registry);
            InstallSynergyGlow(assembly, registry);
        }

        internal static void InstallImpactWait(Assembly assembly, PatchRegistry registry) {
            string key = PatchRegistry.BuildModuleKey("SpirePoker.ImpactWait", assembly);
            if (registry.IsAdapterCompleted(key)) return;
            Type playFx = assembly.GetType("SpirePoker.Ui.PlayFx", false);
            MethodInfo wait = playFx == null ? null : playFx.GetMethod("WaitForImpact", StaticMethod, null, new[] { typeof(CardModel) }, null);
            AsyncStateMachineAttribute state = wait == null ? null : wait.GetCustomAttribute<AsyncStateMachineAttribute>();
            MethodInfo moveNext = state == null ? null : state.StateMachineType.GetMethod("MoveNext", InstanceMethod);
            if (moveNext == null || !CanPatch(moveNext, false)) {
                registry.Record(key, "WaitForImpact.MoveNext", HookInstallStatus.Unsupported, "State machine changed or conflicting transpiler");
                return;
            }

            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryTranspile(key, "WaitForImpact.MoveNext", moveNext, Hook("GuardSkippedImpactWait"), applied)
                    ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        internal static IEnumerable<CodeInstruction> GuardSkippedImpactWait(IEnumerable<CodeInstruction> instructions, ILGenerator generator) {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            int wait = FindCall(codes, "GameWait", null);
            if (wait < 2 || wait + 1 >= codes.Count ||
                !Calls(codes[wait + 1], "GetAwaiter", typeof(Task)) ||
                codes[wait - 2].opcode != OpCodes.Blt_S || !(codes[wait - 2].operand is Label)) return codes;

            Label exit = (Label)codes[wait - 2].operand;
            int target = codes.FindIndex(delegate(CodeInstruction ci) { return ci.labels.Contains(exit); });
            if (target <= wait || codes[target].opcode != OpCodes.Ldstr || !Equals(codes[target].operand, "sync") ||
                codes[wait + 1].labels.Count != 0 || codes[wait + 1].blocks.Count != 0) return codes;

            Label awaitTask = generator.DefineLabel();
            codes[wait + 1].labels.Add(awaitTask);
            // A skipped game timer returns an already successful Task. Break to the original log and finally.
            codes.InsertRange(wait + 1, new[] {
                new CodeInstruction(OpCodes.Dup),
                new CodeInstruction(OpCodes.Callvirt, typeof(Task).GetProperty("IsCompletedSuccessfully").GetGetMethod()),
                new CodeInstruction(OpCodes.Brfalse, awaitTask),
                new CodeInstruction(OpCodes.Pop),
                new CodeInstruction(OpCodes.Br, exit)
            });
            return codes;
        }

        private static void InstallCardFrames(Assembly assembly, PatchRegistry registry) {
            string key = PatchRegistry.BuildModuleKey("SpirePoker.CardFrameCallbacks", assembly);
            if (registry.IsAdapterCompleted(key)) return;
            Type frames = assembly.GetType("SpirePoker.Ui.CardFrames", false);
            Type closure = frames == null ? null : frames.GetNestedType("<>c__DisplayClass57_0", BindingFlags.NonPublic);
            MethodInfo attach = frames == null ? null : frames.GetMethod("Attach", StaticMethod);
            MethodInfo remove = frames == null ? null : frames.GetMethod("OnNodeRemoved", StaticMethod);
            MethodInfo reload = frames == null ? null : frames.GetMethod("AfterReload", StaticMethod);
            if (closure == null || !CanPatch(remove, false) || !CanPatch(attach, false) || !CanPatch(reload, false)) {
                registry.Record(key, "CardFrames.Attach/AfterReload", HookInstallStatus.Unsupported, "Card frame layout changed or another transpiler is installed");
                return;
            }

            MethodInfo[] callbacks = new MethodInfo[4];
            for (int i = 0; i < callbacks.Length; i++) {
                callbacks[i] = closure.GetMethod("<Attach>b__" + i, InstanceMethod);
                if (!CanPatch(callbacks[i], false)) {
                    registry.Record(key, "CardFrames.Attach callbacks", HookInstallStatus.Unsupported, "Closure changed or another transpiler is installed");
                    return;
                }
            }

            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryTranspile(key, "CardFrames.Attach", attach, Hook("RewriteAttach"), applied) ||
                    !registry.TryTranspile(key, "CardFrames.AfterReload", reload, Hook("RewriteFrameReload"), applied) ||
                    !registry.TryPatch(key, "CardFrames.OnNodeRemoved", remove, Hook("BeforeNodeRemoved"), null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                for (int i = 0; i < callbacks.Length; i++) {
                    MethodInfo prefix = Hook(i == 0 ? "BeforeDeferredRefresh" : "BeforeAttachmentCallback");
                    if (!registry.TryPatch(key, callbacks[i].Name, callbacks[i], prefix, null, null, applied)) return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });
        }

        internal static IEnumerable<CodeInstruction> RewriteAttach(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            int add = FindCall(codes, "add_ModelChanged", typeof(NCard));
            if (add < 0) return codes;

            // Coalescing and subscription ownership are installed together.
            if (!ReplaceDeferredRecheck(codes)) return codes;
            codes[add].opcode = OpCodes.Call;
            codes[add].operand = Hook("RegisterModelChanged");
            return codes;
        }

        internal static IEnumerable<CodeInstruction> RewriteFrameReload(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            ReplaceDeferredRecheck(codes);
            return codes;
        }

        private static bool ReplaceDeferredRecheck(List<CodeInstruction> codes) {
            int start = -1;
            for (int i = 1; i + 4 < codes.Count; i++) {
                FieldInfo field = codes[i - 1].operand as FieldInfo;
                if (field == null || field.Name != "RecheckLater" || field.FieldType != typeof(Action) ||
                    !Calls(codes[i], "From", typeof(Callable)) || !Calls(codes[i + 3], "Empty", typeof(Array)) ||
                    !Calls(codes[i + 4], "CallDeferred", typeof(Callable))) continue;
                if (start >= 0) return false;
                start = i;
            }
            if (start < 0 || !CanRemove(codes, start + 1, 4)) return false;
            codes[start].opcode = OpCodes.Call;
            codes[start].operand = Hook("QueueRecheck");
            codes.RemoveRange(start + 1, 4);
            return true;
        }

        private static void RegisterModelChanged(NCard card, Action<CardModel> handler) {
            Retire(card);
            CardAttachment record = new CardAttachment { Handler = handler };
            Attachments.Add(card, record);
            Callbacks.Add(handler.Target, record);
            card.ModelChanged += handler;
        }

        private static void BeforeNodeRemoved(Node __0) {
            NCard card = __0 as NCard;
            if (!ReferenceEquals(card, null)) Retire(card);
        }

        private static void Retire(NCard card) {
            CardAttachment record;
            if (!Attachments.TryGetValue(card, out record)) return;
            record.Retired = true;
            Attachments.Remove(card);
            card.ModelChanged -= record.Handler;
        }

        private static void QueueRecheck(Action action) {
            CardAttachment record;
            if (!TryBeginRecheck(action, out record)) return;
            try {
                // Keep the original two-stage deferral. The actual Refresh callback clears the flag.
                Callable.From(action).CallDeferred();
            } catch {
                if (record != null) record.RefreshQueued = false;
                throw;
            }
        }

        private static bool TryBeginRecheck(Action action, out CardAttachment record) {
            record = null;
            if (action == null) return false;
            if (action.Target == null || !Callbacks.TryGetValue(action.Target, out record)) return true;
            if (record.Retired || record.RefreshQueued) return false;
            record.RefreshQueued = true;
            return true;
        }

        private static bool BeforeAttachmentCallback(object __instance) {
            CardAttachment record;
            return !Callbacks.TryGetValue(__instance, out record) || !record.Retired;
        }

        private static bool BeforeDeferredRefresh(object __instance) {
            CardAttachment record;
            if (!Callbacks.TryGetValue(__instance, out record)) return true;
            record.RefreshQueued = false;
            return !record.Retired;
        }

        private static void InstallSynergyGlow(Assembly assembly, PatchRegistry registry) {
            string key = PatchRegistry.BuildModuleKey("SpirePoker.SynergyIdleGlow", assembly);
            if (registry.IsAdapterCompleted(key)) return;
            Type type = assembly.GetType("SpirePoker.Ui.SynergyButton", false);
            MethodInfo tick = type == null ? null : type.GetMethod("Tick", StaticMethod);
            if (!CanPatch(tick, true)) {
                registry.Record(key, "SynergyButton.Tick", HookInstallStatus.Unsupported, "Tick changed or conflicting transpiler");
                return;
            }
            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryTranspile(key, "SynergyButton.Tick[IdleGlow]", tick, Hook("GuardIdleGlow"), applied)
                    ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        internal static IEnumerable<CodeInstruction> GuardIdleGlow(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
            List<int> setters = new List<int>(3);
            for (int i = 0; i < codes.Count; i++) {
                if (Calls(codes[i], "SetShaderParameter", typeof(ShaderMaterial))) setters.Add(i);
            }
            if (setters.Count != 3) return codes;

            int first = setters[0] - 5;
            int glow = setters[1] - 2;
            int ring = setters[1] + 4;
            int last = setters[2];
            if (first < 1 || !codes[first].IsLdloc() || !codes[glow].IsLdloc() || !codes[ring].IsLdloc() ||
                (codes[first - 1].opcode != OpCodes.Brfalse_S && codes[first - 1].opcode != OpCodes.Brfalse) ||
                !(codes[first - 1].operand is Label) || last + 1 >= codes.Count ||
                codes[first].labels.Count != 0 || codes[first].blocks.Count != 0 ||
                !codes[last + 1].labels.Contains((Label)codes[first - 1].operand)) return codes;

            Label skip = (Label)codes[first - 1].operand;
            codes.InsertRange(last + 1, new[] {
                LoadLocal(codes[first]), LoadLocal(codes[glow]), LoadLocal(codes[ring]),
                new CodeInstruction(OpCodes.Call, Hook("RememberIdleGlow"))
            });
            codes.InsertRange(first, new[] {
                LoadLocal(codes[first]), LoadLocal(codes[glow]), LoadLocal(codes[ring]),
                new CodeInstruction(OpCodes.Call, Hook("ShouldSkipIdleGlow")),
                new CodeInstruction(OpCodes.Brtrue, skip)
            });
            // The material-null branch now crosses two new instruction groups.
            codes[first - 1].opcode = OpCodes.Brfalse;
            return codes;
        }

        private static CodeInstruction LoadLocal(CodeInstruction instruction) {
            return new CodeInstruction(instruction.opcode, instruction.operand);
        }

        private static bool GlowIsIdle(float intensity, float pulse) {
            return intensity == 0f && !(pulse >= 0f && pulse < 1f);
        }

        private static bool ShouldSkipIdleGlow(ShaderMaterial material, float intensity, float pulse) {
            ShaderMaterial previous;
            if (_idleGlowWritten && GlowIsIdle(intensity, pulse) && IdleMaterial.TryGetTarget(out previous) &&
                ReferenceEquals(material, previous)) return true;

            _idleGlowWritten = false;
            return false;
        }

        private static void RememberIdleGlow(ShaderMaterial material, float intensity, float pulse) {
            if (!GlowIsIdle(intensity, pulse)) return;
            IdleMaterial.SetTarget(material);
            _idleGlowWritten = true;
        }

        private static bool CanPatch(MethodBase method, bool allowLiteralCache) {
            if (method == null) return false;
            string hash;
            if (!TargetBodies.TryGetValue(method.Name, out hash) || !IlGuardHelper.MatchesBody(method, hash)) return false;
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return true;
            foreach (Patch patch in info.Transpilers) {
                if (!allowLiteralCache || patch.PatchMethod.DeclaringType != typeof(SpirePokerLiteralCacheAdapter)) return false;
            }
            return true;
        }

        private static bool CanRemove(List<CodeInstruction> codes, int start, int count) {
            for (int i = start; i < start + count; i++) {
                if (codes[i].labels.Count != 0 || codes[i].blocks.Count != 0) return false;
            }
            return true;
        }

        private static int FindCall(List<CodeInstruction> codes, string name, Type owner) {
            int match = -1;
            for (int i = 0; i < codes.Count; i++) {
                if (!Calls(codes[i], name, owner)) continue;
                if (match >= 0) return -1;
                match = i;
            }
            return match;
        }

        private static bool Calls(CodeInstruction instruction, string name, Type owner) {
            if (instruction.opcode != OpCodes.Call && instruction.opcode != OpCodes.Callvirt) return false;
            MethodInfo method = instruction.operand as MethodInfo;
            return method != null && method.Name == name && (owner == null || method.DeclaringType == owner);
        }

        private static MethodInfo Hook(string name) {
            return typeof(SpirePokerRuntimeAdapter).GetMethod(name, StaticMethod);
        }
    }
}
