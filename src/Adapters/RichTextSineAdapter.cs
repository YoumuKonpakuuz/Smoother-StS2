using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using Godot.Collections;
using Godot.NativeInterop;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.RichTextTags;

namespace Sts2PerfCompatFix {
    internal enum RichTextSinePathOutcome {
        None = 0,
        FastEmpty = 1,
        FastNonEmpty = 2,
        ManagedFallback = 3
    }

    internal struct RichTextSineSelfTestResult {
        public bool Passed;
        public RichTextSinePathOutcome EmptyOutcome;
        public RichTextSinePathOutcome ColorOutcome;
        public RichTextSinePathOutcome HexVisOutcome;
        public RichTextSinePathOutcome VisOnlyOutcome;
        public RichTextSinePathOutcome NamedIntOutcome;
        public string FailureDetail;
    }

    internal struct RichTextSineStats {
        public bool Installed;
        public string StatusTag;
        public long TranspilerApplyCount;
        public long TotalCalls;
        public long FastEmptyHits;
        public long FastNonEmptyHits;
        public long FallbackCalls;
        public string NativeSelfTestState;
        public string FailureReason;
    }

    /// <summary>
    /// Zero-wrapper native lookup bridge replacing CharFXTransform.Env reads inside
    /// RichTextSine._ProcessCustomFX while preserving exact vanilla color and visibility semantics.
    /// </summary>
    public static unsafe class RichTextSineEnvBridge {
        private const ulong CharFxGetEnvCompatibilityHash = 2382534195uL;

        private static long _totalCalls;
        private static long _fastEmptyHits;
        private static long _fastNonEmptyHits;
        private static long _fallbackCalls;

        private static IntPtr _getEnvMethodBind;
        private static int _resolveAttempted;
        private static int _degraded;
        private static string _degradeReason;

        internal static bool IsDegraded {
            get { return Volatile.Read(ref _degraded) != 0; }
        }

        internal static string DegradeReason {
            get { return Volatile.Read(ref _degradeReason); }
        }

        public static void ApplyEnvColorAndVisibility(CharFXTransform charFx) {
            ApplyEnvColorAndVisibilityCore(charFx, CompatConfig.EnableBasicDiagnostics);
        }

        internal static RichTextSinePathOutcome ApplyEnvColorAndVisibilityCore(CharFXTransform charFx, bool trackStats) {
            if (trackStats) {
                Interlocked.Increment(ref _totalCalls);
            }

            if (charFx == null
                || Volatile.Read(ref _degraded) != 0
                || Diagnostics.IsShuttingDown
                || Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) {
                if (trackStats) {
                    Interlocked.Increment(ref _fallbackCalls);
                }
                ApplyEnvManagedFallback(charFx);
                return RichTextSinePathOutcome.ManagedFallback;
            }

            IntPtr mb = EnsureGetEnvMethodBind();
            IntPtr ptr = charFx.NativeInstance;
            if (mb == IntPtr.Zero || ptr == IntPtr.Zero) {
                if (trackStats) {
                    Interlocked.Increment(ref _fallbackCalls);
                }
                ApplyEnvManagedFallback(charFx);
                return RichTextSinePathOutcome.ManagedFallback;
            }

            bool needManagedFallback = false;
            godot_dictionary dict = default(godot_dictionary);
            NativeFuncs.godotsharp_method_bind_ptrcall(mb, ptr, null, &dict);
            try {
                if (!dict.IsAllocated) {
                    needManagedFallback = true;
                } else {
                    int count = NativeFuncs.godotsharp_dictionary_count(ref dict);
                    if (count <= 0) {
                        charFx.Visible = true;
                        if (trackStats) {
                            Interlocked.Increment(ref _fastEmptyHits);
                        }
                        return RichTextSinePathOutcome.FastEmpty;
                    }

                    godot_variant colorKey = RichTextUtil.colorKey.CopyNativeVariant();
                    godot_variant colorVal = default(godot_variant);
                    try {
                        if (NativeFuncs.godotsharp_dictionary_try_get_value(ref dict, colorKey, out colorVal).ToBool()) {
                            charFx.Color = VariantUtils.ConvertToColor(colorVal);
                        }
                    } finally {
                        colorVal.Dispose();
                        colorKey.Dispose();
                    }

                    godot_variant visKey = RichTextUtil.visibleKey.CopyNativeVariant();
                    godot_variant visVal = default(godot_variant);
                    try {
                        bool visible = true;
                        if (NativeFuncs.godotsharp_dictionary_try_get_value(ref dict, visKey, out visVal).ToBool()) {
                            visible = VariantUtils.ConvertToBool(visVal);
                        }
                        charFx.Visible = visible;
                    } finally {
                        visVal.Dispose();
                        visKey.Dispose();
                    }

                    if (trackStats) {
                        Interlocked.Increment(ref _fastNonEmptyHits);
                    }
                    return RichTextSinePathOutcome.FastNonEmpty;
                }
            } finally {
                dict.Dispose();
            }

            if (needManagedFallback) {
                if (trackStats) {
                    Interlocked.Increment(ref _fallbackCalls);
                }
                ApplyEnvManagedFallback(charFx);
            }
            return RichTextSinePathOutcome.ManagedFallback;
        }

        internal static void ApplyEnvManagedFallback(CharFXTransform charFx) {
            Dictionary env = charFx.Env;
            Variant value;
            if (env.TryGetValue(RichTextUtil.colorKey, out value)) {
                charFx.Color = (Color)value;
            }
            charFx.Visible = !env.ContainsKey(RichTextUtil.visibleKey) || (bool)env[RichTextUtil.visibleKey];
        }

