using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;

namespace Sts2PerfCompatFix {
    internal struct RegentEmptyFontScopeStats {
        public bool Installed;
        public string StatusTag;
        public long SkipCalls;
        public int ObservedFontEntryCount;
        public string FailureReason;
    }

    internal struct RegentHighlightScopeStats {
        public bool Installed;
        public string StatusTag;
        public int RegisteredCardCount;
        public int HighlightVisibleEntryCount;
        public long HitPassThroughCalls;
        public long MissSkipCalls;
        public long StateRestoredCalls;
        public string FailureReason;
    }

    internal interface IRegentHighlightTestAccessor {
        bool TryReadHolderCardState(object holder, out object cardNode, out object modelObj, out Type cardType, out bool currentVisible, out Action<bool> setVisible);
        bool TryReadCardTransitionState(object cardNode, object incomingModel, out bool sameModel, out Type incomingType, out bool highlightValid, out Action<bool> setVisible);
        bool TryReadCardHighlightState(object cardNode, out bool highlightValid, out Action<bool> setVisible);
    }

    /// <summary>
    /// Scopes RegentCardsAnimeRework's runtime font and hand-highlight callbacks strictly
    /// to cards and features actually present in the mod's loaded runtime registries.
    /// Cut A gates FontRuntimeApplier entry points (leaving shared NCard Harmony chains untouched);
    /// Cut B gates HandHighlightPatch.ApplyPlayableHighlight and restores Regent-owned Visible state
    /// strictly at NCard model-switch / pool-return lifecycle boundaries before new-card hooks execute.
    /// </summary>
    internal static class RegentScopeAdapter {
        private sealed class HighlightCardState {
            public bool HasPendingRestore;
            public bool BeforeVisible;
            public WeakReference TouchedModelRef;
        }

        private const string EmptyFontAdapterName = "RegentEmptyFontScope";
        private const string HighlightAdapterName = "RegentHighlightScope";

        private static readonly object LifecycleSync = new object();
        private static readonly object CacheSync = new object();

        // Cut A (Empty Font Registry Scope) state
        private static bool _fontScopeTerminal;
        private static bool _fontBypassActive;
        private static string _fontStatusTag = "NotInstalled";
        private static string _fontFailureReason;
        private static int _observedFontEntries = -1;
        private static long _fontSkipCalls;

        // Cut B (Frame-Registered Highlight Scope) state
        private static bool _hlScopeTerminal;
        private static bool _hlScopeActive;
        private static string _hlStatusTag = "NotInstalled";
        private static string _hlFailureReason;
        private static int _registeredCardCount;
        private static int _highlightVisibleEntryCount;
        private static HashSet<string> _registeredCardIds;
        private static Dictionary<Type, bool> _cardTypeHitCache;
        private static ConditionalWeakTable<object, HighlightCardState> _touchedCards;
        private static int _pendingRestoreCount;
        private static IRegentHighlightTestAccessor _testAccessor;
        private static int _expectedMainThreadId;
        private static long _hlHitPassThroughCalls;
        private static long _hlMissSkipCalls;
        private static long _hlStateRestoredCalls;

        private static readonly Func<Assembly, PatchRegistry, bool> DeferredInstallDelegate = TryInstall;

        private static WeakReference _deferredAssembly;
        internal static object LifecycleSyncForTest { get { return LifecycleSync; } }
        internal static bool SuppressGodotLogForTests = false;

        private static void EmitInfo(string msg) {
            if (SuppressGodotLogForTests) return;
            try { GD.Print(msg); } catch {}
        }

        private static void EmitWarn(string msg) {
            if (SuppressGodotLogForTests) return;
            try { GD.PushWarning(msg); } catch {}
        }

