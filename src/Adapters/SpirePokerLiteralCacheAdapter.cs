using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    internal struct SpirePokerLiteralCacheStats {
        public bool Installed;
        public string StatusTag;
        public int PatchedMethods;
        public int ExpectedMethods;
        public int RewrittenSites;
        public int ExpectedSites;
        public long FallbackCalls;
        public string FailureReason;
    }

    internal enum SpirePokerLiteralKind : byte {
        StringName = 0,
        NodePath = 1
    }

    internal enum SpirePokerLiteralConsumer : byte {
        ShaderMaterialSetShaderParameter = 0,
        ControlAddThemeFontSizeOverride = 1,
        NodeGetNodeOrNull = 2
    }

    internal sealed class SpirePokerLiteralRule {
        public readonly SpirePokerLiteralKind Kind;
        public readonly string Literal;
        public readonly int Slot;
        public readonly int ExpectedCount;
        public readonly SpirePokerLiteralConsumer Consumer;

        public SpirePokerLiteralRule(
            SpirePokerLiteralKind kind,
            string literal,
            int slot,
            int expectedCount,
            SpirePokerLiteralConsumer consumer
        ) {
            Kind = kind;
            Literal = literal;
            Slot = slot;
            ExpectedCount = expectedCount;
            Consumer = consumer;
        }
    }

    internal sealed class SpirePokerLiteralTargetSpec {
        public readonly string TypeName;
        public readonly string MethodName;
        public readonly string[] ParamTypeNames;
        public readonly SpirePokerLiteralRule[] Rules;

        public SpirePokerLiteralTargetSpec(
            string typeName,
            string methodName,
            string[] paramTypeNames,
            SpirePokerLiteralRule[] rules
        ) {
            TypeName = typeName;
            MethodName = methodName;
            ParamTypeNames = paramTypeNames;
            Rules = rules;
        }
    }

    internal sealed class SpirePokerLiteralConsumerRefs {
        public readonly MethodInfo ShaderSetShaderParameter;
        public readonly MethodInfo ControlAddThemeFontSizeOverride;
        public readonly MethodInfo NodeGetNodeOrNullDef;
        private readonly MethodInfo[] _allowedVariantImplicits;

        public SpirePokerLiteralConsumerRefs(
            MethodInfo shaderSetShaderParameter,
            MethodInfo controlAddThemeFontSizeOverride,
            MethodInfo nodeGetNodeOrNullDef,
            MethodInfo[] allowedVariantImplicits
        ) {
            ShaderSetShaderParameter = shaderSetShaderParameter;
            ControlAddThemeFontSizeOverride = controlAddThemeFontSizeOverride;
            NodeGetNodeOrNullDef = nodeGetNodeOrNullDef;
            _allowedVariantImplicits = allowedVariantImplicits ?? new MethodInfo[0];
        }

        public bool IsAllowedVariantImplicit(MethodInfo m) {
            if (m == null) return false;
            for (int i = 0; i < _allowedVariantImplicits.Length; i++) {
                if (IlGuardHelper.MethodEquals(m, _allowedVariantImplicits[i])) {
                    return true;
                }
            }
            return false;
        }

        public static bool TryResolve(out SpirePokerLiteralConsumerRefs refs, out string reason) {
            refs = null;
            reason = null;

            MethodInfo setShaderParam = typeof(ShaderMaterial).GetMethod(
                "SetShaderParameter",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(StringName), typeof(Variant) },
                null
            );
            MethodInfo addFontSize = typeof(Control).GetMethod(
                "AddThemeFontSizeOverride",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(StringName), typeof(int) },
                null
            );
            MethodInfo getNodeOrNullDef = ResolveNodeGetNodeOrNullDef();

            if (setShaderParam == null || addFontSize == null || getNodeOrNullDef == null) {
                reason = "Required Godot consumer API missing";
                return false;
            }

            List<MethodInfo> variantOps = new List<MethodInfo>();
            MethodInfo[] vMethods = typeof(Variant).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int i = 0; i < vMethods.Length; i++) {
                MethodInfo vm = vMethods[i];
                if (!vm.IsSpecialName || vm.IsGenericMethodDefinition || vm.Name != "op_Implicit" || vm.ReturnType != typeof(Variant)) {
                    continue;
                }
                ParameterInfo[] ps = vm.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType != typeof(StringName) && ps[0].ParameterType != typeof(NodePath)) {
                    variantOps.Add(vm);
                }
            }

            refs = new SpirePokerLiteralConsumerRefs(setShaderParam, addFontSize, getNodeOrNullDef, variantOps.ToArray());
            return true;
        }

        private static MethodInfo ResolveNodeGetNodeOrNullDef() {
            MethodInfo[] methods = typeof(Node).GetMethods(BindingFlags.Public | BindingFlags.Instance);
            MethodInfo match = null;
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (m.Name != "GetNodeOrNull" || !m.IsGenericMethodDefinition) continue;
                Type[] ga = m.GetGenericArguments();
                ParameterInfo[] ps = m.GetParameters();
                if (ga.Length == 1 && ps.Length == 1 && ps[0].ParameterType == typeof(NodePath)) {
                    if (match != null) return null;
                    match = m;
                }
            }
            return match;
        }
    }

    /// <summary>
    /// Shared read-only cache for fixed Godot StringName / NodePath implicit conversions
    /// inside SpirePoker's high-frequency UI polling methods.
    /// </summary>
    public static class SpirePokerLiteralCacheBridge {
        internal static readonly string[] StringNameLiterals = new string[] {
            "tint",       // 0: SynergyButton.Tick
            "glow",       // 1: SynergyButton.Tick
            "ring",       // 2: SynergyButton.Tick
            "font_size"   // 3: RuneBadge.Update
        };

        internal static readonly string[] NodePathLiterals = new string[] {
            "Icon",                 // 0: HandGlow/RedGiantFx/MeteorFx/RuneBadge
            "StarRuneHandGlow",     // 1: HandGlow.Update
            "StarRuneHandHalo",     // 2: HandGlow.Update
            "StarRuneReadyGlint",   // 3: HandGlow.UpdateGlint
            "StarRuneRedGiant",     // 4: RedGiantFx.Update
            "StarRuneMeteorArm",    // 5: MeteorFx.UpdateArm
            "StarRuneMeteorHeat",   // 6: MeteorFx.UpdateHeat
            "StarRuneBadge"         // 7: RuneBadge.Update
        };

        private static StringName[] _snCache;
        private static NodePath[] _npCache;
        private static bool _active;
        private static long _fallbackCalls;

        internal static long FallbackCalls {
            get { return Interlocked.Read(ref _fallbackCalls); }
        }

        internal static void Activate() {
            if (Volatile.Read(ref _snCache) == null) {
                Volatile.Write(ref _snCache, new StringName[StringNameLiterals.Length]);
            }
            if (Volatile.Read(ref _npCache) == null) {
                Volatile.Write(ref _npCache, new NodePath[NodePathLiterals.Length]);
            }
            Volatile.Write(ref _active, true);
        }

        internal static void ShutdownCleanup() {
            Volatile.Write(ref _active, false);
            Volatile.Write(ref _snCache, null);
            Volatile.Write(ref _npCache, null);
        }

        internal static void ResetForTests() {
            ShutdownCleanup();
            Interlocked.Exchange(ref _fallbackCalls, 0);
        }

        public static StringName GetStringName(int slot) {
            if ((uint)slot >= (uint)StringNameLiterals.Length) {
                throw new ArgumentOutOfRangeException("slot");
            }
            if (Volatile.Read(ref _active) &&
                !Diagnostics.IsShuttingDown &&
                Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                StringName[] arr = Volatile.Read(ref _snCache);
                if (arr != null) {
                    StringName cached = arr[slot];
                    if (cached != null) return cached;
                    if (Engine.GetMainLoop() is SceneTree) {
                        cached = new StringName(StringNameLiterals[slot]);
                        arr[slot] = cached;
                        return cached;
                    }
                }
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _fallbackCalls);
            }
            return new StringName(StringNameLiterals[slot]);
        }

        public static NodePath GetNodePath(int slot) {
            if ((uint)slot >= (uint)NodePathLiterals.Length) {
                throw new ArgumentOutOfRangeException("slot");
            }
            if (Volatile.Read(ref _active) &&
                !Diagnostics.IsShuttingDown &&
                Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                NodePath[] arr = Volatile.Read(ref _npCache);
                if (arr != null) {
                    NodePath cached = arr[slot];
                    if (cached != null) return cached;
                    if (Engine.GetMainLoop() is SceneTree) {
                        cached = new NodePath(NodePathLiterals[slot]);
                        arr[slot] = cached;
                        return cached;
                    }
                }
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _fallbackCalls);
            }
            return new NodePath(NodePathLiterals[slot]);
        }
    }

    /// <summary>
    /// Narrow operand-level Harmony transpiler for SpirePoker's 7 verified UI polling methods.
    /// Verifies expected literal counts and exact Godot consumer APIs pre-install and on every
    /// Harmony re-composition, passthrough-skipping safely if another mod alters the method IL.
    /// </summary>
    internal static class SpirePokerLiteralCacheAdapter {
        private const string AdapterName = "SpirePoker.LiteralCache";
        private static readonly object LifecycleSync = new object();

        private static readonly SpirePokerLiteralTargetSpec[] TargetSpecs = new SpirePokerLiteralTargetSpec[] {
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.SynergyButton",
                "Tick",
                new string[0],
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "tint", 0, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "glow", 1, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "ring", 2, 1, SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter)
                }
            ),
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.HandGlow",
                "Update",
                new string[] { "MegaCrit.Sts2.Core.Nodes.Cards.NCard", "System.Boolean" },
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneHandGlow", 1, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneHandHalo", 2, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
                }
            ),
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.HandGlow",
                "UpdateGlint",
                new string[] { "MegaCrit.Sts2.Core.Nodes.Cards.NCard", "SpirePoker.Core.ReadyLook", "System.Boolean" },
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneReadyGlint", 3, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
                }
            ),
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.RedGiantFx",
                "Update",
                new string[] { "MegaCrit.Sts2.Core.Nodes.Cards.NCard", "System.Boolean" },
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneRedGiant", 4, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
                }
            ),
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.MeteorFx",
                "UpdateArm",
                new string[] {
                    "MegaCrit.Sts2.Core.Nodes.Cards.NCard",
                    "MegaCrit.Sts2.Core.Models.CardModel",
                    "SpirePoker.Content.Runes.MeteorShowerRune",
                    "System.Boolean",
                    "System.Single"
                },
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneMeteorArm", 5, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
                }
            ),
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.MeteorFx",
                "UpdateHeat",
                new string[] {
                    "MegaCrit.Sts2.Core.Nodes.Cards.NCard",
                    "MegaCrit.Sts2.Core.Models.CardModel",
                    "SpirePoker.Content.Runes.MeteorShowerRune",
                    "System.Boolean",
                    "System.Single"
                },
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneMeteorHeat", 6, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull)
                }
            ),
            new SpirePokerLiteralTargetSpec(
                "SpirePoker.Ui.RuneBadge",
                "Update",
                new string[] { "MegaCrit.Sts2.Core.Nodes.Cards.NCard", "System.Boolean" },
                new SpirePokerLiteralRule[] {
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "Icon", 0, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.NodePath, "StarRuneBadge", 7, 1, SpirePokerLiteralConsumer.NodeGetNodeOrNull),
                    new SpirePokerLiteralRule(SpirePokerLiteralKind.StringName, "font_size", 3, 1, SpirePokerLiteralConsumer.ControlAddThemeFontSizeOverride)
                }
            )
        };

        private static readonly int TotalExpectedSites = ComputeExpectedSites(TargetSpecs);

        private static SpirePokerLiteralTargetSpec[] _activeSpecs = TargetSpecs;
        private static MethodInfo[] _activeMethods;
        private static int[] _methodExpectedCounts;
        private static int[] _methodRewrittenCounts;
        private static string[] _methodSkippedReasons;
        private static SpirePokerLiteralConsumerRefs _consumerRefs;
        private static MethodInfo _snImplicit;
        private static MethodInfo _npImplicit;
        private static MethodInfo _snGetter;
        private static MethodInfo _npGetter;
        private static int _expectedMethods = TargetSpecs.Length;
        private static int _expectedSites = TotalExpectedSites;
        private static int _patchedMethods;
        private static int _rewrittenSites;
        private static string _statusTag = "NotInstalled";
        private static string _failureReason;
        private static bool _inInitialInstall;
        private static string _initialFailureReason;

        private static int ComputeExpectedSites(SpirePokerLiteralTargetSpec[] specs) {
            if (specs == null) return 0;
            int sum = 0;
            for (int i = 0; i < specs.Length; i++) {
                sum += ComputeRuleExpectedCount(specs[i].Rules);
            }
            return sum;
        }

        private static int ComputeRuleExpectedCount(SpirePokerLiteralRule[] rules) {
            if (rules == null) return 0;
            int sum = 0;
            for (int j = 0; j < rules.Length; j++) {
                sum += rules[j].ExpectedCount;
            }
            return sum;
        }

        public static SpirePokerLiteralCacheStats GetStatsSnapshot() {
            lock (LifecycleSync) {
                return new SpirePokerLiteralCacheStats {
                    Installed = _patchedMethods > 0,
                    StatusTag = _statusTag,
                    PatchedMethods = _patchedMethods,
                    ExpectedMethods = _expectedMethods,
                    RewrittenSites = _rewrittenSites,
                    ExpectedSites = _expectedSites,
                    FallbackCalls = SpirePokerLiteralCacheBridge.FallbackCalls,
                    FailureReason = _failureReason
                };
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _activeSpecs = TargetSpecs;
                _activeMethods = null;
                _methodExpectedCounts = null;
                _methodRewrittenCounts = null;
                _methodSkippedReasons = null;
                _consumerRefs = null;
                _snImplicit = null;
                _npImplicit = null;
                _snGetter = null;
                _npGetter = null;
                _expectedMethods = TargetSpecs.Length;
                _expectedSites = TotalExpectedSites;
                _patchedMethods = 0;
                _rewrittenSites = 0;
                _statusTag = "NotInstalled";
                _failureReason = null;
                _inInitialInstall = false;
                _initialFailureReason = null;
            }
            SpirePokerLiteralCacheBridge.ResetForTests();
        }

        public static void TryInstall(Assembly spAsm, PatchRegistry registry) {
            if (!CompatConfig.EnableSpirePokerAdapter || spAsm == null || registry == null) return;
            SpirePokerLiteralConsumerRefs consumerRefs;
            string consumerErr;
            if (!SpirePokerLiteralConsumerRefs.TryResolve(out consumerRefs, out consumerErr)) {
                string adapterKey = PatchRegistry.BuildModuleKey(AdapterName, spAsm);
                RecordFailure(registry, adapterKey, AdapterName, TargetSpecs.Length, TotalExpectedSites, HookInstallStatus.Unsupported, consumerErr);
                return;
            }
            TryInstallSpecs(spAsm, registry, AdapterName, TargetSpecs, consumerRefs);
        }

        internal static void TryInstallSpecs(
            Assembly targetAsm,
            PatchRegistry registry,
            string adapterName,
            SpirePokerLiteralTargetSpec[] specs,
            SpirePokerLiteralConsumerRefs consumerRefs
        ) {
            if (targetAsm == null || registry == null || specs == null || specs.Length == 0) return;
            if (registry.CheckRestartRequiredForModReload(adapterName, targetAsm)) {
                return;
            }

            string adapterKey = PatchRegistry.BuildModuleKey(adapterName, targetAsm);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            int specExpectedSites = ComputeExpectedSites(specs);

            MethodInfo snImp = ResolveImplicitStringOperator(typeof(StringName));
            MethodInfo npImp = ResolveImplicitStringOperator(typeof(NodePath));
            MethodInfo snGet = typeof(SpirePokerLiteralCacheBridge).GetMethod("GetStringName", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(int) }, null);
            MethodInfo npGet = typeof(SpirePokerLiteralCacheBridge).GetMethod("GetNodePath", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(int) }, null);

            if (snImp == null || npImp == null || snGet == null || npGet == null || consumerRefs == null) {
                RecordFailure(registry, adapterKey, adapterName, specs.Length, specExpectedSites, HookInstallStatus.Unsupported, "Required StringName/NodePath implicit operator, consumer API, or bridge getter missing");
                return;
            }

            MethodInfo[] resolvedMethods = new MethodInfo[specs.Length];
            int[] expectedCounts = new int[specs.Length];
            for (int i = 0; i < specs.Length; i++) {
                string err;
                MethodInfo m = ResolveTargetMethod(targetAsm, specs[i], out err);
                if (m == null) {
                    RecordFailure(registry, adapterKey, specs[i].TypeName + "." + specs[i].MethodName, specs.Length, specExpectedSites, HookInstallStatus.Unsupported, err ?? "Method missing");
                    return;
                }
                resolvedMethods[i] = m;
                expectedCounts[i] = ComputeRuleExpectedCount(specs[i].Rules);

                // Pre-install verification against original method IL (counts + consumers + branch labels).
                List<CodeInstruction> origIl;
                try {
                    origIl = PatchProcessor.GetOriginalInstructions(m);
                } catch (Exception ex) {
                    RecordFailure(registry, adapterKey, specs[i].TypeName + "." + specs[i].MethodName, specs.Length, specExpectedSites, HookInstallStatus.Unsupported, "Pre-install IL read failed: " + ex.GetType().Name);
                    return;
                }

                List<CodeInstruction> dummyOut;
                int verifiedCount;
                string preErr;
                if (!TryRewriteLiteralInstructions(origIl, specs[i].Rules, snImp, npImp, snGet, npGet, consumerRefs, false, out dummyOut, out verifiedCount, out preErr)
                    || verifiedCount != expectedCounts[i]) {
                    RecordFailure(
                        registry,
                        adapterKey,
                        specs[i].TypeName + "." + specs[i].MethodName,
                        specs.Length,
                        specExpectedSites,
                        HookInstallStatus.Unsupported,
                        "Pre-install IL check failed: " + (preErr ?? "count mismatch")
                    );
                    return;
                }
            }

            MethodInfo transpiler = typeof(SpirePokerLiteralCacheAdapter).GetMethod("SharedLiteralTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            if (transpiler == null) {
                RecordFailure(registry, adapterKey, adapterName, specs.Length, specExpectedSites, HookInstallStatus.Failed, "SharedLiteralTranspiler missing");
                return;
            }

            lock (LifecycleSync) {
                _activeSpecs = specs;
                _activeMethods = resolvedMethods;
                _methodExpectedCounts = expectedCounts;
                _methodRewrittenCounts = new int[specs.Length];
                _methodSkippedReasons = new string[specs.Length];
                _consumerRefs = consumerRefs;
                _snImplicit = snImp;
                _npImplicit = npImp;
                _snGetter = snGet;
                _npGetter = npGet;
                _expectedMethods = specs.Length;
                _expectedSites = specExpectedSites;
                _patchedMethods = 0;
                _rewrittenSites = 0;
                _statusTag = "Installing";
                _failureReason = null;
                _inInitialInstall = true;
                _initialFailureReason = null;
            }

            SpirePokerLiteralCacheBridge.Activate();

            bool ok;
            try {
                ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                    for (int i = 0; i < resolvedMethods.Length; i++) {
                        MethodInfo target = resolvedMethods[i];
                        string desc = specs[i].TypeName + "." + specs[i].MethodName + "[LiteralCache]";
                        if (!registry.TryTranspile(adapterKey, desc, target, transpiler, applied)) {
                            return AdapterInstallResult.Failed;
                        }
                        lock (LifecycleSync) {
                            if (!string.IsNullOrEmpty(_initialFailureReason) || _methodRewrittenCounts[i] != expectedCounts[i]) {
                                return AdapterInstallResult.Failed;
                            }
                        }
                    }
                    return AdapterInstallResult.Completed;
                });
            } finally {
                lock (LifecycleSync) {
                    _inInitialInstall = false;
                }
            }

            AdapterState regState = registry.GetAdapterState(adapterKey);
            string logInfo = null;
            string logWarn = null;
            lock (LifecycleSync) {
                if (ok) {
                    RecomputeActiveSummaryLocked(regState);
                    logInfo = "[Sts2PerfCompatFix] SpirePoker literal cache installed (methods=" + _patchedMethods + "/" + _expectedMethods + ", sites=" + _rewrittenSites + "/" + _expectedSites + ").";
                } else {
                    for (int i = 0; i < _methodRewrittenCounts.Length; i++) {
                        _methodRewrittenCounts[i] = 0;
                    }
                    _patchedMethods = 0;
                    _rewrittenSites = 0;
                    if (!string.IsNullOrEmpty(_initialFailureReason)) {
                        _failureReason = _initialFailureReason;
                    } else if (string.IsNullOrEmpty(_failureReason)) {
                        _failureReason = "Transpiler validation failed; adapter state=" + regState;
                    }
                    _statusTag = FormatFailureStateTag(regState);
                    SpirePokerLiteralCacheBridge.ShutdownCleanup();
                    logWarn = "[Sts2PerfCompatFix] SpirePoker literal cache not active (" + _statusTag + "): " + _failureReason;
                }
            }
            if (logInfo != null) EmitInfo(logInfo);
            if (logWarn != null) EmitWarn(logWarn);
        }

        internal static bool SuppressGodotLogForTests = false;

        private static void EmitInfo(string msg) {
            if (SuppressGodotLogForTests) return;
            try { GD.Print(msg); } catch {}
        }

        private static void EmitWarn(string msg) {
            if (SuppressGodotLogForTests) return;
            try { GD.PushWarning(msg); } catch {}
        }

        private static string FormatFailureStateTag(AdapterState regState) {
            if (regState == AdapterState.RolledBack) return "RolledBack";
            if (regState == AdapterState.Failed) return "Failed";
            return regState.ToString();
        }

        private static void RecomputeActiveSummaryLocked(AdapterState regState) {
            int patched = 0;
            int sites = 0;
            int skipped = 0;
            string firstSkip = null;
            if (_methodRewrittenCounts != null) {
                for (int i = 0; i < _methodRewrittenCounts.Length; i++) {
                    if (_methodRewrittenCounts[i] > 0 && string.IsNullOrEmpty(_methodSkippedReasons[i])) {
                        patched++;
                        sites += _methodRewrittenCounts[i];
                    } else if (!string.IsNullOrEmpty(_methodSkippedReasons[i])) {
                        skipped++;
                        if (firstSkip == null) firstSkip = _methodSkippedReasons[i];
                    }
                }
            }
            _patchedMethods = patched;
            _rewrittenSites = sites;

            if (regState == AdapterState.RolledBack || regState == AdapterState.Failed) {
                _statusTag = FormatFailureStateTag(regState);
                return;
            }

            if (patched == _expectedMethods && sites == _expectedSites && skipped == 0) {
                _statusTag = "Active";
                _failureReason = null;
            } else if (patched > 0) {
                _statusTag = "Partial(Skipped:" + skipped + ")";
                _failureReason = firstSkip;
            } else {
                _statusTag = "SkippedAll";
                _failureReason = firstSkip ?? "All target methods skipped on Harmony re-composition";
            }
        }

        private static void RecordFailure(
            PatchRegistry registry,
            string adapterKey,
            string targetDesc,
            int expectedMethods,
            int expectedSites,
            HookInstallStatus status,
            string reason
        ) {
            lock (LifecycleSync) {
                _expectedMethods = expectedMethods;
                _expectedSites = expectedSites;
                _patchedMethods = 0;
                _rewrittenSites = 0;
                _statusTag = status == HookInstallStatus.Unsupported ? "Unsupported" : "Failed";
                _failureReason = reason;
            }
            registry.Record(adapterKey, targetDesc, status, reason);
        }

        internal static MethodInfo ResolveImplicitStringOperator(Type targetType) {
            if (targetType == null) return null;
            MethodInfo[] methods = targetType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
            MethodInfo match = null;
            for (int i = 0; i < methods.Length; i++) {
                MethodInfo m = methods[i];
                if (!m.IsSpecialName || m.IsGenericMethodDefinition || m.Name != "op_Implicit" || m.ReturnType != targetType) {
                    continue;
                }
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length == 1 && ps[0].ParameterType == typeof(string)) {
                    if (match != null) return null;
                    match = m;
                }
            }
            return match;
        }

        private static MethodInfo ResolveTargetMethod(Assembly spAsm, SpirePokerLiteralTargetSpec spec, out string err) {
            err = null;
            Type decl = spAsm.GetType(spec.TypeName, false);
            if (decl == null) {
                err = "Type missing: " + spec.TypeName;
                return null;
            }
            Type[] paramTypes = new Type[spec.ParamTypeNames.Length];
            for (int i = 0; i < spec.ParamTypeNames.Length; i++) {
                Type pt = ResolveKnownType(spAsm, spec.ParamTypeNames[i]);
                if (pt == null) {
                    err = "Parameter type missing: " + spec.ParamTypeNames[i];
                    return null;
                }
                paramTypes[i] = pt;
            }
            return MethodLookup.ResolveNonGenericMethodExact(
                decl,
                spec.MethodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                typeof(void),
                paramTypes,
                out err
            );
        }

        private static Type ResolveKnownType(Assembly spAsm, string fullName) {
            if (fullName == "System.Boolean") return typeof(bool);
            if (fullName == "System.Single") return typeof(float);
            if (fullName == "Godot.ShaderMaterial") return typeof(ShaderMaterial);
            if (fullName == "Godot.Node") return typeof(Node);
            if (fullName == "MegaCrit.Sts2.Core.Nodes.Cards.NCard") return typeof(NCard);
            if (fullName == "MegaCrit.Sts2.Core.Models.CardModel") return typeof(CardModel);
            return spAsm.GetType(fullName, false);
        }

        private static IEnumerable<CodeInstruction> SharedLiteralTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            List<CodeInstruction> incoming = new List<CodeInstruction>(instructions);
            int specIdx = -1;
            SpirePokerLiteralTargetSpec spec = null;
            MethodInfo snImp, npImp, snGet, npGet;
            SpirePokerLiteralConsumerRefs consumerRefs;
            bool inInitial;

            lock (LifecycleSync) {
                snImp = _snImplicit;
                npImp = _npImplicit;
                snGet = _snGetter;
                npGet = _npGetter;
                consumerRefs = _consumerRefs;
                inInitial = _inInitialInstall;
                MethodInfo origMi = original as MethodInfo;
                if (_activeMethods != null && _activeSpecs != null && origMi != null) {
                    for (int i = 0; i < _activeMethods.Length; i++) {
                        if (IlGuardHelper.MethodEquals(_activeMethods[i], origMi)) {
                            specIdx = i;
                            spec = _activeSpecs[i];
                            break;
                        }
                    }
                }
            }

            if (specIdx < 0 || spec == null || consumerRefs == null) {
                lock (LifecycleSync) {
                    if (inInitial && string.IsNullOrEmpty(_initialFailureReason)) {
                        _initialFailureReason = "Unregistered target passed to SharedLiteralTranspiler: " + (original != null ? original.Name : "<null>");
                    }
                }
                return incoming;
            }

            List<CodeInstruction> rewritten;
            int rewrittenCount;
            string reason;
            bool ok = TryRewriteLiteralInstructions(
                incoming,
                spec.Rules,
                snImp,
                npImp,
                snGet,
                npGet,
                consumerRefs,
                true,
                out rewritten,
                out rewrittenCount,
                out reason
            );

            if (!ok) {
                string fullMethod = spec.TypeName + "." + spec.MethodName;
                string skipMsg = fullMethod + ": " + reason;
                lock (LifecycleSync) {
                    if (_methodRewrittenCounts != null && specIdx < _methodRewrittenCounts.Length) {
                        _methodRewrittenCounts[specIdx] = 0;
                        _methodSkippedReasons[specIdx] = skipMsg;
                    }
                    if (_inInitialInstall) {
                        if (string.IsNullOrEmpty(_initialFailureReason)) {
                            _initialFailureReason = skipMsg;
                        }
                    } else {
                        RecomputeActiveSummaryLocked(AdapterState.Completed);
                    }
                }
                if (!inInitial) {
                    EmitWarn("[Sts2PerfCompatFix] SpirePoker literal cache skipped " + fullMethod + " during Harmony re-composition: " + reason);
                    Diagnostics.EnqueueNote("SPIREPOKER_LITCACHE_SKIPPED method=" + fullMethod + " reason=" + reason);
                }
                // Return exact unmodified incoming instructions so sibling/later Harmony transpilers succeed.
                return incoming;
            }

            lock (LifecycleSync) {
                if (_methodRewrittenCounts != null && specIdx < _methodRewrittenCounts.Length) {
                    _methodRewrittenCounts[specIdx] = rewrittenCount;
                    _methodSkippedReasons[specIdx] = null;
                }
                if (!_inInitialInstall) {
                    RecomputeActiveSummaryLocked(AdapterState.Completed);
                }
            }
            return rewritten;
        }

        internal static List<CodeInstruction> RewriteLiteralInstructions(
            IEnumerable<CodeInstruction> instructions,
            SpirePokerLiteralRule[] rules,
            MethodInfo snImplicit,
            MethodInfo npImplicit,
            MethodInfo snGetter,
            MethodInfo npGetter,
            SpirePokerLiteralConsumerRefs consumerRefs
        ) {
            List<CodeInstruction> output;
            int rewrittenCount;
            string reason;
            if (!TryRewriteLiteralInstructions(instructions, rules, snImplicit, npImplicit, snGetter, npGetCompat(npGetter), consumerRefs, true, out output, out rewrittenCount, out reason)) {
                throw new InvalidOperationException(reason);
            }
            return output;
        }

        private static MethodInfo npGetCompat(MethodInfo npGetter) {
            return npGetter;
        }

        internal static bool TryRewriteLiteralInstructions(
            IEnumerable<CodeInstruction> instructions,
            SpirePokerLiteralRule[] rules,
            MethodInfo snImplicit,
            MethodInfo npImplicit,
            MethodInfo snGetter,
            MethodInfo npGetter,
            SpirePokerLiteralConsumerRefs consumerRefs,
            bool mutate,
            out List<CodeInstruction> output,
            out int totalMatchedSites,
            out string failureReason
        ) {
            output = null;
            totalMatchedSites = 0;
            failureReason = null;

            if (instructions == null) {
                failureReason = "Null instruction sequence";
                return false;
            }
            if (rules == null || rules.Length == 0) {
                failureReason = "Empty rule table";
                return false;
            }
            if (snImplicit == null || npImplicit == null || snGetter == null || npGetter == null || consumerRefs == null) {
                failureReason = "Operator, getter, or consumer metadata missing";
                return false;
            }

            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            int[] counts = new int[rules.Length];
            List<int> matchIndices = new List<int>(rules.Length);
            List<SpirePokerLiteralRule> matchRules = new List<SpirePokerLiteralRule>(rules.Length);

            for (int i = 0; i < list.Count - 1; i++) {
                CodeInstruction ci = list[i];
                if (ci == null || ci.opcode != OpCodes.Ldstr) continue;
                string literal = ci.operand as string;
                if (literal == null) continue;

                CodeInstruction next = list[i + 1];
                if (next == null || (next.opcode != OpCodes.Call && next.opcode != OpCodes.Callvirt)) continue;
                MethodInfo callTarget = next.operand as MethodInfo;
                if (callTarget == null) continue;

                SpirePokerLiteralKind kind;
                if (IlGuardHelper.MethodEquals(callTarget, snImplicit)) {
                    kind = SpirePokerLiteralKind.StringName;
                } else if (IlGuardHelper.MethodEquals(callTarget, npImplicit)) {
                    kind = SpirePokerLiteralKind.NodePath;
                } else {
                    continue;
                }

                for (int r = 0; r < rules.Length; r++) {
                    SpirePokerLiteralRule rule = rules[r];
                    if (rule.Kind != kind || !string.Equals(rule.Literal, literal, StringComparison.Ordinal)) {
                        continue;
                    }
                    if (next.labels != null && next.labels.Count > 0) {
                        failureReason = "Unexpected incoming branch label on op_Implicit call for '" + literal + "'";
                        return false;
                    }
                    string consumerErr;
                    if (!MatchesExpectedConsumer(list, i, rule.Consumer, consumerRefs, out consumerErr)) {
                        failureReason = "Consumer mismatch for " + rule.Kind + "('" + rule.Literal + "'): " + consumerErr;
                        return false;
                    }
                    counts[r]++;
                    matchIndices.Add(i);
                    matchRules.Add(rule);
                    break;
                }
            }

            for (int r = 0; r < rules.Length; r++) {
                if (counts[r] != rules[r].ExpectedCount) {
                    failureReason = "Literal rewrite count mismatch for " + rules[r].Kind + "('" + rules[r].Literal + "'): expected " +
                                    rules[r].ExpectedCount + ", found " + counts[r];
                    return false;
                }
            }

            totalMatchedSites = matchIndices.Count;
            if (!mutate) {
                output = list;
                return true;
            }

            for (int m = 0; m < matchIndices.Count; m++) {
                int idx = matchIndices[m];
                SpirePokerLiteralRule rule = matchRules[m];

                // Mutate opcode/operand in place only after full validation so skipped runs leave incoming IL intact.
                list[idx].opcode = OpCodes.Ldc_I4;
                list[idx].operand = rule.Slot;

                list[idx + 1].opcode = OpCodes.Call;
                list[idx + 1].operand = rule.Kind == SpirePokerLiteralKind.StringName ? snGetter : npGetter;
            }

            output = list;
            return true;
        }

        private static bool MatchesExpectedConsumer(
            List<CodeInstruction> list,
            int literalIdx,
            SpirePokerLiteralConsumer consumer,
            SpirePokerLiteralConsumerRefs refs,
            out string reason
        ) {
            reason = null;
            if (consumer == SpirePokerLiteralConsumer.NodeGetNodeOrNull) {
                if (literalIdx + 2 >= list.Count) {
                    reason = "Truncated IL after NodePath conversion";
                    return false;
                }
                CodeInstruction c2 = list[literalIdx + 2];
                if (c2 == null || (c2.labels != null && c2.labels.Count > 0)) {
                    reason = "Unexpected label or null instruction before GetNodeOrNull";
                    return false;
                }
                if (c2.opcode != OpCodes.Call && c2.opcode != OpCodes.Callvirt) {
                    reason = "Expected Node.GetNodeOrNull<T> call directly after NodePath conversion, found " + c2.opcode.Name;
                    return false;
                }
                MethodInfo cm = c2.operand as MethodInfo;
                if (cm == null || !cm.IsGenericMethod || !IlGuardHelper.MethodEquals(cm.GetGenericMethodDefinition(), refs.NodeGetNodeOrNullDef)) {
                    reason = "Unexpected call target after NodePath conversion: " + (cm != null ? cm.Name : "null");
                    return false;
                }
                return true;
            }

            if (consumer == SpirePokerLiteralConsumer.ControlAddThemeFontSizeOverride) {
                int maxIdx = Math.Min(list.Count - 1, literalIdx + 12);
                for (int k = literalIdx + 2; k <= maxIdx; k++) {
                    CodeInstruction ck = list[k];
                    if (ck == null || (ck.blocks != null && ck.blocks.Count > 0)) {
                        reason = "Invalid instruction or exception block before AddThemeFontSizeOverride";
                        return false;
                    }
                    OpCode op = ck.opcode;
                    if (op == OpCodes.Call || op == OpCodes.Callvirt) {
                        MethodInfo cm = ck.operand as MethodInfo;
                        if (IlGuardHelper.MethodEquals(cm, refs.ControlAddThemeFontSizeOverride)) {
                            if (k <= literalIdx + 2) {
                                reason = "Missing font size argument before AddThemeFontSizeOverride";
                                return false;
                            }
                            return true;
                        }
                        reason = "Unexpected call before AddThemeFontSizeOverride: " + (cm != null ? cm.Name : "null");
                        return false;
                    }
                    if (!IsSafeIntArgOpcode(op)) {
                        reason = "Forbidden opcode before AddThemeFontSizeOverride: " + op.Name;
                        return false;
                    }
                }
                reason = "Control.AddThemeFontSizeOverride consumer not found within window";
                return false;
            }

            if (consumer == SpirePokerLiteralConsumer.ShaderMaterialSetShaderParameter) {
                int maxIdx = Math.Min(list.Count - 1, literalIdx + 24);
                List<int> branchSrcIndices = null;
                List<System.Reflection.Emit.Label> branchTargetLabels = null;
                int consumerIdx = -1;

                for (int k = literalIdx + 2; k <= maxIdx; k++) {
                    CodeInstruction ck = list[k];
                    if (ck == null || (ck.blocks != null && ck.blocks.Count > 0)) {
                        reason = "Invalid instruction or exception block before SetShaderParameter";
                        return false;
                    }
                    OpCode op = ck.opcode;
                    if (op == OpCodes.Call || op == OpCodes.Callvirt) {
                        MethodInfo cm = ck.operand as MethodInfo;
                        if (IlGuardHelper.MethodEquals(cm, refs.ShaderSetShaderParameter)) {
                            if (k <= literalIdx + 2) {
                                reason = "Missing Variant argument before SetShaderParameter";
                                return false;
                            }
                            consumerIdx = k;
                            break;
                        }
                        if (refs.IsAllowedVariantImplicit(cm)) {
                            continue;
                        }
                        reason = "Unexpected call before SetShaderParameter: " + (cm != null ? cm.Name : "null");
                        return false;
                    }
                    if (IsForbiddenStorageOrControlOpcode(op)) {
                        reason = "Forbidden opcode before SetShaderParameter: " + op.Name;
                        return false;
                    }
                    if (op.FlowControl == FlowControl.Branch || op.FlowControl == FlowControl.Cond_Branch) {
                        if (!(ck.operand is System.Reflection.Emit.Label)) {
                            reason = "Non-label branch before SetShaderParameter";
                            return false;
                        }
                        if (branchSrcIndices == null) {
                            branchSrcIndices = new List<int>(4);
                            branchTargetLabels = new List<System.Reflection.Emit.Label>(4);
                        }
                        branchSrcIndices.Add(k);
                        branchTargetLabels.Add((System.Reflection.Emit.Label)ck.operand);
                    }
                }

                if (consumerIdx < 0) {
                    reason = "ShaderMaterial.SetShaderParameter consumer not found within window";
                    return false;
                }

                if (branchSrcIndices != null) {
                    for (int b = 0; b < branchSrcIndices.Count; b++) {
                        int src = branchSrcIndices[b];
                        System.Reflection.Emit.Label lbl = branchTargetLabels[b];
                        bool resolvedForwardInside = false;
                        for (int j = src + 1; j < consumerIdx; j++) {
                            if (list[j].labels != null && list[j].labels.Contains(lbl)) {
                                resolvedForwardInside = true;
                                break;
                            }
                        }
                        if (!resolvedForwardInside) {
                            reason = "Branch target escapes SetShaderParameter argument window";
                            return false;
                        }
                    }
                }
                return true;
            }

            reason = "Unknown consumer kind";
            return false;
        }

        private static bool IsSafeIntArgOpcode(OpCode op) {
            if (op == OpCodes.Ldloc_0 || op == OpCodes.Ldloc_1 || op == OpCodes.Ldloc_2 || op == OpCodes.Ldloc_3 ||
                op == OpCodes.Ldloc_S || op == OpCodes.Ldloc) return true;
            if (op == OpCodes.Ldarg_0 || op == OpCodes.Ldarg_1 || op == OpCodes.Ldarg_2 || op == OpCodes.Ldarg_3 ||
                op == OpCodes.Ldarg_S || op == OpCodes.Ldarg) return true;
            if (op == OpCodes.Ldc_I4_M1 || op == OpCodes.Ldc_I4_0 || op == OpCodes.Ldc_I4_1 || op == OpCodes.Ldc_I4_2 ||
                op == OpCodes.Ldc_I4_3 || op == OpCodes.Ldc_I4_4 || op == OpCodes.Ldc_I4_5 || op == OpCodes.Ldc_I4_6 ||
                op == OpCodes.Ldc_I4_7 || op == OpCodes.Ldc_I4_8 || op == OpCodes.Ldc_I4_S || op == OpCodes.Ldc_I4) return true;
            if (op == OpCodes.Ldfld || op == OpCodes.Ldsfld || op == OpCodes.Conv_I4 ||
                op == OpCodes.Add || op == OpCodes.Sub || op == OpCodes.Mul || op == OpCodes.Nop) return true;
            return false;
        }

        private static bool IsForbiddenStorageOrControlOpcode(OpCode op) {
            if (op == OpCodes.Dup || op == OpCodes.Pop || op == OpCodes.Ret || op == OpCodes.Throw ||
                op == OpCodes.Rethrow || op == OpCodes.Endfinally || op == OpCodes.Leave || op == OpCodes.Leave_S ||
                op == OpCodes.Jmp || op == OpCodes.Calli || op == OpCodes.Newobj || op == OpCodes.Box ||
                op == OpCodes.Ldstr || op == OpCodes.Switch || op == OpCodes.Castclass || op == OpCodes.Isinst ||
                op == OpCodes.Initobj || op == OpCodes.Cpobj) {
                return true;
            }
            if (op == OpCodes.Stloc_0 || op == OpCodes.Stloc_1 || op == OpCodes.Stloc_2 || op == OpCodes.Stloc_3 ||
                op == OpCodes.Stloc_S || op == OpCodes.Stloc || op == OpCodes.Starg_S || op == OpCodes.Starg ||
                op == OpCodes.Stfld || op == OpCodes.Stsfld || op == OpCodes.Stobj ||
                op == OpCodes.Stind_I || op == OpCodes.Stind_I1 || op == OpCodes.Stind_I2 || op == OpCodes.Stind_I4 ||
                op == OpCodes.Stind_I8 || op == OpCodes.Stind_R4 || op == OpCodes.Stind_R8 || op == OpCodes.Stind_Ref ||
                op == OpCodes.Stelem || op == OpCodes.Stelem_I || op == OpCodes.Stelem_I1 || op == OpCodes.Stelem_I2 ||
                op == OpCodes.Stelem_I4 || op == OpCodes.Stelem_I8 || op == OpCodes.Stelem_R4 || op == OpCodes.Stelem_R8 ||
                op == OpCodes.Stelem_Ref) {
                return true;
            }
            return false;
        }
    }
}