        /// <summary>
        /// Pure managed test seam exercising the exact branching, fallback, and diagnostic
        /// counter rules outside a live Godot C++ runtime.
        /// </summary>
        internal static RichTextSinePathOutcome ApplyEnvFromProvider(
            int entryCount,
            Func<bool> tryHasColor,
            Func<Color> getColor,
            Func<bool> tryHasVisible,
            Func<bool> getVisible,
            Action<Color> setColor,
            Action<bool> setVisible,
            Action managedFallback
        ) {
            bool trackStats = CompatConfig.EnableBasicDiagnostics;
            if (trackStats) {
                Interlocked.Increment(ref _totalCalls);
            }

            if (Volatile.Read(ref _degraded) != 0
                || Diagnostics.IsShuttingDown
                || Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId
                || entryCount < 0) {
                if (trackStats) {
                    Interlocked.Increment(ref _fallbackCalls);
                }
                if (managedFallback != null) {
                    managedFallback();
                }
                return RichTextSinePathOutcome.ManagedFallback;
            }

            if (entryCount == 0) {
                setVisible(true);
                if (trackStats) {
                    Interlocked.Increment(ref _fastEmptyHits);
                }
                return RichTextSinePathOutcome.FastEmpty;
            }

            if (tryHasColor != null && tryHasColor()) {
                setColor(getColor());
            }

            bool visible = true;
            if (tryHasVisible != null && tryHasVisible()) {
                visible = getVisible();
            }
            setVisible(visible);

            if (trackStats) {
                Interlocked.Increment(ref _fastNonEmptyHits);
            }
            return RichTextSinePathOutcome.FastNonEmpty;
        }

        private static IntPtr EnsureGetEnvMethodBind() {
            IntPtr cached = Volatile.Read(ref _getEnvMethodBind);
            if (cached != IntPtr.Zero) return cached;
            if (Volatile.Read(ref _degraded) != 0) return IntPtr.Zero;
            if (Interlocked.CompareExchange(ref _resolveAttempted, 1, 0) != 0) {
                return Volatile.Read(ref _getEnvMethodBind);
            }

            godot_string_name classSn = default(godot_string_name);
            godot_string_name methodSn = default(godot_string_name);
            try {
                classSn = NativeFuncs.godotsharp_string_name_new_from_string("CharFXTransform");
                methodSn = NativeFuncs.godotsharp_string_name_new_from_string("get_environment");
                IntPtr mb = NativeFuncs.godotsharp_method_bind_get_method_with_compatibility(
                    classSn,
                    methodSn,
                    CharFxGetEnvCompatibilityHash
                );
                if (mb == IntPtr.Zero) {
                    MarkDegraded("MethodBindZero");
                    return IntPtr.Zero;
                }
                Volatile.Write(ref _getEnvMethodBind, mb);
                return mb;
            } catch (Exception ex) {
                MarkDegraded("MethodBindResolve:" + ex.GetType().Name);
                return IntPtr.Zero;
            } finally {
                methodSn.Dispose();
                classSn.Dispose();
            }
        }

        internal static void MarkDegraded(string reason) {
            Volatile.Write(ref _degradeReason, reason ?? "Degraded");
            Volatile.Write(ref _degraded, 1);
        }

        internal static void ReadCounters(out long total, out long fastEmpty, out long fastNonEmpty, out long fallbacks) {
            total = Interlocked.Read(ref _totalCalls);
            fastEmpty = Interlocked.Read(ref _fastEmptyHits);
            fastNonEmpty = Interlocked.Read(ref _fastNonEmptyHits);
            fallbacks = Interlocked.Read(ref _fallbackCalls);
        }

        internal static void ResetCounters() {
            Interlocked.Exchange(ref _totalCalls, 0);
            Interlocked.Exchange(ref _fastEmptyHits, 0);
            Interlocked.Exchange(ref _fastNonEmptyHits, 0);
            Interlocked.Exchange(ref _fallbackCalls, 0);
        }

        internal static void ResetForTests() {
            ResetCounters();
            Volatile.Write(ref _getEnvMethodBind, IntPtr.Zero);
            Interlocked.Exchange(ref _resolveAttempted, 0);
            Interlocked.Exchange(ref _degraded, 0);
            Volatile.Write(ref _degradeReason, null);
        }
    }

    /// <summary>
    /// Installs an exact IL transpiler on vanilla RichTextSine._ProcessCustomFX replacing only
    /// charFx.Env lookup wrapper allocations after validating exact IL morphology,
    /// method/field signatures, and absence of third-party Harmony patches.
    /// </summary>
    internal static class RichTextSineAdapter {
        private sealed class ResolvedTargets {
            public MethodInfo Target;
            public MethodInfo ShouldTransformText;
            public MethodInfo GetEnv;
            public MethodInfo GetEnvironment;
            public MethodInfo GetElapsedTime;
            public MethodInfo GetRelativeIndex;
            public MethodInfo MathfSin;
            public MethodInfo GetOffset;
            public ConstructorInfo Vector2Ctor;
            public MethodInfo Vector2Add;
            public MethodInfo SetOffset;
            public FieldInfo ColorKeyField;
            public FieldInfo VisibleKeyField;
            public MethodInfo DictTryGetValue;
            public MethodInfo DictContainsKey;
            public MethodInfo DictGetItem;
            public MethodInfo VariantToColor;
            public MethodInfo VariantToBool;
            public MethodInfo SetColor;
            public MethodInfo SetVisible;
            public MethodInfo ReplacementMethod;
        }

        private static readonly object LifecycleSync = new object();

        private static int _armedAtStartup;
        private static int _deferredAttempted;
        private static bool _installed;
        private static bool _inInitialInstall;
        private static string _statusTag = "NotInstalled";
        private static string _failureReason;
        private static string _nativeSelfTestState = "NotRun";
        private static long _transpilerApplyCount;
        private static int _initialApplyCount;

        private static ResolvedTargets _activeTargets;