        public static RegentEmptyFontScopeStats GetEmptyFontStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentEmptyFontScopeStats {
                    Installed = _fontBypassActive,
                    StatusTag = _fontStatusTag,
                    SkipCalls = Interlocked.Read(ref _fontSkipCalls),
                    ObservedFontEntryCount = _observedFontEntries,
                    FailureReason = _fontFailureReason
                };
            }
        }

        public static RegentHighlightScopeStats GetHighlightStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentHighlightScopeStats {
                    Installed = _hlScopeActive,
                    StatusTag = _hlStatusTag,
                    RegisteredCardCount = _registeredCardCount,
                    HighlightVisibleEntryCount = _highlightVisibleEntryCount,
                    HitPassThroughCalls = Interlocked.Read(ref _hlHitPassThroughCalls),
                    MissSkipCalls = Interlocked.Read(ref _hlMissSkipCalls),
                    StateRestoredCalls = Interlocked.Read(ref _hlStateRestoredCalls),
                    FailureReason = _hlFailureReason
                };
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _fontScopeTerminal = false;
                _fontBypassActive = false;
                _fontStatusTag = "NotInstalled";
                _fontFailureReason = null;
                _observedFontEntries = -1;
                _hlScopeTerminal = false;
                _hlScopeActive = false;
                _hlStatusTag = "NotInstalled";
                _hlFailureReason = null;
                _registeredCardCount = 0;
                _highlightVisibleEntryCount = 0;
                Volatile.Write(ref _deferredAssembly, null);
            }
            lock (CacheSync) {
                _registeredCardIds = null;
                _cardTypeHitCache = null;
                _touchedCards = null;
                _testAccessor = null;
                _expectedMainThreadId = 0;
            }
            Interlocked.Exchange(ref _pendingRestoreCount, 0);
            Interlocked.Exchange(ref _fontSkipCalls, 0);
            Interlocked.Exchange(ref _hlHitPassThroughCalls, 0);
            Interlocked.Exchange(ref _hlMissSkipCalls, 0);
            Interlocked.Exchange(ref _hlStateRestoredCalls, 0);
        }

        public static bool TryInstall(Assembly regentAssembly, PatchRegistry registry) {
            if (!CompatConfig.EnableRegentFontLookup || regentAssembly == null || registry == null) {
                return false;
            }
            return TryInstallInternal(
                regentAssembly,
                registry,
                "regentCardsAnimeRework",
                typeof(NCard),
                typeof(NHandCardHolder),
                null,
                null,
                Diagnostics.MainThreadId
            );
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableRegentFontLookup) return false;
            return RegentCommon.TryCompleteDeferredAssemblyInstall(LifecycleSync, ref _deferredAssembly, registry, DeferredInstallDelegate);
        }

        internal static bool TryInstallInternal(
            Assembly regentAssembly,
            PatchRegistry registry,
            string regentNamespacePrefix,
            Type cardType,
            Type holderType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentHighlightTestAccessor testAccessor,
            int mainThreadId
        ) {
            if (regentAssembly == null || registry == null || string.IsNullOrEmpty(regentNamespacePrefix) || cardType == null || holderType == null) return false;

            bool needRetry = false;
            bool installedAny = false;

            if (CompatConfig.EnableRegentEmptyFontScope) {
                bool fontPending;
                if (TryInstallEmptyFontScope(regentAssembly, registry, regentNamespacePrefix, cardType, instructionReader, out fontPending)) {
                    installedAny = true;
                }
                if (fontPending) needRetry = true;
            } else {
                lock (LifecycleSync) {
                    if (!_fontScopeTerminal) {
                        _fontScopeTerminal = true;
                        _fontStatusTag = "Disabled";
                    }
                }
            }

            if (CompatConfig.EnableRegentHighlightScope) {
                bool hlPending;
                if (TryInstallHighlightScope(regentAssembly, registry, regentNamespacePrefix, cardType, holderType, instructionReader, testAccessor, mainThreadId, out hlPending)) {
                    installedAny = true;
                }
                if (hlPending) needRetry = true;
            } else {
                lock (LifecycleSync) {
                    if (!_hlScopeTerminal) {
                        _hlScopeTerminal = true;
                        _hlStatusTag = "Disabled";
                    }
                }
            }

            lock (LifecycleSync) {
                Volatile.Write(ref _deferredAssembly, needRetry ? new WeakReference(regentAssembly) : null);
            }
            return installedAny;
        }

        // =========================================================================
        // Cut A: Empty Font Registry Scope (Applier-Entry Bypass)
        // =========================================================================

        private static bool TryInstallEmptyFontScope(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out bool pendingInit
        ) {
            pendingInit = false;
            lock (LifecycleSync) {
                if (_fontScopeTerminal) return false;
            }

            if (registry.CheckRestartRequiredForModReload(EmptyFontAdapterName, regentAssembly)) {
                MarkFontTerminal(false, "RestartRequired", "Mod reload requires restart", -1);
                return false;
            }

            string adapterKey = PatchRegistry.BuildModuleKey(EmptyFontAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type fontRegistryType = regentAssembly.GetType(nsPrefix + ".FontReplacementRegistry", false);
            Type applierType = regentAssembly.GetType(nsPrefix + ".FontRuntimeApplier", false);
            Type fontPatchType = regentAssembly.GetType(nsPrefix + ".FontPatch", false);
            if (fontRegistryType == null || applierType == null || fontPatchType == null) {
                RecordFontUnsupported(registry, adapterKey, "FontPatch", "Required Regent font type missing");
                return false;
            }

            // Critical invariant: read private _loaded BEFORE calling EntryCount / EnsureLoaded()
            // so an unmounted pack state is never locked to empty prematurely.
            FieldInfo fLoaded = fontRegistryType.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fEntries = fontRegistryType.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static);
            PropertyInfo pEntryCount = fontRegistryType.GetProperty("EntryCount", BindingFlags.Public | BindingFlags.Static);
            MethodInfo mGetEntryCount = pEntryCount != null ? pEntryCount.GetGetMethod(true) : null;
            FieldInfo fPending = applierType.GetField("PendingVersions", BindingFlags.NonPublic | BindingFlags.Static);

            if (fLoaded == null || fLoaded.FieldType != typeof(bool) ||
                fEntries == null || !fEntries.IsInitOnly ||
                mGetEntryCount == null || mGetEntryCount.ReturnType != typeof(int) ||
                fPending == null || !fPending.IsInitOnly) {
                RecordFontUnsupported(registry, adapterKey, "FontReplacementRegistry", "Expected font registry fields or EntryCount missing");
                return false;
            }

            bool isLoaded = (bool)fLoaded.GetValue(null);
            if (!isLoaded) {
                pendingInit = true;
                lock (LifecycleSync) {
                    _fontStatusTag = "WaitingForInit";
                    _fontFailureReason = "FontReplacementRegistry._loaded is false";
                }
                return false;
            }

            int entryCount = (int)mGetEntryCount.Invoke(null, null);
            IDictionary rawEntries = fEntries.GetValue(null) as IDictionary;
            IDictionary pendingVersions = fPending.GetValue(null) as IDictionary;
            if (rawEntries == null || pendingVersions == null) {
                RecordFontUnsupported(registry, adapterKey, "FontReplacementRegistry", "Font Entries or PendingVersions dictionary null");
                return false;
            }

            if (entryCount != 0 || rawEntries.Count != 0) {
                RecordFontSkip(registry, adapterKey, "FontPatch", "NonEmptyFontRegistry:" + entryCount, entryCount);
                return false;
            }
            if (pendingVersions.Count != 0) {
                RecordFontSkip(registry, adapterKey, "FontRuntimeApplier", "PendingFontVersions:" + pendingVersions.Count, entryCount);
                return false;
            }

            MethodInfo mApply = ResolveStaticVoidMethod(applierType, "Apply", new Type[] { cardType });
            MethodInfo mApplyImmediate = ResolveStaticVoidMethod(applierType, "ApplyImmediate", new Type[] { cardType });
            MethodInfo mRelease = ResolveStaticVoidMethod(applierType, "Release", new Type[] { cardType });
            MethodInfo mApplyCore = applierType.GetMethod("ApplyCore", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { cardType }, null);
            MethodInfo mTextControls = applierType.GetMethod("TextControls", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { cardType }, null);
            if (mApply == null || mApplyImmediate == null || mRelease == null || mApplyCore == null || mTextControls == null) {
                RecordFontUnsupported(registry, adapterKey, "FontRuntimeApplier", "Expected FontRuntimeApplier entry or helper method missing");
                return false;
            }

            MethodInfo mUpdateVis = ResolveStaticVoidMethod(fontPatchType, "UpdateVisualsPostfix", new Type[] { cardType, typeof(PileType), typeof(CardPreviewMode) });
            MethodInfo mEnter = ResolveStaticVoidMethod(fontPatchType, "EnterTreePostfix", new Type[] { cardType });
            MethodInfo mExit = ResolveStaticVoidMethod(fontPatchType, "ExitTreePrefix", new Type[] { cardType });
            MethodInfo mFreed = ResolveStaticVoidMethod(fontPatchType, "FreedToPoolPrefix", new Type[] { cardType });

            MethodInfo vUpdateVis = ResolveInstanceMethod(cardType, "UpdateVisuals", new Type[] { typeof(PileType), typeof(CardPreviewMode) });
            MethodInfo vEnter = ResolveInstanceMethod(cardType, "_EnterTree", Type.EmptyTypes);
            MethodInfo vExit = ResolveInstanceMethod(cardType, "_ExitTree", Type.EmptyTypes);
            MethodInfo vFreed = ResolveInstanceMethod(cardType, "OnFreedToPool", Type.EmptyTypes);

            if (mUpdateVis == null || mEnter == null || mExit == null || mFreed == null ||
                vUpdateVis == null || vEnter == null || vExit == null || vFreed == null) {
                RecordFontUnsupported(registry, adapterKey, "FontPatch", "Target FontPatch or NCard methods missing");
                return false;
            }

            // Confirm FontPatch callbacks are actually mounted on NCard and match single-forwarding wrappers.
            if (!IsMethodRegisteredAsPostfix(vUpdateVis, mUpdateVis) ||
                !IsMethodRegisteredAsPostfix(vEnter, mEnter) ||
                !IsMethodRegisteredAsPrefix(vExit, mExit) ||
                !IsMethodRegisteredAsPrefix(vFreed, mFreed)) {
                RecordFontSkip(registry, adapterKey, "FontPatch", "RegentFontPatchesNotMounted", entryCount);
                return false;
            }

            string ilErr;
            if (!VerifySingleForwardingIl(mUpdateVis, mApply, instructionReader, out ilErr) ||
                !VerifySingleForwardingIl(mEnter, mApply, instructionReader, out ilErr) ||
                !VerifySingleForwardingIl(mExit, mRelease, instructionReader, out ilErr) ||
                !VerifySingleForwardingIl(mFreed, mRelease, instructionReader, out ilErr)) {
                RecordFontUnsupported(registry, adapterKey, "FontPatch", ilErr);
                return false;
            }

            // Confirm FontRuntimeApplier entry points have no external Harmony patches and contain EH clauses
            // (try/catch in Apply/ApplyImmediate, try/finally in Release), which prevents CoreCLR JIT inlining.
            MethodInfo[] applierEntries = new MethodInfo[] { mApply, mApplyImmediate, mRelease };
            MethodInfo[] requiredCallees = new MethodInfo[] { mApplyCore, mApplyCore, mTextControls };
            string[] entryNames = new string[] {
                "FontRuntimeApplier.Apply",
                "FontRuntimeApplier.ApplyImmediate",
                "FontRuntimeApplier.Release"
            };
            for (int i = 0; i < applierEntries.Length; i++) {
                if (HasAnyHarmonyPatchOnMethod(applierEntries[i])) {
                    RecordFontSkip(registry, adapterKey, entryNames[i], "ExternalPatchOnApplierEntry", entryCount);
                    return false;
                }
                if (!VerifyFontApplierEntryMethod(applierEntries[i], requiredCallees[i], instructionReader, out ilErr)) {
                    RecordFontUnsupported(registry, adapterKey, entryNames[i], ilErr);
                    return false;
                }
            }

            MethodInfo prefix = typeof(RegentScopeAdapter).GetMethod("EmptyFontBypassPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            if (prefix == null) {
                RecordFontUnsupported(registry, adapterKey, "FontRuntimeApplier", "EmptyFontBypassPrefix missing");
                return false;
            }

            _observedFontEntries = entryCount;
            _fontBypassActive = true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                for (int i = 0; i < applierEntries.Length; i++) {
                    if (!registry.TryPatch(adapterKey, entryNames[i], applierEntries[i], prefix, null, null, applied)) {
                        return AdapterInstallResult.Failed;
                    }
                }
                return AdapterInstallResult.Completed;
            });

            AdapterState regState = registry.GetAdapterState(adapterKey);
            if (ok) {
                MarkFontTerminal(true, "Active(ApplierBypass)", null, entryCount);
                EmitInfo("[Sts2PerfCompatFix] Regent empty font registry scope installed (EntryCount=0, gated FontRuntimeApplier entry points without altering NCard patch chains).");
                return true;
            }

            _fontBypassActive = false;
            string failTag = regState == AdapterState.RolledBack ? "RolledBack" : "Failed";
            MarkFontTerminal(false, failTag, "Harmony install failed; state=" + regState, entryCount);
            EmitWarn("[Sts2PerfCompatFix] Regent empty font scope inactive (" + failTag + "); original callbacks preserved.");
            return false;
        }

        private static bool EmptyFontBypassPrefix() {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentEmptyFontScope || !Volatile.Read(ref _fontBypassActive)) {
                return true;
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _fontSkipCalls);
            }
            return false;
        }

        private static void RecordFontUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkFontTerminal(false, "Unsupported", reason, _observedFontEntries);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void RecordFontSkip(PatchRegistry registry, string adapterKey, string targetDesc, string reason, int entryCount) {
            MarkFontTerminal(false, "Skipped(" + reason + ")", reason, entryCount);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkFontTerminal(bool active, string statusTag, string failureReason, int observedEntries) {
            lock (LifecycleSync) {
                _fontScopeTerminal = true;
                _fontBypassActive = active;
                _fontStatusTag = statusTag;
                _fontFailureReason = failureReason;
                _observedFontEntries = observedEntries;
            }
        }

        // =========================================================================
        // Cut B: Frame-Registered Highlight Scope
        // =========================================================================

        private static bool TryInstallHighlightScope(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type holderType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentHighlightTestAccessor testAccessor,
            int mainThreadId,
            out bool pendingInit
        ) {
            pendingInit = false;
            lock (LifecycleSync) {
                if (_hlScopeTerminal) return false;
            }

            if (registry.CheckRestartRequiredForModReload(HighlightAdapterName, regentAssembly)) {
                RecordHighlightUnsupported(registry, PatchRegistry.BuildModuleKey(HighlightAdapterName, regentAssembly), "HandHighlightPatch", "Mod reload requires restart");
                return false;
            }

            string adapterKey = PatchRegistry.BuildModuleKey(HighlightAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type frameRegistryType = regentAssembly.GetType(nsPrefix + ".FrameReplacementRegistry", false);
            Type entryType = frameRegistryType != null ? frameRegistryType.GetNestedType("FrameReplacementEntry", BindingFlags.Public | BindingFlags.NonPublic) : null;
            Type hlPatchType = regentAssembly.GetType(nsPrefix + ".HandHighlightPatch", false);
            if (frameRegistryType == null || entryType == null || hlPatchType == null) {
                RecordHighlightUnsupported(registry, adapterKey, "HandHighlightPatch", "Required Regent frame/highlight type missing");
                return false;
            }

            FieldInfo fLoaded = frameRegistryType.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fEntries = frameRegistryType.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static);
            PropertyInfo pHighlightVisible = entryType.GetProperty("HighlightVisible", BindingFlags.Public | BindingFlags.Instance);
            if (fLoaded == null || fLoaded.FieldType != typeof(bool) ||
                fEntries == null || !fEntries.IsInitOnly ||
                pHighlightVisible == null) {
                RecordHighlightUnsupported(registry, adapterKey, "FrameReplacementRegistry", "Expected FrameReplacementRegistry fields missing");
                return false;
            }

            bool isLoaded = (bool)fLoaded.GetValue(null);
            if (!isLoaded) {
                pendingInit = true;
                lock (LifecycleSync) {
                    _hlStatusTag = "WaitingForInit";
                    _hlFailureReason = "FrameReplacementRegistry._loaded is false";
                }
                return false;
            }

            IDictionary entriesDict = fEntries.GetValue(null) as IDictionary;
            if (entriesDict == null) {
                RecordHighlightUnsupported(registry, adapterKey, "FrameReplacementRegistry", "FrameReplacementRegistry.Entries is null");
                return false;
            }

            HashSet<string> cardIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int hlVisibleCount = 0;
            IDictionaryEnumerator en = entriesDict.GetEnumerator();
            while (en.MoveNext()) {
                string key = en.Key as string;
                if (!string.IsNullOrWhiteSpace(key)) {
                    cardIds.Add(key.Trim());
                }
                if (en.Value != null) {
                    object hv = pHighlightVisible.GetValue(en.Value, null);
                    if (hv != null) {
                        hlVisibleCount++;
                    }
                }
            }

            if (hlVisibleCount != 0) {
                RecordHighlightSkip(registry, adapterKey, "FrameReplacementRegistry", "HighlightVisibleOverridePresent:" + hlVisibleCount, cardIds.Count, hlVisibleCount);
                return false;
            }

            MethodInfo mApply = ResolveStaticVoidMethod(hlPatchType, "ApplyPlayableHighlight", new Type[] { holderType });
            MethodInfo mPostUpdate = ResolveStaticVoidMethod(hlPatchType, "HandUpdateCardPostfix", new Type[] { holderType });
            MethodInfo mPostHover = ResolveStaticVoidMethod(hlPatchType, "HandDoCardHoverEffectsPostfix", new Type[] { holderType, typeof(bool) });
            MethodInfo mPostUnfocus = ResolveStaticVoidMethod(hlPatchType, "HandOnUnfocusPostfix", new Type[] { holderType });

            MethodInfo vUpdate = ResolveInstanceMethod(holderType, "UpdateCard", Type.EmptyTypes);
            MethodInfo vHover = ResolveInstanceMethod(holderType, "DoCardHoverEffects", new Type[] { typeof(bool) });
            MethodInfo vUnfocus = ResolveInstanceMethod(holderType, "OnUnfocus", Type.EmptyTypes);

            PropertyInfo pCardModel = cardType.GetProperty("Model", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo mSetModel = pCardModel != null ? pCardModel.GetSetMethod(true) : null;
            MethodInfo mFreedToPool = ResolveInstanceMethod(cardType, "OnFreedToPool", Type.EmptyTypes);
            MethodInfo mReturnedFromPool = ResolveInstanceMethod(cardType, "OnReturnedFromPool", Type.EmptyTypes);

            if (mApply == null || mPostUpdate == null || mPostHover == null || mPostUnfocus == null ||
                vUpdate == null || vHover == null || vUnfocus == null ||
                mSetModel == null || mSetModel.IsAbstract ||
                mFreedToPool == null || mFreedToPool.IsAbstract ||
                mReturnedFromPool == null || mReturnedFromPool.IsAbstract) {
                RecordHighlightUnsupported(registry, adapterKey, "HandHighlightPatch", "Target HandHighlightPatch, NHandCardHolder, or NCard lifecycle methods missing");
                return false;
            }

            if (!IsMethodRegisteredAsPostfix(vUpdate, mPostUpdate) ||
                !IsMethodRegisteredAsPostfix(vHover, mPostHover) ||
                !IsMethodRegisteredAsPostfix(vUnfocus, mPostUnfocus)) {
                RecordHighlightSkip(registry, adapterKey, "HandHighlightPatch", "RegentHighlightPatchesNotMounted", cardIds.Count, hlVisibleCount);
                return false;
            }

            if (HasAnyHarmonyPatchOnMethod(mApply)) {
                RecordHighlightSkip(registry, adapterKey, "HandHighlightPatch.ApplyPlayableHighlight", "ExternalPatchOnApplyPlayableHighlight", cardIds.Count, hlVisibleCount);
                return false;
            }

            string ilErr;
            if (!VerifySingleForwardingIl(mPostUpdate, mApply, instructionReader, out ilErr) ||
                !VerifySingleForwardingIl(mPostHover, mApply, instructionReader, out ilErr) ||
                !VerifySingleForwardingIl(mPostUnfocus, mApply, instructionReader, out ilErr)) {
                RecordHighlightUnsupported(registry, adapterKey, "HandHighlightPatch.Callers", ilErr);
                return false;
            }

            if (!VerifyApplyPlayableHighlightIl(mApply, frameRegistryType, hlPatchType, instructionReader, out ilErr)) {
                RecordHighlightUnsupported(registry, adapterKey, "HandHighlightPatch.ApplyPlayableHighlight", ilErr);
                return false;
            }

            MethodInfo prefix = typeof(RegentScopeAdapter).GetMethod("HighlightScopePrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo modelSetPrefix = typeof(RegentScopeAdapter).GetMethod("OnCardModelSettingPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo freedToPoolPrefix = typeof(RegentScopeAdapter).GetMethod("OnCardFreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo poolReturnPrefix = typeof(RegentScopeAdapter).GetMethod("OnCardReturnedFromPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            if (prefix == null || modelSetPrefix == null || freedToPoolPrefix == null || poolReturnPrefix == null) {
                RecordHighlightUnsupported(registry, adapterKey, "HandHighlightPatch", "Internal highlight scope hook method missing");
                return false;
            }

            lock (CacheSync) {
                _registeredCardIds = cardIds;
                _cardTypeHitCache = new Dictionary<Type, bool>(128);
                _touchedCards = new ConditionalWeakTable<object, HighlightCardState>();
                _testAccessor = testAccessor;
                _expectedMainThreadId = mainThreadId;
            }
            Interlocked.Exchange(ref _pendingRestoreCount, 0);
            _registeredCardCount = cardIds.Count;
            _highlightVisibleEntryCount = hlVisibleCount;
            _hlScopeActive = true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatch(adapterKey, "HandHighlightPatch.ApplyPlayableHighlight", mApply, prefix, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryPatch(adapterKey, "NCard.set_Model", mSetModel, modelSetPrefix, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryPatch(adapterKey, "NCard.OnFreedToPool", mFreedToPool, freedToPoolPrefix, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryPatch(adapterKey, "NCard.OnReturnedFromPool", mReturnedFromPool, poolReturnPrefix, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });

            AdapterState regState = registry.GetAdapterState(adapterKey);
            if (ok) {
                string tag = "Active(" + cardIds.Count + "cards)";
                MarkHighlightTerminal(true, tag, null, cardIds.Count, hlVisibleCount);
                EmitInfo("[Sts2PerfCompatFix] Regent hand highlight scope installed (registeredCards=" + cardIds.Count + ", highlightVisibleEntries=" + hlVisibleCount + ").");
                return true;
            }

            _hlScopeActive = false;
            string failTag = regState == AdapterState.RolledBack ? "RolledBack" : "Failed";
            MarkHighlightTerminal(false, failTag, "Harmony install failed; state=" + regState, cardIds.Count, hlVisibleCount);
            EmitWarn("[Sts2PerfCompatFix] Regent hand highlight scope inactive (" + failTag + "); original callbacks preserved.");
            return false;
        }

        private static bool HighlightScopePrefix(object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentHighlightScope || !Volatile.Read(ref _hlScopeActive)) {
                return true;
            }
            if (__0 == null) return true;

            IRegentHighlightTestAccessor testAcc = _testAccessor;
            if (testAcc != null) {
                return EvaluateHolderWithTestAccessor(__0, testAcc);
            }

            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return true;
            }

            NHandCardHolder holder = __0 as NHandCardHolder;
            if (holder == null || !GodotObject.IsInstanceValid(holder) || !holder.IsNodeReady()) {
                return true;
            }
            NCard cardNode = holder.CardNode;
            if (cardNode == null || !GodotObject.IsInstanceValid(cardNode) || !cardNode.IsNodeReady()) {
                return true;
            }
            CardModel model = cardNode.Model;
            NCardHighlight highlight = cardNode.CardHighlight;
            if (model == null || highlight == null || !GodotObject.IsInstanceValid(highlight)) {
                return true;
            }

            if (IsCardTypeRegistered(model.GetType())) {
                MarkCardHit(cardNode, model, highlight.Visible);
                return true;
            }

            // Never overwrite CardHighlight.Visible inside ApplyPlayableHighlight for unregistered cards;
            // pre-Regent Visible restoration is strictly performed at set_Model / OnReturnedFromPool transitions.
            ClearUnconsumedStateIfStale(cardNode);
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlMissSkipCalls);
            }
            return false;
        }

        private static bool EvaluateHolderWithTestAccessor(object holder, IRegentHighlightTestAccessor testAcc) {
            object cardNode;
            object modelObj;
            Type cardType;
            bool currentVisible;
            Action<bool> setVisibleFn;
            if (!testAcc.TryReadHolderCardState(holder, out cardNode, out modelObj, out cardType, out currentVisible, out setVisibleFn) ||
                cardNode == null || cardType == null) {
                return true;
            }

            if (IsCardTypeRegistered(cardType)) {
                MarkCardHit(cardNode, modelObj ?? cardType, currentVisible);
                return true;
            }

            ClearUnconsumedStateIfStale(cardNode);
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlMissSkipCalls);
            }
            return false;
        }

        private static void OnCardModelSettingPrefix(object __instance, object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentHighlightScope || !Volatile.Read(ref _hlScopeActive)) {
                return;
            }
            if (Volatile.Read(ref _pendingRestoreCount) <= 0 || __instance == null) {
                return;
            }

            // Look up card state first so unmatched nodes return with 0 bytes allocated even while other cards are touched.
            ConditionalWeakTable<object, HighlightCardState> table = _touchedCards;
            HighlightCardState state;
            if (table == null || !table.TryGetValue(__instance, out state) || state == null || !state.HasPendingRestore) {
                return;
            }

            IRegentHighlightTestAccessor testAcc = _testAccessor;
            if (testAcc != null) {
                HandleTestModelSettingTransition(__instance, __0, state, testAcc);
                return;
            }

            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return;
            }

            NCard cardNode = __instance as NCard;
            if (cardNode == null || !GodotObject.IsInstanceValid(cardNode)) {
                return;
            }
            CardModel incoming = __0 as CardModel;
            CardModel currentModel = cardNode.Model;
            if (object.ReferenceEquals(currentModel, incoming)) {
                return;
            }

            // Ownership check: if TouchedModelRef still points to a different model than currentModel,
            // do not apply stale Visible state from that earlier model.
            WeakReference trackedRef = state.TouchedModelRef;
            if (trackedRef != null) {
                object trackedTarget = trackedRef.Target;
                if (trackedTarget != null && !object.ReferenceEquals(trackedTarget, currentModel)) {
                    state.HasPendingRestore = false;
                    state.TouchedModelRef = null;
                    Interlocked.Decrement(ref _pendingRestoreCount);
                    return;
                }
            }

            Type incomingType = incoming != null ? incoming.GetType() : null;
            if (incomingType != null && IsCardTypeRegistered(incomingType)) {
                UpdateTrackedModelRef(state, incoming);
                return;
            }

            state.HasPendingRestore = false;
            state.TouchedModelRef = null;
            Interlocked.Decrement(ref _pendingRestoreCount);

            NCardHighlight highlight = cardNode.CardHighlight;
            if (highlight != null && GodotObject.IsInstanceValid(highlight)) {
                highlight.Visible = state.BeforeVisible;
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlStateRestoredCalls);
            }
        }

        private static void OnCardFreedToPoolPrefix(object __instance) {
            RestoreAtPoolReleasePrefix(__instance);
        }

        private static void OnCardReturnedFromPoolPrefix(object __instance) {
            RestoreAtPoolReleasePrefix(__instance);
        }

        private static void RestoreAtPoolReleasePrefix(object cardInstance) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentHighlightScope || !Volatile.Read(ref _hlScopeActive)) {
                return;
            }
            if (Volatile.Read(ref _pendingRestoreCount) <= 0 || cardInstance == null) {
                return;
            }

            ConditionalWeakTable<object, HighlightCardState> table = _touchedCards;
            HighlightCardState state;
            if (table == null || !table.TryGetValue(cardInstance, out state) || state == null || !state.HasPendingRestore) {
                return;
            }

            IRegentHighlightTestAccessor testAcc = _testAccessor;
            if (testAcc != null) {
                HandleTestPoolReleaseTransition(cardInstance, state, testAcc);
                return;
            }

            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return;
            }

            NCard cardNode = cardInstance as NCard;
            if (cardNode == null || !GodotObject.IsInstanceValid(cardNode)) {
                state.HasPendingRestore = false;
                state.TouchedModelRef = null;
                Interlocked.Decrement(ref _pendingRestoreCount);
                return;
            }

            state.HasPendingRestore = false;
            state.TouchedModelRef = null;
            Interlocked.Decrement(ref _pendingRestoreCount);

            NCardHighlight highlight = cardNode.CardHighlight;
            if (highlight != null && GodotObject.IsInstanceValid(highlight)) {
                highlight.Visible = state.BeforeVisible;
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlStateRestoredCalls);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void HandleTestModelSettingTransition(
            object cardNode,
            object incomingModel,
            HighlightCardState state,
            IRegentHighlightTestAccessor testAcc
        ) {
            bool sameModel;
            Type incomingType;
            bool highlightValid;
            Action<bool> setVisibleFn;
            if (!testAcc.TryReadCardTransitionState(cardNode, incomingModel, out sameModel, out incomingType, out highlightValid, out setVisibleFn) || sameModel) {
                return;
            }
            if (incomingType != null && IsCardTypeRegistered(incomingType)) {
                if (incomingModel != null && (state.TouchedModelRef == null || !object.ReferenceEquals(state.TouchedModelRef.Target, incomingModel))) {
                    state.TouchedModelRef = new WeakReference(incomingModel);
                }
                return;
            }
            state.HasPendingRestore = false;
            state.TouchedModelRef = null;
            Interlocked.Decrement(ref _pendingRestoreCount);
            if (highlightValid && setVisibleFn != null) {
                setVisibleFn(state.BeforeVisible);
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlStateRestoredCalls);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void HandleTestPoolReleaseTransition(
            object cardNode,
            HighlightCardState state,
            IRegentHighlightTestAccessor testAcc
        ) {
            bool highlightValid;
            Action<bool> setVisibleFn;
            if (!testAcc.TryReadCardHighlightState(cardNode, out highlightValid, out setVisibleFn)) {
                return;
            }
            state.HasPendingRestore = false;
            state.TouchedModelRef = null;
            Interlocked.Decrement(ref _pendingRestoreCount);
            if (highlightValid && setVisibleFn != null) {
                setVisibleFn(state.BeforeVisible);
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlStateRestoredCalls);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void UpdateTrackedModelRef(HighlightCardState state, object modelObj) {
            if (state == null || modelObj == null) return;
            if (state.TouchedModelRef == null || !object.ReferenceEquals(state.TouchedModelRef.Target, modelObj)) {
                state.TouchedModelRef = new WeakReference(modelObj);
            }
        }

        private static void MarkCardHit(object cardNode, object modelObj, bool currentVisible) {
            ConditionalWeakTable<object, HighlightCardState> table = _touchedCards;
            if (table != null) {
                HighlightCardState state = table.GetOrCreateValue(cardNode);
                if (!state.HasPendingRestore) {
                    state.BeforeVisible = currentVisible;
                    state.HasPendingRestore = true;
                    Interlocked.Increment(ref _pendingRestoreCount);
                }
                UpdateTrackedModelRef(state, modelObj);
            }
            if (CompatConfig.EnableBasicDiagnostics) {
                Interlocked.Increment(ref _hlHitPassThroughCalls);
            }
        }

        private static void ClearUnconsumedStateIfStale(object cardNode) {
            if (Volatile.Read(ref _pendingRestoreCount) <= 0) return;
            ConditionalWeakTable<object, HighlightCardState> table = _touchedCards;
            HighlightCardState state;
            if (table != null && table.TryGetValue(cardNode, out state) && state != null && state.HasPendingRestore) {
                state.HasPendingRestore = false;
                state.TouchedModelRef = null;
                Interlocked.Decrement(ref _pendingRestoreCount);
            }
        }

        private static bool IsCardTypeRegistered(Type cardType) {
            if (cardType == null) return false;
            Dictionary<Type, bool> cache = _cardTypeHitCache;
            HashSet<string> ids = _registeredCardIds;
            if (cache == null || ids == null) return true;

            bool isHit;
            lock (CacheSync) {
                if (cache.TryGetValue(cardType, out isHit)) {
                    return isHit;
                }
                string key = cardType.FullName ?? cardType.Name;
                isHit = !string.IsNullOrEmpty(key) && ids.Contains(key.Trim());
                cache[cardType] = isHit;
                return isHit;
            }
        }

        private static void RecordHighlightUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkHighlightTerminal(false, "Unsupported", reason, _registeredCardCount, _highlightVisibleEntryCount);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void RecordHighlightSkip(PatchRegistry registry, string adapterKey, string targetDesc, string reason, int count, int hlVisCount) {
            MarkHighlightTerminal(false, "Skipped(" + reason + ")", reason, count, hlVisCount);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkHighlightTerminal(bool active, string statusTag, string failureReason, int regCount, int hlVisCount) {
            lock (LifecycleSync) {
                _hlScopeTerminal = true;
                _hlScopeActive = active;
                _hlStatusTag = statusTag;
                _hlFailureReason = failureReason;
                _registeredCardCount = regCount;
                _highlightVisibleEntryCount = hlVisCount;
            }
        }

        // =========================================================================
        // Reflection & IL Morphology Verification Helpers
        // =========================================================================

        private static MethodInfo ResolveStaticVoidMethod(Type decl, string name, Type[] paramTypes) {
            if (decl == null || string.IsNullOrEmpty(name)) return null;
            string dummyErr;
            return MethodLookup.ResolveNonGenericMethodExact(
                decl,
                name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                typeof(void),
                paramTypes,
                out dummyErr
            );
        }

        private static MethodInfo ResolveInstanceMethod(Type decl, string name, Type[] paramTypes) {
            if (decl == null || string.IsNullOrEmpty(name)) return null;
            string dummyErr;
            return MethodLookup.ResolveNonGenericMethodExact(
                decl,
                name,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                false,
                null,
                paramTypes,
                out dummyErr
            );
        }

        private static bool IsMethodRegisteredAsPostfix(MethodBase target, MethodInfo expectedPatch) {
            if (target == null || expectedPatch == null) return false;
            Patches info = Harmony.GetPatchInfo(target);
            if (info == null || info.Postfixes == null) return false;
            for (int i = 0; i < info.Postfixes.Count; i++) {
                Patch p = info.Postfixes[i];
                if (p != null && IlGuardHelper.MethodEquals(p.PatchMethod, expectedPatch)) {
                    return true;
                }
            }
            return false;
        }

        private static bool IsMethodRegisteredAsPrefix(MethodBase target, MethodInfo expectedPatch) {
            if (target == null || expectedPatch == null) return false;
            Patches info = Harmony.GetPatchInfo(target);
            if (info == null || info.Prefixes == null) return false;
            for (int i = 0; i < info.Prefixes.Count; i++) {
                Patch p = info.Prefixes[i];
                if (p != null && IlGuardHelper.MethodEquals(p.PatchMethod, expectedPatch)) {
                    return true;
                }
            }
            return false;
        }

        private static bool HasAnyHarmonyPatchOnMethod(MethodBase method) {
            if (method == null) return false;
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return false;
            return (info.Prefixes != null && info.Prefixes.Count > 0) ||
                   (info.Postfixes != null && info.Postfixes.Count > 0) ||
                   (info.Transpilers != null && info.Transpilers.Count > 0) ||
                   (info.Finalizers != null && info.Finalizers.Count > 0);
        }

        internal static bool VerifyFontApplierEntryMethod(
            MethodBase entryMethod,
            MethodInfo requiredCallee,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (entryMethod == null || requiredCallee == null) {
                reason = "ApplierEntryOrCalleeNull";
                return false;
            }
            MethodBody body;
            try {
                body = entryMethod.GetMethodBody();
            } catch (Exception ex) {
                reason = "MethodBodyReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (body == null || body.ExceptionHandlingClauses == null || body.ExceptionHandlingClauses.Count == 0) {
                reason = "ApplierEntryLacksEhClause";
                return false;
            }

            List<CodeInstruction> il;
            try {
                il = instructionReader != null ? instructionReader(entryMethod) : PatchProcessor.GetOriginalInstructions(entryMethod);
            } catch (Exception ex) {
                reason = "ApplierIlReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (il == null || il.Count < 10) {
                reason = "ApplierIlTooShort";
                return false;
            }

            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt)) continue;
                MethodInfo callee = ci.operand as MethodInfo;
                if (callee != null && IlGuardHelper.MethodEquals(callee, requiredCallee)) {
                    return true;
                }
            }

            reason = "ApplierMissingExpectedCallee:" + requiredCallee.Name;
            return false;
        }

        internal static bool VerifySingleForwardingIl(
            MethodBase wrapper,
            MethodInfo expectedTarget,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (wrapper == null || expectedTarget == null) {
                reason = "WrapperOrTargetNull";
                return false;
            }
            List<CodeInstruction> il;
            try {
                il = instructionReader != null ? instructionReader(wrapper) : PatchProcessor.GetOriginalInstructions(wrapper);
            } catch (Exception ex) {
                reason = "IlReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (il == null || il.Count < 3 || il.Count > 8) {
                reason = "ForwardingIlCountUnexpected(" + (il != null ? il.Count.ToString() : "null") + ")";
                return false;
            }

            bool sawArg0 = false;
            bool sawCall = false;
            bool sawRet = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.blocks != null && ci.blocks.Count > 0)) {
                    reason = "UnexpectedBlockInForwarder";
                    return false;
                }
                if (ci.opcode == OpCodes.Nop) continue;
                if (!sawArg0 && ci.opcode == OpCodes.Ldarg_0) {
                    sawArg0 = true;
                    continue;
                }
                if (sawArg0 && !sawCall && ci.opcode == OpCodes.Call && IlGuardHelper.MethodEquals(ci.operand as MethodInfo, expectedTarget)) {
                    sawCall = true;
                    continue;
                }
                if (sawArg0 && sawCall && !sawRet && ci.opcode == OpCodes.Ret) {
                    sawRet = true;
                    continue;
                }
                reason = "UnexpectedInstructionInForwarder:" + ci.opcode.Name;
                return false;
            }

            if (!sawArg0 || !sawCall || !sawRet) {
                reason = "IncompleteForwarderPattern";
                return false;
            }
            return true;
        }

        internal static bool VerifyApplyPlayableHighlightIl(
            MethodInfo mApply,
            Type frameRegistryType,
            Type hlPatchType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (mApply == null || frameRegistryType == null || hlPatchType == null) {
                reason = "HighlightMetaMissing";
                return false;
            }
            List<CodeInstruction> il;
            try {
                il = instructionReader != null ? instructionReader(mApply) : PatchProcessor.GetOriginalInstructions(mApply);
            } catch (Exception ex) {
                reason = "ApplyHighlightIlReadFailed:" + ex.GetType().Name;
                return false;
            }
            if (il == null || il.Count < 30) {
                reason = "ApplyHighlightIlTooShort";
                return false;
            }

            MethodInfo mTryGetEntry = frameRegistryType.GetMethod("TryGetEntry", BindingFlags.Public | BindingFlags.Static);
            MethodInfo mResolveVis = hlPatchType.GetMethod("ResolveHandHighlightVisibility", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mEval = hlPatchType.GetMethod("EvaluateNativeHandHighlightState", BindingFlags.NonPublic | BindingFlags.Static);

            bool sawScopeCheck = false;
            bool sawEval = false;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt)) continue;
                MethodInfo callee = ci.operand as MethodInfo;
                if (callee == null) continue;
                if ((mTryGetEntry != null && IlGuardHelper.MethodEquals(callee, mTryGetEntry)) ||
                    (mResolveVis != null && IlGuardHelper.MethodEquals(callee, mResolveVis))) {
                    sawScopeCheck = true;
                }
                if (mEval != null && IlGuardHelper.MethodEquals(callee, mEval)) {
                    sawEval = true;
                }
            }

            if (!sawScopeCheck) {
                reason = "ApplyHighlightMissingRegistryScopeCall";
                return false;
            }
            if (!sawEval) {
                reason = "ApplyHighlightMissingEvaluateCall";
                return false;
            }
            return true;
        }
    }
}
