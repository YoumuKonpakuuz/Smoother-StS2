using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    internal sealed class AppliedHarmonyPatch {
        public string AdapterKey;
        public string TargetDesc;
        public MethodBase Original;
        public MethodInfo PatchMethod;
    }

    internal sealed class HarmonyPatchBackend : ITranspilerPatchBackend {
        private readonly Harmony _harmony;

        public HarmonyPatchBackend(Harmony harmony) {
            _harmony = harmony;
        }

        public void Apply(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo finalizer) {
            ApplyWithTranspiler(target, prefix, postfix, null, finalizer);
        }

        public void ApplyWithTranspiler(MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, MethodInfo finalizer) {
            HarmonyMethod hmPre = prefix != null ? new HarmonyMethod(prefix) : null;
            HarmonyMethod hmPost = postfix != null ? new HarmonyMethod(postfix) : null;
            HarmonyMethod hmTrans = transpiler != null ? new HarmonyMethod(transpiler) : null;
            HarmonyMethod hmFin = finalizer != null ? new HarmonyMethod(finalizer) : null;
            _harmony.Patch(target, hmPre, hmPost, hmTrans, hmFin);
        }

        public void Remove(MethodBase target, MethodInfo patchMethod) {
            _harmony.Unpatch(target, patchMethod);
        }
    }

    internal sealed class PatchRegistry {
        private readonly PatchCoordinator _coordinator;

        public PatchRegistry(Harmony harmony) {
            _coordinator = new PatchCoordinator(new HarmonyPatchBackend(harmony));
        }

        public PatchCoordinator Coordinator {
            get { return _coordinator; }
        }

        public static string BuildModuleKey(string adapterName, Assembly asm) {
            return PatchCoordinator.BuildModuleKey(adapterName, asm);
        }

        public void EnqueueAssemblyLoad(Assembly asm) {
            _coordinator.EnqueueAssemblyLoad(asm);
        }

        public List<Assembly> DrainPendingAssemblies() {
            return _coordinator.DrainPendingAssemblies();
        }

        public bool CheckRestartRequiredForModReload(string modName, Assembly asm) {
            return _coordinator.CheckRestartRequiredForModReload(modName, asm);
        }

        public void MarkModAssemblyBound(string modName, Assembly asm) {
            _coordinator.MarkModAssemblyBound(modName, asm);
        }

        public bool IsAdapterCompleted(string adapterKey) {
            return _coordinator.IsAdapterCompleted(adapterKey);
        }

        public AdapterState GetAdapterState(string adapterKey) {
            return _coordinator.GetAdapterState(adapterKey);
        }

        public bool InstallAdapter(string adapterKey, Func<List<AppliedHarmonyPatch>, AdapterInstallResult> installAction) {
            return _coordinator.InstallAdapter(adapterKey, delegate(List<AppliedPatch> innerApplied) {
                List<AppliedHarmonyPatch> list = new List<AppliedHarmonyPatch>();
                try {
                    return installAction(list);
                } finally {
                    for (int i = 0; i < list.Count; i++) {
                        innerApplied.Add(new AppliedPatch {
                            AdapterKey = list[i].AdapterKey,
                            TargetDesc = list[i].TargetDesc,
                            Original = list[i].Original,
                            PatchMethod = list[i].PatchMethod
                        });
                    }
                }
            });
        }

        public bool TryPatchExact(
            string adapterKey,
            string targetDesc,
            MethodBase target,
            bool expectedIsStatic,
            Type expectedReturnType,
            Type[] expectedParamTypes,
            MethodInfo prefix,
            MethodInfo postfix,
            MethodInfo finalizer,
            List<AppliedHarmonyPatch> applied
        ) {
            List<AppliedPatch> temp = applied != null ? new List<AppliedPatch>() : null;
            bool ok = _coordinator.TryPatchExact(adapterKey, targetDesc, target, expectedIsStatic, expectedReturnType, expectedParamTypes, prefix, postfix, finalizer, temp);
            if (ok && applied != null && temp != null) {
                for (int i = 0; i < temp.Count; i++) {
                    applied.Add(new AppliedHarmonyPatch {
                        AdapterKey = temp[i].AdapterKey,
                        TargetDesc = temp[i].TargetDesc,
                        Original = temp[i].Original,
                        PatchMethod = temp[i].PatchMethod
                    });
                }
            }
            return ok;
        }

        public bool TryPatch(
            string adapterKey,
            string targetDesc,
            MethodBase target,
            MethodInfo prefix,
            MethodInfo postfix,
            MethodInfo finalizer,
            List<AppliedHarmonyPatch> applied
        ) {
            List<AppliedPatch> temp = applied != null ? new List<AppliedPatch>() : null;
            bool ok = _coordinator.TryPatch(adapterKey, targetDesc, target, prefix, postfix, finalizer, temp);
            CopyAppliedPatches(ok, temp, applied);
            return ok;
        }

        public bool TryTranspile(
            string adapterKey,
            string targetDesc,
            MethodBase target,
            MethodInfo transpiler,
            List<AppliedHarmonyPatch> applied
        ) {
            List<AppliedPatch> temp = applied != null ? new List<AppliedPatch>() : null;
            bool ok = _coordinator.TryTranspile(adapterKey, targetDesc, target, transpiler, temp);
            CopyAppliedPatches(ok, temp, applied);
            return ok;
        }

        private static void CopyAppliedPatches(bool ok, List<AppliedPatch> temp, List<AppliedHarmonyPatch> applied) {
            if (!ok || applied == null || temp == null) return;
            for (int i = 0; i < temp.Count; i++) {
                applied.Add(new AppliedHarmonyPatch {
                    AdapterKey = temp[i].AdapterKey,
                    TargetDesc = temp[i].TargetDesc,
                    Original = temp[i].Original,
                    PatchMethod = temp[i].PatchMethod
                });
            }
        }

        public void Record(string adapterKey, string targetDesc, HookInstallStatus status, string detail) {
            _coordinator.Record(adapterKey, targetDesc, status, detail);
        }

        public string BuildStatusSummary() {
            return _coordinator.BuildStatusSummary();
        }
    }
}