        private static readonly Action<string> GodotInfoLogAction = GodotInfoLog;
        private static readonly Action<string> GodotWarnLogAction = GodotWarnLog;

        private static Action<string> _infoLog = GodotInfoLogAction;
        private static Action<string> _warnLog = GodotWarnLogAction;

        private static void GodotInfoLog(string msg) {
            try { GD.Print(msg); } catch {}
        }

        private static void GodotWarnLog(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        private static void EmitInfo(string msg) {
            Action<string> logger = Volatile.Read(ref _infoLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        private static void EmitWarn(string msg) {
            Action<string> logger = Volatile.Read(ref _warnLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        public static void ArmDeferredInstall() {
            ArmDeferredInstall(GodotInfoLogAction);
        }

        internal static void ArmDeferredInstall(Action<string> infoLog) {
            if (!CompatConfig.EnableRichTextSineFastPath) {
                Volatile.Write(ref _armedAtStartup, 0);
                if (Volatile.Read(ref _deferredAttempted) == 0 && !_installed) {
                    _statusTag = "NotInstalled";
                }
                return;
            }
            if (Volatile.Read(ref _deferredAttempted) != 0 || _installed) {
                return;
            }
            if (Interlocked.CompareExchange(ref _armedAtStartup, 1, 0) == 0) {
                Volatile.Write(ref _infoLog, infoLog);
                _statusTag = "PendingPostModInit";
                EmitInfo("[Sts2PerfCompatFix] RichTextSine fast-path armed; deferring conflict check, native self-test, and install until mod initialization finishes.");
            }
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            if (registry == null
                || !CompatConfig.EnableRichTextSineFastPath
                || Volatile.Read(ref _armedAtStartup) == 0
                || Volatile.Read(ref _deferredAttempted) != 0) {
                return false;
            }

            if (!DefaultPostModInitReadyCheck()) {
                return false;
            }

            if (Interlocked.CompareExchange(ref _deferredAttempted, 1, 0) != 0) {
                return false;
            }

            return ExecuteDeferredInstallOnce(
                registry,
                null,
                null,
                null,
                GodotInfoLogAction,
                GodotWarnLogAction
            );
        }

        internal static bool TryCompleteDeferredInstall(
            PatchRegistry registry,
            Func<bool> readyCheck,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Func<RichTextSineSelfTestResult> nativeSelfTestRunner,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (registry == null
                || !CompatConfig.EnableRichTextSineFastPath
                || Volatile.Read(ref _armedAtStartup) == 0
                || Volatile.Read(ref _deferredAttempted) != 0) {
                return false;
            }

            bool ready = false;
            try {
                ready = readyCheck != null ? readyCheck() : DefaultPostModInitReadyCheck();
            } catch {
                ready = false;
            }
            if (!ready) {
                return false;
            }

            if (Interlocked.CompareExchange(ref _deferredAttempted, 1, 0) != 0) {
                return false;
            }

            return ExecuteDeferredInstallOnce(
                registry,
                externalPatchChecker,
                instructionReader,
                nativeSelfTestRunner,
                infoLog,
                warnLog
            );
        }

        private static bool ExecuteDeferredInstallOnce(
            PatchRegistry registry,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            Func<RichTextSineSelfTestResult> nativeSelfTestRunner,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            string adapterKey = "RichTextSineEnv:" +
                PatchRegistry.BuildModuleKey("sts2", typeof(RichTextSine).Assembly) + ":" +
                PatchRegistry.BuildModuleKey("GodotSharp", typeof(CharFXTransform).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) {
                return false;
            }

            ResolvedTargets resolved;
            string resolveReason;
            if (!TryResolveTargets(out resolved, out resolveReason)) {
                RecordSkip(registry, adapterKey, resolveReason, true);
                return true;
            }

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            string extReason;
            if (DetectExternalPatches(resolved, checker, out extReason)) {
                RecordSkip(registry, adapterKey, extReason, false);
                return true;
            }

            string morphReason;
            if (!VerifyRichTextSineMorphology(resolved, instructionReader, out morphReason)) {
                RecordSkip(registry, adapterKey, morphReason, true);
                return true;
            }

            RichTextSineSelfTestResult selfTestResult;
            try {
                selfTestResult = nativeSelfTestRunner != null ? nativeSelfTestRunner() : RunDefaultNativeSelfTest();
            } catch (Exception ex) {
                selfTestResult = new RichTextSineSelfTestResult {
                    Passed = false,
                    EmptyOutcome = RichTextSinePathOutcome.None,
                    ColorOutcome = RichTextSinePathOutcome.None,
                    HexVisOutcome = RichTextSinePathOutcome.None,
                    VisOnlyOutcome = RichTextSinePathOutcome.None,
                    NamedIntOutcome = RichTextSinePathOutcome.None,
                    FailureDetail = "SelfTestException:" + ex.GetType().Name + ":" + ex.Message
                };
            }

            string selfTestFailReason;
            bool selfTestOk = ValidateSelfTestResult(selfTestResult, out selfTestFailReason);
            EmitSelfTestNote(selfTestOk, selfTestResult, selfTestFailReason);

            if (!selfTestOk) {
                _nativeSelfTestState = "Failed(" + selfTestFailReason + ")";
                if (!RichTextSineEnvBridge.IsDegraded) {
                    RichTextSineEnvBridge.MarkDegraded("NativeSelfTestFailed:" + selfTestFailReason);
                }
                RecordSkip(registry, adapterKey, "NativeSelfTestFailed:" + selfTestFailReason, true);
                return true;
            }

            _nativeSelfTestState = "Pass";

            MethodInfo transpiler = typeof(RichTextSineAdapter).GetMethod(
                "RichTextSineTranspiler",
                BindingFlags.NonPublic | BindingFlags.Static
            );
            if (transpiler == null) {
                _statusTag = "Failed(TranspilerMissing)";
                _failureReason = "TranspilerMethodMissing";
                registry.Record(adapterKey, "RichTextSine._ProcessCustomFX", HookInstallStatus.Failed, _failureReason);
                EmitWarn("[Sts2PerfCompatFix] RichTextSine fast-path failed (TranspilerMethodMissing); vanilla lookup preserved.");
                return true;
            }

            _activeTargets = resolved;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _failureReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "RichTextSine._ProcessCustomFX", resolved.Target, transpiler, applied)) {
                        if (string.IsNullOrEmpty(_failureReason)) _failureReason = "PatchFailed";
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_failureReason) || _initialApplyCount != 1) {
                        if (string.IsNullOrEmpty(_failureReason)) {
                            _failureReason = "TranspilerDidNotApplyCleanly(count=" + _initialApplyCount + ")";
                        }
                        registry.Record(adapterKey, "RichTextSine._ProcessCustomFX", HookInstallStatus.Unsupported, _failureReason);
                        return AdapterInstallResult.Failed;
                    }

                    _installed = true;
                    _statusTag = "Active(Patched)";
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (ok) {
                EmitInfo("[Sts2PerfCompatFix] RichTextSine zero-wrapper Env fast-path installed (post-mod-init, selfTest=Pass[empty=" +
                    selfTestResult.EmptyOutcome + ",color=" + selfTestResult.ColorOutcome +
                    ",hexVis=" + selfTestResult.HexVisOutcome + ",visOnly=" + selfTestResult.VisOnlyOutcome +
                    ",namedInt=" + selfTestResult.NamedIntOutcome + "], conflictTargets=11).");
            } else {
                if (!_statusTag.StartsWith("Unsupported(", StringComparison.Ordinal) &&
                    !_statusTag.StartsWith("Skipped(", StringComparison.Ordinal)) {
                    _statusTag = "Failed(" + (_failureReason ?? "InstallFailed") + ")";
                }
                EmitWarn("[Sts2PerfCompatFix] RichTextSine fast-path failed (" + (_failureReason ?? "InstallFailed") + "); vanilla lookup preserved.");
            }
            return true;
        }

        private static bool DefaultPostModInitReadyCheck() {
            try {
                if (ModManager.State != ModManagerState.Initialized) {
                    return false;
                }
                return Engine.GetMainLoop() != null;
            } catch {
                return false;
            }
        }

        private static void RecordSkip(PatchRegistry registry, string adapterKey, string reason, bool unsupported) {
            _statusTag = (unsupported ? "Unsupported(" : "Skipped(") + reason + ")";
            _failureReason = reason;
            registry.Record(adapterKey, "RichTextSine._ProcessCustomFX", HookInstallStatus.Unsupported, reason);
            EmitWarn("[Sts2PerfCompatFix] RichTextSine fast-path skipped (" + reason + "); vanilla lookup preserved.");
        }

        private static bool TryResolveTargets(out ResolvedTargets resolved, out string reason) {
            resolved = null;
            reason = null;

            MethodInfo target = typeof(RichTextSine).GetMethod(
                "_ProcessCustomFX",
                BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                new Type[] { typeof(CharFXTransform) },
                null
            );
            MethodInfo shouldTransform = typeof(AbstractMegaRichTextEffect).GetMethod(
                "ShouldTransformText",
                BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                null,
                Type.EmptyTypes,
                null
            );

            PropertyInfo envProp = typeof(CharFXTransform).GetProperty("Env", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getEnv = envProp != null ? envProp.GetGetMethod(true) : null;
            MethodInfo getEnvironment = typeof(CharFXTransform).GetMethod(
                "GetEnvironment",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                Type.EmptyTypes,
                null
            );
            PropertyInfo elapsedProp = typeof(CharFXTransform).GetProperty("ElapsedTime", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getElapsed = elapsedProp != null ? elapsedProp.GetGetMethod(true) : null;
            PropertyInfo relProp = typeof(CharFXTransform).GetProperty("RelativeIndex", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getRel = relProp != null ? relProp.GetGetMethod(true) : null;
            PropertyInfo offsetProp = typeof(CharFXTransform).GetProperty("Offset", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo getOffset = offsetProp != null ? offsetProp.GetGetMethod(true) : null;
            MethodInfo setOffset = offsetProp != null ? offsetProp.GetSetMethod(true) : null;
            PropertyInfo colorProp = typeof(CharFXTransform).GetProperty("Color", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setColor = colorProp != null ? colorProp.GetSetMethod(true) : null;
            PropertyInfo visibleProp = typeof(CharFXTransform).GetProperty("Visible", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo setVisible = visibleProp != null ? visibleProp.GetSetMethod(true) : null;

            MethodInfo mathfSin = typeof(Mathf).GetMethod(
                "Sin",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(float) },
                null
            );
            ConstructorInfo vector2Ctor = typeof(Vector2).GetConstructor(
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(float), typeof(float) },
                null
            );
            MethodInfo vector2Add = typeof(Vector2).GetMethod(
                "op_Addition",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(Vector2), typeof(Vector2) },
                null
            );

            FieldInfo colorKeyField = typeof(RichTextUtil).GetField("colorKey", BindingFlags.Public | BindingFlags.Static);
            FieldInfo visibleKeyField = typeof(RichTextUtil).GetField("visibleKey", BindingFlags.Public | BindingFlags.Static);

            MethodInfo dictTryGetValue = typeof(Dictionary).GetMethod(
                "TryGetValue",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(Variant), typeof(Variant).MakeByRefType() },
                null
            );
            MethodInfo dictContainsKey = typeof(Dictionary).GetMethod(
                "ContainsKey",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(Variant) },
                null
            );
            PropertyInfo dictItemProp = typeof(Dictionary).GetProperty(
                "Item",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                typeof(Variant),
                new Type[] { typeof(Variant) },
                null
            );
            MethodInfo dictGetItem = dictItemProp != null ? dictItemProp.GetGetMethod(true) : null;

            MethodInfo variantToColor = ResolveVariantExplicitConversion(typeof(Color));
            MethodInfo variantToBool = ResolveVariantExplicitConversion(typeof(bool));

            MethodInfo replacement = typeof(RichTextSineEnvBridge).GetMethod(
                "ApplyEnvColorAndVisibility",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(CharFXTransform) },
                null
            );

            if (target == null || target.ReturnType != typeof(bool) || shouldTransform == null
                || getEnv == null || getEnvironment == null || getElapsed == null || getRel == null
                || getOffset == null || setOffset == null || setColor == null || setVisible == null
                || mathfSin == null || vector2Ctor == null || vector2Add == null
                || colorKeyField == null || visibleKeyField == null
                || dictTryGetValue == null || dictContainsKey == null || dictGetItem == null
                || variantToColor == null || variantToBool == null || replacement == null) {
                reason = "TargetMetadataMissing";
                return false;
            }

            resolved = new ResolvedTargets {
                Target = target,
                ShouldTransformText = shouldTransform,
                GetEnv = getEnv,
                GetEnvironment = getEnvironment,
                GetElapsedTime = getElapsed,
                GetRelativeIndex = getRel,
                MathfSin = mathfSin,
                GetOffset = getOffset,
                Vector2Ctor = vector2Ctor,
                Vector2Add = vector2Add,
                SetOffset = setOffset,
                ColorKeyField = colorKeyField,
                VisibleKeyField = visibleKeyField,
                DictTryGetValue = dictTryGetValue,
                DictContainsKey = dictContainsKey,
                DictGetItem = dictGetItem,
                VariantToColor = variantToColor,
                VariantToBool = variantToBool,
                SetColor = setColor,
                SetVisible = setVisible,
                ReplacementMethod = replacement
            };
            return true;
        }

        private static MethodInfo ResolveVariantExplicitConversion(Type returnType) {
            MethodInfo[] methods = typeof(Variant).GetMethods(BindingFlags.Public | BindingFlags.Static);
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (m.Name != "op_Explicit" || m.ReturnType != returnType) continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(Variant)) {
                    return m;
                }
            }
            return null;
        }

