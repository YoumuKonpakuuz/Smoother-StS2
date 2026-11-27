using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    internal struct RegentFrameSafetyStats {
        public bool Installed;
        public string StatusTag;
        public long SkippedDisposed;
        public long CacheEvictions;
        public string FailureReason;
    }

    internal struct RegentMaskSafetyStats {
        public bool Installed;
        public string StatusTag;
        public long SkippedDisposed;
        public long PurgedMaskEntries;
        public string FailureReason;
    }

    internal interface IRegentFrameMaskTestAccessor {
        // CustomFrameRuntime test hooks
        bool TryGetCustomFrameState(object cardNode, out IList<object> snapshots, out IList<object> surfaces);
        void RemoveCustomFrameState(object cardNode);
        void RestoreSnapshotSafe(object snapshot, Func<object, bool> checkValidity, Action onDisposedSkip);
        void FreeSurface(object surfaceNode);

        // FramePatch.ApplyPortraitMask test hooks
        object FindPortraitCanvasGroup(object cardNode);
        bool IsCardVisibilityHidden(object cardNode);
        bool MaskResourceExists(string path);
        object LoadMaskMaterial(string path);
        object ReadCanvasItemMaterial(object item);
        void WriteCanvasItemMaterial(object item, object material);
        bool TryGetMaskState(object cardNode, out object appliedMat, out object beforeMat);
        void SetMaskState(object cardNode, object appliedMat, object beforeMat);
        void RemoveMaskState(object cardNode);
    }

    /// <summary>
    /// Resource-validity safety guards for CustomFrameRuntime.Restore / Textures cache
    /// and FramePatch.ApplyPortraitMask (independent of EnableRegentFontLookup).
    /// Zero normal-card allocation and zero runtime reflection: guards target setters directly via Transpiler.
    /// </summary>
    internal static class RegentFrameMaskSafetyAdapter {
        private const string FrameAdapterName = "RegentCustomFrameSafety";
        private const string MaskAdapterName = "RegentMaskStateSafety";

        private static readonly object LifecycleSync = new object();
        private static IRegentFrameMaskTestAccessor _testAccessor;

        // CustomFrame safety state
        private static bool _cfTerminal;
        private static bool _cfActive;
        private static string _cfStatusTag = "NotInstalled";
        private static string _cfFailureReason;
        private static long _cfSkippedDisposed;

        // MaskState safety state
        private static bool _maskTerminal;
        private static bool _maskActive;
        private static string _maskStatusTag = "NotInstalled";
        private static string _maskFailureReason;
        private static long _maskSkippedDisposed;
        private static long _maskPurgedEntries;

        public static RegentFrameSafetyStats GetFrameSafetyStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentFrameSafetyStats {
                    Installed = _cfActive,
                    StatusTag = _cfStatusTag,
                    SkippedDisposed = Interlocked.Read(ref _cfSkippedDisposed),
                    CacheEvictions = RegentCommon.EvictedCacheTextures,
                    FailureReason = _cfFailureReason
                };
            }
        }

        public static RegentMaskSafetyStats GetMaskSafetyStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentMaskSafetyStats {
                    Installed = _maskActive,
                    StatusTag = _maskStatusTag,
                    SkippedDisposed = Interlocked.Read(ref _maskSkippedDisposed),
                    PurgedMaskEntries = Interlocked.Read(ref _maskPurgedEntries),
                    FailureReason = _maskFailureReason
                };
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _testAccessor = null;

                _cfTerminal = false;
                _cfActive = false;
                _cfStatusTag = "NotInstalled";
                _cfFailureReason = null;

                _maskTerminal = false;
                _maskActive = false;
                _maskStatusTag = "NotInstalled";
                _maskFailureReason = null;
            }
            Interlocked.Exchange(ref _cfSkippedDisposed, 0L);
            Interlocked.Exchange(ref _maskSkippedDisposed, 0L);
            Interlocked.Exchange(ref _maskPurgedEntries, 0L);
        }

        public static bool TryInstall(Assembly regentAssembly, PatchRegistry registry) {
            return TryInstallInternal(
                regentAssembly,
                registry,
                "regentCardsAnimeRework",
                typeof(NCard),
                typeof(Texture2D),
                null,
                null
            );
        }

        internal static bool TryInstallInternal(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type textureType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentFrameMaskTestAccessor testAccessor
        ) {
            if (regentAssembly == null || registry == null || string.IsNullOrEmpty(nsPrefix) || cardType == null || textureType == null) {
                return false;
            }
            if (!CompatConfig.EnableRegentFrameMaskSafety) {
                MarkCfTerminal(false, "Disabled", null);
                MarkMaskTerminal(false, "Disabled", null);
                return false;
            }

            bool any = false;
            if (TryInstallCustomFrameSafety(regentAssembly, registry, nsPrefix, cardType, textureType, instructionReader, testAccessor)) {
                any = true;
            }
            if (TryInstallMaskSafety(regentAssembly, registry, nsPrefix, cardType, instructionReader, testAccessor)) {
                any = true;
            }
            return any;
        }

        private static bool TryInstallCustomFrameSafety(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type textureType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentFrameMaskTestAccessor testAccessor
        ) {
            lock (LifecycleSync) {
                if (_cfTerminal) return false;
            }
            if (registry.CheckRestartRequiredForModReload(FrameAdapterName, regentAssembly)) {
                MarkCfTerminal(false, "RestartRequired", "Mod reload requires restart");
                return false;
            }
            string adapterKey = PatchRegistry.BuildModuleKey(FrameAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type cfType = regentAssembly.GetType(nsPrefix + ".CustomFrameRuntime", false);
            FieldInfo fTextures = cfType != null ? cfType.GetField("Textures", BindingFlags.NonPublic | BindingFlags.Static) : null;
            MethodInfo mRestore = cfType != null ? RegentCommon.ResolveStaticMethod(cfType, "Restore", typeof(void), new Type[] { cardType }) : null;
            MethodInfo mLoad = cfType != null ? RegentCommon.ResolveStaticMethod(cfType, "Load", textureType, new Type[] { typeof(string) }) : null;

            if (cfType == null || fTextures == null || mRestore == null || mLoad == null) {
                RecordCfUnsupported(registry, adapterKey, "CustomFrameRuntime.Members", "Expected CustomFrameRuntime fields or methods missing");
                return false;
            }
            if (RegentCommon.HasAnyHarmonyPatchOnMethod(mRestore) || RegentCommon.HasAnyHarmonyPatchOnMethod(mLoad)) {
                RecordCfUnsupported(registry, adapterKey, "CustomFrameRuntime", "ExternalPatchOnCustomFrame");
                return false;
            }

            List<CodeInstruction> loadIl = null;
            List<CodeInstruction> restoreIl = null;
            try { loadIl = instructionReader != null ? instructionReader(mLoad) : PatchProcessor.GetOriginalInstructions(mLoad); } catch {}
            try { restoreIl = instructionReader != null ? instructionReader(mRestore) : PatchProcessor.GetOriginalInstructions(mRestore); } catch {}

            string reason;
            if (RegentCommon.CountAndRewriteDictTryGet(loadIl, typeof(string), textureType, fTextures, null, out reason) != 1) {
                RecordCfUnsupported(registry, adapterKey, "CustomFrameRuntime.Load", "CustomFrame Textures IL mismatch: " + reason);
                return false;
            }

            MethodInfo setTexSetter = typeof(TextureRect).GetProperty("Texture").GetSetMethod();
            MethodInfo safeCfTex = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeSetCustomFrameTexture", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo setMatSetter = typeof(CanvasItem).GetProperty("Material").GetSetMethod();
            MethodInfo safeCfMat = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeSetCustomFrameMaterial", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preRestore = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeCustomFrameRestorePrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo transRestore = typeof(RegentFrameMaskSafetyAdapter).GetMethod("CustomFrameRestoreTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo transLoad = typeof(RegentFrameMaskSafetyAdapter).GetMethod("CustomFrameLoadTranspiler", BindingFlags.NonPublic | BindingFlags.Static);

            if (setTexSetter == null || safeCfTex == null || setMatSetter == null || safeCfMat == null ||
                preRestore == null || transRestore == null || transLoad == null) {
                RecordCfUnsupported(registry, adapterKey, "CustomFrameRuntime.Hooks", "Internal hook or setter metadata missing");
                return false;
            }

            if (testAccessor == null) {
                int cTex, cMat;
                string setterErr;
                RegentCommon.CountAndRewriteMethodCalls(restoreIl, setTexSetter, safeCfTex, setMatSetter, safeCfMat, null, out cTex, out cMat, out setterErr);
                if (cTex != 1 || cMat != 1) {
                    RecordCfUnsupported(registry, adapterKey, "CustomFrameRuntime.Restore",
                        "Expected 1 set_Texture & 1 set_Material but found (" + cTex + "," + cMat + "): " + setterErr);
                    return false;
                }
            }

            lock (LifecycleSync) {
                if (_testAccessor == null && testAccessor != null) {
                    _testAccessor = testAccessor;
                }
            }
            _cfActive = true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatch(adapterKey, "CustomFrameRuntime.Restore(NullGuard)", mRestore, preRestore, null, null, applied)) return AdapterInstallResult.Failed;
                if (testAccessor == null) {
                    if (!registry.TryTranspile(adapterKey, "CustomFrameRuntime.Restore(SetterGuard)", mRestore, transRestore, applied)) return AdapterInstallResult.Failed;
                }
                if (!registry.TryTranspile(adapterKey, "CustomFrameRuntime.Load(CacheGuard)", mLoad, transLoad, applied)) return AdapterInstallResult.Failed;
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                MarkCfTerminal(true, "Active(Setter+Cache)", null);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] Regent CustomFrameRuntime setter + cache validity guard installed.");
                return true;
            }

            AdapterState st = registry.GetAdapterState(adapterKey);
            MarkCfTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", "Install failed; state=" + st);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] Regent CustomFrameRuntime safety guard inactive (" + st + ").");
            return false;
        }

        private static bool TryInstallMaskSafety(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentFrameMaskTestAccessor testAccessor
        ) {
            lock (LifecycleSync) {
                if (_maskTerminal) return false;
            }
            if (registry.CheckRestartRequiredForModReload(MaskAdapterName, regentAssembly)) {
                MarkMaskTerminal(false, "RestartRequired", "Mod reload requires restart");
                return false;
            }
            string adapterKey = PatchRegistry.BuildModuleKey(MaskAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type framePatch = regentAssembly.GetType(nsPrefix + ".FramePatch", false);
            MethodInfo mApplyMask = framePatch != null ? RegentCommon.ResolveStaticMethod(framePatch, "ApplyPortraitMask", typeof(void), new Type[] { cardType, typeof(bool) }) : null;

            if (framePatch == null || mApplyMask == null) {
                RecordMaskUnsupported(registry, adapterKey, "FramePatch.ApplyPortraitMask", "FramePatch or ApplyPortraitMask missing");
                return false;
            }
            if (RegentCommon.HasAnyHarmonyPatchOnMethod(mApplyMask)) {
                RecordMaskUnsupported(registry, adapterKey, "FramePatch.ApplyPortraitMask", "ExternalPatchOnApplyPortraitMask");
                return false;
            }

            MethodInfo setMatSetter = typeof(CanvasItem).GetProperty("Material").GetSetMethod();
            MethodInfo safeMaskMat = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeSetMaskMaterial", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preMask = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeApplyPortraitMaskPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo transMask = typeof(RegentFrameMaskSafetyAdapter).GetMethod("ApplyPortraitMaskTranspiler", BindingFlags.NonPublic | BindingFlags.Static);

            if (setMatSetter == null || safeMaskMat == null || preMask == null || transMask == null) {
                RecordMaskUnsupported(registry, adapterKey, "FramePatch.Hooks", "Internal mask guard hook or setter missing");
                return false;
            }

            if (testAccessor == null) {
                List<CodeInstruction> maskIl = null;
                try { maskIl = instructionReader != null ? instructionReader(mApplyMask) : PatchProcessor.GetOriginalInstructions(mApplyMask); } catch {}
                int cMat, unused;
                string setterErr;
                RegentCommon.CountAndRewriteMethodCalls(maskIl, setMatSetter, safeMaskMat, null, null, null, out cMat, out unused, out setterErr);
                if (cMat != 2) {
                    RecordMaskUnsupported(registry, adapterKey, "FramePatch.ApplyPortraitMask",
                        "Expected 2 set_Material sites but found " + cMat + ": " + setterErr);
                    return false;
                }
            }

            lock (LifecycleSync) {
                if (_testAccessor == null && testAccessor != null) {
                    _testAccessor = testAccessor;
                }
            }
            _maskActive = true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatch(adapterKey, "FramePatch.ApplyPortraitMask(CardGuard)", mApplyMask, preMask, null, null, applied)) return AdapterInstallResult.Failed;
                if (testAccessor == null) {
                    if (!registry.TryTranspile(adapterKey, "FramePatch.ApplyPortraitMask(SetterGuard)", mApplyMask, transMask, applied)) return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                MarkMaskTerminal(true, "Active(SetterGuard)", null);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] Regent FramePatch.ApplyPortraitMask setter guard installed.");
                return true;
            }

            AdapterState st = registry.GetAdapterState(adapterKey);
            MarkMaskTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", "Install failed; state=" + st);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] Regent FramePatch.ApplyPortraitMask safety guard inactive (" + st + ").");
            return false;
        }

        private static IEnumerable<CodeInstruction> CustomFrameLoadTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            List<CodeInstruction> src = new List<CodeInstruction>(instructions);
            MethodInfo mi = original as MethodInfo;
            if (mi == null || mi.ReturnType == typeof(void)) return src;
            List<CodeInstruction> dst = new List<CodeInstruction>(src.Count + 4);
            string reason;
            if (RegentCommon.CountAndRewriteDictTryGet(src, typeof(string), mi.ReturnType, null, dst, out reason) != 1) {
                return src;
            }
            return dst;
        }

        private static IEnumerable<CodeInstruction> CustomFrameRestoreTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> src = new List<CodeInstruction>(instructions);
            MethodInfo setTexSetter = typeof(TextureRect).GetProperty("Texture").GetSetMethod();
            MethodInfo safeCfTex = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeSetCustomFrameTexture", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo setMatSetter = typeof(CanvasItem).GetProperty("Material").GetSetMethod();
            MethodInfo safeCfMat = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeSetCustomFrameMaterial", BindingFlags.NonPublic | BindingFlags.Static);
            if (setTexSetter == null || safeCfTex == null || setMatSetter == null || safeCfMat == null) return src;

            List<CodeInstruction> dst = new List<CodeInstruction>(src.Count + 4);
            int cTex, cMat;
            string reason;
            RegentCommon.CountAndRewriteMethodCalls(src, setTexSetter, safeCfTex, setMatSetter, safeCfMat, dst, out cTex, out cMat, out reason);
            return (cTex == 1 && cMat == 1) ? dst : src;
        }

        private static IEnumerable<CodeInstruction> ApplyPortraitMaskTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> src = new List<CodeInstruction>(instructions);
            MethodInfo setMatSetter = typeof(CanvasItem).GetProperty("Material").GetSetMethod();
            MethodInfo safeMaskMat = typeof(RegentFrameMaskSafetyAdapter).GetMethod("SafeSetMaskMaterial", BindingFlags.NonPublic | BindingFlags.Static);
            if (setMatSetter == null || safeMaskMat == null) return src;

            List<CodeInstruction> dst = new List<CodeInstruction>(src.Count + 4);
            int cMat, unused;
            string reason;
            RegentCommon.CountAndRewriteMethodCalls(src, setMatSetter, safeMaskMat, null, null, dst, out cMat, out unused, out reason);
            return cMat == 2 ? dst : src;
        }

        private static void SafeSetCustomFrameTexture(TextureRect rect, Texture2D tex) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentFrameMaskSafety || !Volatile.Read(ref _cfActive)) {
                if (rect != null) rect.Texture = tex;
                return;
            }
            RegentCommon.SafeAssignTextureRectTexture(rect, tex, RecordCfDisposedSkip);
        }

        private static void SafeSetCustomFrameMaterial(CanvasItem item, Material mat) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentFrameMaskSafety || !Volatile.Read(ref _cfActive)) {
                if (item != null) item.Material = mat;
                return;
            }
            RegentCommon.SafeAssignCanvasItemMaterial(item, mat, RecordCfDisposedSkip);
        }

        private static void SafeSetMaskMaterial(CanvasItem item, Material mat) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentFrameMaskSafety || !Volatile.Read(ref _maskActive)) {
                if (item != null) item.Material = mat;
                return;
            }
            if (!RegentCommon.SafeAssignCanvasItemMaterial(item, mat, RecordMaskDisposedSkip)) {
                if (item != null && RegentCommon.IsValidObject(item) && mat != null) {
                    Interlocked.Increment(ref _maskPurgedEntries);
                }
            }
        }

        private static bool SafeCustomFrameRestorePrefix(object __0) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentFrameMaskSafety || !Volatile.Read(ref _cfActive)) {
                return true;
            }
            if (__0 == null) return false;

            IRegentFrameMaskTestAccessor acc = _testAccessor;
            if (acc != null) {
                RunTestCustomFrameRestore(__0, acc);
                return false;
            }
            // Production path uses CustomFrameRestoreTranspiler (zero allocation, zero reflection, exact original order).
            return true;
        }

        private static void RunTestCustomFrameRestore(object cardNode, IRegentFrameMaskTestAccessor acc) {
            IList<object> snapshots;
            IList<object> surfaces;
            if (!acc.TryGetCustomFrameState(cardNode, out snapshots, out surfaces)) {
                return;
            }
            if (RegentCommon.IsValidObject(cardNode) && snapshots != null) {
                for (int i = 0; i < snapshots.Count; i++) {
                    acc.RestoreSnapshotSafe(snapshots[i], RegentCommon.IsValidObject, RecordCfDisposedSkip);
                }
            }
            if (surfaces != null) {
                for (int i = 0; i < surfaces.Count; i++) {
                    object s = surfaces[i];
                    if (s != null && RegentCommon.IsValidObject(s)) {
                        acc.FreeSurface(s);
                    }
                }
            }
            acc.RemoveCustomFrameState(cardNode);
        }

        private static bool SafeApplyPortraitMaskPrefix(object __0, bool __1) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentFrameMaskSafety || !Volatile.Read(ref _maskActive)) {
                return true;
            }
            if (__0 == null) return false;

            IRegentFrameMaskTestAccessor acc = _testAccessor;
            if (acc != null) {
                RunTestApplyPortraitMask(__0, __1, acc);
                return false;
            }
            // Guard receiver before ApplyPortraitMask touches FindChild / Visibility; setters are guarded via ApplyPortraitMaskTranspiler.
            return RegentCommon.IsValidObject(__0);
        }

        private static void RunTestApplyPortraitMask(object cardNode, bool ancient, IRegentFrameMaskTestAccessor acc) {
            if (!RegentCommon.IsValidObject(cardNode)) {
                acc.RemoveMaskState(cardNode);
                return;
            }
            object cg = acc.FindPortraitCanvasGroup(cardNode);
            if (cg == null || !RegentCommon.IsValidObject(cg)) {
                acc.RemoveMaskState(cardNode);
                return;
            }
            string path = acc.IsCardVisibilityHidden(cardNode)
                ? "res://scenes/cards/card_canvas_group_mask_material.tres"
                : "res://scenes/cards/card_canvas_group_mask_blur_material.tres";

            if (ancient && acc.MaskResourceExists(path)) {
                object loaded = acc.LoadMaskMaterial(path);
                if (loaded != null && RegentCommon.IsValidObject(loaded)) {
                    object prevApplied, beforeVal;
                    bool has = acc.TryGetMaskState(cardNode, out prevApplied, out beforeVal);
                    object curMat = acc.ReadCanvasItemMaterial(cg);
                    object nextBefore = has ? beforeVal : null;
                    if (curMat != null && !RegentCommon.IsValidObject(curMat)) {
                        RecordMaskDisposedSkip();
                    } else if (!has || prevApplied == null || !object.ReferenceEquals(curMat, prevApplied)) {
                        nextBefore = curMat;
                    }
                    acc.SetMaskState(cardNode, loaded, nextBefore);
                    acc.WriteCanvasItemMaterial(cg, loaded);
                } else if (loaded != null) {
                    RecordMaskDisposedSkip();
                }
                return;
            }

            object appMat, befMat;
            if (acc.TryGetMaskState(cardNode, out appMat, out befMat)) {
                object curMat = acc.ReadCanvasItemMaterial(cg);
                if (curMat != null && !RegentCommon.IsValidObject(curMat)) {
                    RecordMaskDisposedSkip();
                } else if (object.ReferenceEquals(curMat, appMat)) {
                    if (befMat != null && !RegentCommon.IsValidObject(befMat)) {
                        RecordMaskDisposedSkip();
                        Interlocked.Increment(ref _maskPurgedEntries);
                    } else {
                        acc.WriteCanvasItemMaterial(cg, befMat);
                    }
                }
                acc.RemoveMaskState(cardNode);
            }
        }

        private static void RecordCfDisposedSkip() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _cfSkippedDisposed);
            }
            RegentCommon.RecordDisposedSkip();
        }

        private static void RecordMaskDisposedSkip() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _maskSkippedDisposed);
            }
            RegentCommon.RecordDisposedSkip();
        }

        private static void RecordCfUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkCfTerminal(false, "Unsupported", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkCfTerminal(bool active, string statusTag, string reason) {
            lock (LifecycleSync) {
                _cfTerminal = true;
                _cfActive = active;
                _cfStatusTag = statusTag;
                _cfFailureReason = reason;
            }
        }

        private static void RecordMaskUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkMaskTerminal(false, "Unsupported", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkMaskTerminal(bool active, string statusTag, string reason) {
            lock (LifecycleSync) {
                _maskTerminal = true;
                _maskActive = active;
                _maskStatusTag = statusTag;
                _maskFailureReason = reason;
            }
        }
    }
}