        internal static bool DetectExternalPatches(
            Func<MethodBase, bool> checker,
            out string reason
        ) {
            ResolvedTargets resolved;
            string resolveReason;
            if (!TryResolveTargets(out resolved, out resolveReason)) {
                reason = resolveReason;
                return true;
            }
            return DetectExternalPatches(resolved, checker, out reason);
        }

        private static bool DetectExternalPatches(
            ResolvedTargets resolved,
            Func<MethodBase, bool> checker,
            out string reason
        ) {
            reason = null;
            if (checker == null) {
                reason = "PatchCheckerMissing";
                return true;
            }

            MethodBase[] targets = new MethodBase[] {
                resolved.Target,
                resolved.ShouldTransformText,
                resolved.GetEnv,
                resolved.GetEnvironment,
                resolved.SetColor,
                resolved.SetVisible,
                resolved.DictTryGetValue,
                resolved.DictContainsKey,
                resolved.DictGetItem,
                resolved.VariantToColor,
                resolved.VariantToBool
            };
            string[] names = new string[] {
                "RichTextSine._ProcessCustomFX",
                "AbstractMegaRichTextEffect.ShouldTransformText",
                "CharFXTransform.get_Env",
                "CharFXTransform.GetEnvironment",
                "CharFXTransform.set_Color",
                "CharFXTransform.set_Visible",
                "Godot.Collections.Dictionary.TryGetValue",
                "Godot.Collections.Dictionary.ContainsKey",
                "Godot.Collections.Dictionary.get_Item",
                "Godot.Variant.op_Explicit(Color)",
                "Godot.Variant.op_Explicit(bool)"
            };

            for (int i = 0; i < targets.Length; i++) {
                if (targets[i] == null) {
                    reason = "TargetMissing:" + names[i];
                    return true;
                }
                if (checker(targets[i])) {
                    reason = "ExternalPatch:" + names[i];
                    return true;
                }
            }
            return false;
        }

        private static List<CodeInstruction> ReadOriginalInstructions(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            if (reader != null) return reader(method);
            return PatchProcessor.GetOriginalInstructions(method);
        }

        internal static bool VerifyRichTextSineMorphology(
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            ResolvedTargets resolved;
            string resolveReason;
            if (!TryResolveTargets(out resolved, out resolveReason)) {
                reason = resolveReason;
                return false;
            }
            return VerifyRichTextSineMorphology(resolved, instructionReader, out reason);
        }

        private static bool VerifyRichTextSineMorphology(
            ResolvedTargets resolved,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            try {
                List<CodeInstruction> il = ReadOriginalInstructions(resolved.Target, instructionReader);
                return VerifyRichTextSineIlStructure(il, resolved, out reason);
            } catch (Exception ex) {
                reason = "MorphologyCheckException:" + ex.GetType().Name;
                return false;
            }
        }

        private static bool VerifyRichTextSineIlStructure(
            List<CodeInstruction> il,
            ResolvedTargets r,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count != 63) {
                reason = "IlCountMismatch(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            if (IlGuardHelper.CountAllExceptionBlocks(il) != 0) {
                reason = "UnexpectedExceptionBlocks";
                return false;
            }

            if ((il[6].labels != null && il[6].labels.Count > 0)
                || (il[7].labels != null && il[7].labels.Count > 0)) {
                reason = "UnexpectedEnvPrologueLabels";
                return false;
            }

            bool headerOk =
                il[0].opcode == OpCodes.Ldarg_0
                && IlGuardHelper.IsCallTo(il[1], OpCodes.Call, r.ShouldTransformText)
                && IlGuardHelper.IsBranchTo(il, 2, OpCodes.Brtrue_S, OpCodes.Brtrue, 5)
                && il[3].opcode == OpCodes.Ldc_I4_0
                && il[4].opcode == OpCodes.Ret
                && il[5].opcode == OpCodes.Ldarg_1
                && IlGuardHelper.IsCallTo(il[6], OpCodes.Callvirt, r.GetEnv)
                && IlGuardHelper.IsStlocIndex(il[7], 0);

            if (!headerOk) {
                reason = "PrologueStructureMismatch";
                return false;
            }

            bool waveOk =
                il[8].opcode == OpCodes.Ldarg_1
                && IlGuardHelper.IsCallTo(il[9], OpCodes.Callvirt, r.GetElapsedTime)
                && IsDoubleLiteral(il[10], 1.5)
                && il[11].opcode == OpCodes.Mul
                && il[12].opcode == OpCodes.Ldarg_1
                && IlGuardHelper.IsCallTo(il[13], OpCodes.Callvirt, r.GetRelativeIndex)
                && il[14].opcode == OpCodes.Conv_R4
                && IsSingleLiteral(il[15], 0.1f)
                && il[16].opcode == OpCodes.Mul
                && il[17].opcode == OpCodes.Conv_R8
                && il[18].opcode == OpCodes.Add
                && il[19].opcode == OpCodes.Conv_R4
                && IlGuardHelper.IsStlocIndex(il[20], 1)
                && IsSingleLiteral(il[21], 0.8f)
                && IlGuardHelper.IsLdlocIndex(il[22], 1)
                && IsSingleLiteral(il[23], (float)Math.PI)
                && il[24].opcode == OpCodes.Mul
                && IsSingleLiteral(il[25], 2f)
                && il[26].opcode == OpCodes.Mul
                && IsSingleLiteral(il[27], 0.5f)
                && il[28].opcode == OpCodes.Mul
                && IlGuardHelper.IsCallTo(il[29], OpCodes.Call, r.MathfSin)
                && il[30].opcode == OpCodes.Mul
                && IlGuardHelper.IsStlocIndex(il[31], 2)
                && il[32].opcode == OpCodes.Ldarg_1
                && il[33].opcode == OpCodes.Dup
                && IlGuardHelper.IsCallTo(il[34], OpCodes.Callvirt, r.GetOffset)
                && IsSingleLiteral(il[35], 0f)
                && IlGuardHelper.IsLdlocIndex(il[36], 2)
                && IsNewobjCtor(il[37], r.Vector2Ctor)
                && IlGuardHelper.IsCallTo(il[38], OpCodes.Call, r.Vector2Add)
                && IlGuardHelper.IsCallTo(il[39], OpCodes.Callvirt, r.SetOffset);

            if (!waveOk) {
                reason = "WaveOffsetMorphologyMismatch";
                return false;
            }

            bool envTailOk =
                IlGuardHelper.IsLdlocIndex(il[40], 0)
                && IlGuardHelper.IsFieldAccess(il[41], OpCodes.Ldsfld, r.ColorKeyField)
                && IlGuardHelper.IsLdlocaIndex(il[42], 3)
                && IlGuardHelper.IsCallTo(il[43], OpCodes.Callvirt, r.DictTryGetValue)
                && IlGuardHelper.IsBranchTo(il, 44, OpCodes.Brfalse_S, OpCodes.Brfalse, 49)
                && il[45].opcode == OpCodes.Ldarg_1
                && IlGuardHelper.IsLdlocIndex(il[46], 3)
                && IlGuardHelper.IsCallTo(il[47], OpCodes.Call, r.VariantToColor)
                && IlGuardHelper.IsCallTo(il[48], OpCodes.Callvirt, r.SetColor)
                && il[49].opcode == OpCodes.Ldarg_1
                && IlGuardHelper.IsLdlocIndex(il[50], 0)
                && IlGuardHelper.IsFieldAccess(il[51], OpCodes.Ldsfld, r.VisibleKeyField)
                && IlGuardHelper.IsCallTo(il[52], OpCodes.Callvirt, r.DictContainsKey)
                && IlGuardHelper.IsBranchTo(il, 53, OpCodes.Brfalse_S, OpCodes.Brfalse, 59)
                && IlGuardHelper.IsLdlocIndex(il[54], 0)
                && IlGuardHelper.IsFieldAccess(il[55], OpCodes.Ldsfld, r.VisibleKeyField)
                && IlGuardHelper.IsCallTo(il[56], OpCodes.Callvirt, r.DictGetItem)
                && IlGuardHelper.IsCallTo(il[57], OpCodes.Call, r.VariantToBool)
                && IlGuardHelper.IsBranchTo(il, 58, OpCodes.Br_S, OpCodes.Br, 60)
                && il[59].opcode == OpCodes.Ldc_I4_1
                && IlGuardHelper.IsCallTo(il[60], OpCodes.Callvirt, r.SetVisible)
                && il[61].opcode == OpCodes.Ldc_I4_1
                && il[62].opcode == OpCodes.Ret;

            if (!envTailOk) {
                reason = "EnvLookupMorphologyMismatch";
                return false;
            }

            if (HasExternalBranchIntoSlice(il, 41, 60, 40, 60)) {
                reason = "UnexpectedBranchIntoReplacedEnvBlock";
                return false;
            }

            return true;
        }

        private static bool IsSingleLiteral(CodeInstruction ci, float expected) {
            if (ci == null || ci.opcode != OpCodes.Ldc_R4) return false;
            if (ci.operand is float) {
                return Math.Abs((float)ci.operand - expected) < 1e-5f;
            }
            if (ci.operand is double) {
                return Math.Abs((double)ci.operand - expected) < 1e-5;
            }
            return false;
        }

        private static bool IsDoubleLiteral(CodeInstruction ci, double expected) {
            if (ci == null || ci.opcode != OpCodes.Ldc_R8) return false;
            if (ci.operand is double) {
                return Math.Abs((double)ci.operand - expected) < 1e-9;
            }
            if (ci.operand is float) {
                return Math.Abs((float)ci.operand - expected) < 1e-6;
            }
            return false;
        }

        private static bool IsNewobjCtor(CodeInstruction ci, ConstructorInfo target) {
            if (ci == null || target == null || ci.opcode != OpCodes.Newobj) return false;
            ConstructorInfo op = ci.operand as ConstructorInfo;
            if (op == null) return false;
            return ReferenceEquals(op, target) || (op.MetadataToken == target.MetadataToken && op.Module == target.Module);
        }

        private static bool HasExternalBranchIntoSlice(
            List<CodeInstruction> il,
            int innerLabelStart,
            int innerLabelEnd,
            int replacedRangeStart,
            int replacedRangeEnd
        ) {
            HashSet<System.Reflection.Emit.Label> innerLabels = new HashSet<System.Reflection.Emit.Label>();
            for (int i = innerLabelStart; i <= innerLabelEnd; i++) {
                List<System.Reflection.Emit.Label> labels = il[i].labels;
                if (labels == null) continue;
                for (int j = 0; j < labels.Count; j++) {
                    innerLabels.Add(labels[j]);
                }
            }
            if (innerLabels.Count == 0) return false;

            for (int i = 0; i < il.Count; i++) {
                if (i >= replacedRangeStart && i <= replacedRangeEnd) continue;
                object op = il[i].operand;
                if (op is System.Reflection.Emit.Label && innerLabels.Contains((System.Reflection.Emit.Label)op)) {
                    return true;
                }
                System.Reflection.Emit.Label[] switchTargets = op as System.Reflection.Emit.Label[];
                if (switchTargets != null) {
                    for (int k = 0; k < switchTargets.Length; k++) {
                        if (innerLabels.Contains(switchTargets[k])) return true;
                    }
                }
            }
            return false;
        }

        private static IEnumerable<CodeInstruction> RichTextSineTranspiler(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            ResolvedTargets r = _activeTargets;
            if (r == null || r.ReplacementMethod == null) {
                HandleTranspilerFailure("TargetsMissing");
                return original;
            }

            string failReason;
            if (!VerifyRichTextSineIlStructure(original, r, out failReason)) {
                HandleTranspilerFailure(failReason ?? "MorphologyChanged");
                return original;
            }

            List<CodeInstruction> rewritten = new List<CodeInstruction>(original.Count - 21);

            // [0..4]: ShouldTransformText check & early return false
            for (int i = 0; i <= 4; i++) {
                rewritten.Add(new CodeInstruction(original[i]));
            }

            // Skip [5..7] (charFx.Env wrapper acquisition) and move [5].labels to [8]
            CodeInstruction waveEntry = new CodeInstruction(original[8]);
            if (original[5].labels != null && original[5].labels.Count > 0) {
                waveEntry.labels.AddRange(original[5].labels);
            }
            rewritten.Add(waveEntry);

            // [9..39]: unmodified wave offset calculation & charFx.Offset update
            for (int i = 9; i <= 39; i++) {
                rewritten.Add(new CodeInstruction(original[i]));
            }

            // Replace [40..60] with single call to RichTextSineEnvBridge.ApplyEnvColorAndVisibility(charFx)
            CodeInstruction loadArg = new CodeInstruction(OpCodes.Ldarg_1);
            if (original[40].labels != null && original[40].labels.Count > 0) {
                loadArg.labels.AddRange(original[40].labels);
            }
            rewritten.Add(loadArg);
            rewritten.Add(new CodeInstruction(OpCodes.Call, r.ReplacementMethod));

            // [61..62]: ldc.i4.1, ret
            rewritten.Add(new CodeInstruction(original[61]));
            rewritten.Add(new CodeInstruction(original[62]));

            if (_inInitialInstall) {
                _initialApplyCount++;
            }
            Interlocked.Increment(ref _transpilerApplyCount);
            return rewritten;
        }

        private static void HandleTranspilerFailure(string reason) {
            if (_inInitialInstall) {
                _failureReason = reason;
            } else {
                _installed = false;
                _failureReason = reason;
                _statusTag = "Deactivated(" + reason + ")";
                RichTextSineEnvBridge.MarkDegraded("ReTranspile:" + reason);
                EmitWarn("[Sts2PerfCompatFix] RichTextSine fast-path deactivated on re-transpile: " + reason);
                Diagnostics.EnqueueNote("RICHTEXT_SINE_DEACTIVATED reason=" + reason);
            }
        }

        public static RichTextSineStats GetStatsSnapshot() {
            RichTextSineStats stats = new RichTextSineStats();
            stats.Installed = _installed;
            stats.StatusTag = _statusTag;
            stats.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);
            stats.NativeSelfTestState = _nativeSelfTestState;
            stats.FailureReason = _failureReason;
            RichTextSineEnvBridge.ReadCounters(
                out stats.TotalCalls,
                out stats.FastEmptyHits,
                out stats.FastNonEmptyHits,
                out stats.FallbackCalls
            );
            return stats;
        }

        private static RichTextSineSelfTestResult RunDefaultNativeSelfTest() {
            RichTextSineSelfTestResult res = new RichTextSineSelfTestResult();
            string err1 = null;
            string err2 = null;
            string err3 = null;
            string err4 = null;
            string err5 = null;

            bool c1 = RunNativeParityCase(delegate(Dictionary env) { }, out res.EmptyOutcome, out err1, "EmptyEnv");
            bool c2 = false;
            bool c3 = false;
            bool c4 = false;
            bool c5 = false;

            if (c1) {
                c2 = RunNativeParityCase(delegate(Dictionary env) { env[RichTextUtil.colorKey] = Colors.Red; }, out res.ColorOutcome, out err2, "ColorOnly");
            }
            if (c2) {
                c3 = RunNativeParityCase(delegate(Dictionary env) {
                    env[RichTextUtil.colorKey] = "#00ff00";
                    env[RichTextUtil.visibleKey] = false;
                }, out res.HexVisOutcome, out err3, "HexAndHidden");
            }
            if (c3) {
                c4 = RunNativeParityCase(delegate(Dictionary env) { env[RichTextUtil.visibleKey] = true; }, out res.VisOnlyOutcome, out err4, "VisibleOnly");
            }
            if (c4) {
                c5 = RunNativeParityCase(delegate(Dictionary env) {
                    env[RichTextUtil.colorKey] = "gold";
                    env[RichTextUtil.visibleKey] = 0;
                }, out res.NamedIntOutcome, out err5, "NamedColorAndIntFalse");
            }

            res.FailureDetail = err1 ?? err2 ?? err3 ?? err4 ?? err5;
            res.Passed = (res.FailureDetail == null) && c1 && c2 && c3 && c4 && c5;
            return res;
        }

        internal static bool ValidateSelfTestResult(RichTextSineSelfTestResult res, out string reason) {
            reason = null;
            if (RichTextSineEnvBridge.IsDegraded) {
                reason = "BridgeDegraded:" + (RichTextSineEnvBridge.DegradeReason ?? "unknown");
                return false;
            }
            if (!string.IsNullOrEmpty(res.FailureDetail)) {
                reason = res.FailureDetail;
                return false;
            }
            if (!res.Passed) {
                reason = "ParityCaseFailed";
                return false;
            }
            if (res.EmptyOutcome != RichTextSinePathOutcome.FastEmpty
                || res.ColorOutcome != RichTextSinePathOutcome.FastNonEmpty
                || res.HexVisOutcome != RichTextSinePathOutcome.FastNonEmpty
                || res.VisOnlyOutcome != RichTextSinePathOutcome.FastNonEmpty
                || res.NamedIntOutcome != RichTextSinePathOutcome.FastNonEmpty) {
                reason = "NonNativeOutcome(empty=" + res.EmptyOutcome
                    + ",color=" + res.ColorOutcome
                    + ",hexVis=" + res.HexVisOutcome
                    + ",visOnly=" + res.VisOnlyOutcome
                    + ",namedInt=" + res.NamedIntOutcome + ")";
                return false;
            }
            return true;
        }

        private static void EmitSelfTestNote(bool pass, RichTextSineSelfTestResult res, string failReason) {
            string note = string.Format(
                "RICHTEXT_SINE_NATIVE_SELFTEST[pass={0},empty={1},color={2},hexVis={3},visOnly={4},namedInt={5},diag={6}{7}]",
                pass,
                res.EmptyOutcome,
                res.ColorOutcome,
                res.HexVisOutcome,
                res.VisOnlyOutcome,
                res.NamedIntOutcome,
                CompatConfig.EnableBasicDiagnostics,
                failReason != null ? ",err=" + failReason : string.Empty
            );
            Diagnostics.EnqueueNote(note);
        }

        private static bool RunNativeParityCase(
            Action<Dictionary> populateEnv,
            out RichTextSinePathOutcome outcome,
            out string errDetail,
            string caseName
        ) {
            outcome = RichTextSinePathOutcome.None;
            errDetail = null;
            Color sentinelColor = new Color(0.25f, 0.5f, 0.75f, 0.9f);
            CharFXTransform fxFast = new CharFXTransform();
            CharFXTransform fxRef = new CharFXTransform();
            Dictionary envFast = new Dictionary();
            Dictionary envRef = new Dictionary();
            try {
                populateEnv(envFast);
                populateEnv(envRef);

                fxFast.Color = sentinelColor;
                fxFast.Visible = false;
                fxFast.Env = envFast;

                fxRef.Color = sentinelColor;
                fxRef.Visible = false;
                fxRef.Env = envRef;

                outcome = RichTextSineEnvBridge.ApplyEnvColorAndVisibilityCore(fxFast, false);
                RichTextSineEnvBridge.ApplyEnvManagedFallback(fxRef);

                bool match = fxFast.Visible == fxRef.Visible && ColorsClose(fxFast.Color, fxRef.Color);
                if (!match) {
                    errDetail = caseName + "(fastVis=" + fxFast.Visible + "/refVis=" + fxRef.Visible + ",fastCol=" + fxFast.Color + "/refCol=" + fxRef.Color + ",outcome=" + outcome + ")";
                }
                return match;
            } finally {
                envFast.Dispose();
                envRef.Dispose();
                fxFast.Dispose();
                fxRef.Dispose();
            }
        }

        private static bool ColorsClose(Color a, Color b) {
            return Math.Abs(a.R - b.R) < 1e-4f
                && Math.Abs(a.G - b.G) < 1e-4f
                && Math.Abs(a.B - b.B) < 1e-4f
                && Math.Abs(a.A - b.A) < 1e-4f;
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                Volatile.Write(ref _armedAtStartup, 0);
                Volatile.Write(ref _deferredAttempted, 0);
                _installed = false;
                _inInitialInstall = false;
                _statusTag = "NotInstalled";
                _failureReason = null;
                _nativeSelfTestState = "NotRun";
                Interlocked.Exchange(ref _transpilerApplyCount, 0);
                _initialApplyCount = 0;
                _activeTargets = null;
                RichTextSineEnvBridge.ResetForTests();
                Volatile.Write(ref _infoLog, GodotInfoLogAction);
                Volatile.Write(ref _warnLog, GodotWarnLogAction);
            }
        }
    }
}
