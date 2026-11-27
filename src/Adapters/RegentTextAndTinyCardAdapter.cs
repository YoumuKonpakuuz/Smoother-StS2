using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    internal struct RegentTextScopeStats {
        public bool Installed;
        public string StatusTag;
        public long ApplySkipCalls;
        public long ClearAllSkipCalls;
        public long PassthroughCalls;
        public string FailureReason;
    }

    internal struct RegentTinyCardScopeStats {
        public bool SpoofInstalled;
        public string SpoofStatusTag;
        public string SpoofFailureReason;
        public bool BannerInstalled;
        public string BannerStatusTag;
        public string BannerFailureReason;
        public int AncientCardCount;
        public long SpoofMissSkips;
        public long BannerMissSkips;
        public long BannerPassthroughCalls;
    }

    /// <summary>
    /// Scopes RegentCardsAnimeRework text overlay allocation and audits Ancient spoof / TinyCard branches:
    /// 1) RegentTextScope: zero-alloc early exit on CardTextPresentation.Apply (no-op inputs + no prior state)
    ///    and CardTextPresentation.ClearAll (no prior state).
    /// 2) RegentUiSpoofScope: CardUiModeSpoofPatch.Postfix (66B IL) is pre-inlined into DMD&lt;CardModel::get_Rarity&gt;
    ///    before attach -> conservatively skipped (Skipped(PreInlined)) without touching 3rd-party patch chains.
    /// 3) RegentTinyCardScope: TinyCardBannerColorPatch.Postfix receives only CardRarity (no CardModel param);
    ///    per design rule, preserve original logic without adding ambient/global context passing (Skipped(NoModelParam)).
    /// </summary>
    internal static class RegentTextAndTinyCardAdapter {
        private const string TextAdapterName = "RegentTextScope";
        private const string UiSpoofAdapterName = "RegentUiSpoofScope";
        private const string TinyCardAdapterName = "RegentTinyCardScope";

        private static readonly object LifecycleSync = new object();

        // TextScope state
        private static bool _textTerminal;
        private static bool _textActive;
        private static string _textStatusTag = "NotInstalled";
        private static string _textFailureReason;
        private static long _textApplySkips;
        private static long _textClearSkips;
        private static long _textPassthroughs;

        private static object _textStatesObj;
        private static Func<object, object, bool> _fnHasTextState;
        private static Func<object, bool> _fnDocHasFormatting;

        // UiSpoof + TinyCard audit state (conservatively skipped without mounting hooks)
        private static bool _spoofTerminal;
        private static string _spoofStatusTag = "NotInstalled";
        private static string _spoofFailureReason;

        private static bool _tinyTerminal;
        private static string _tinyStatusTag = "NotInstalled";
        private static string _tinyFailureReason;
        private static int _ancientCardCount;

        private static readonly Func<Assembly, PatchRegistry, bool> DeferredInstallDelegate = TryInstall;

        private static WeakReference _deferredAssembly;
        internal static object LifecycleSyncForTest { get { return LifecycleSync; } }

        public static RegentTextScopeStats GetTextStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentTextScopeStats {
                    Installed = _textActive,
                    StatusTag = _textStatusTag,
                    ApplySkipCalls = Interlocked.Read(ref _textApplySkips),
                    ClearAllSkipCalls = Interlocked.Read(ref _textClearSkips),
                    PassthroughCalls = Interlocked.Read(ref _textPassthroughs),
                    FailureReason = _textFailureReason
                };
            }
        }

        public static RegentTinyCardScopeStats GetTinyCardStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentTinyCardScopeStats {
                    SpoofInstalled = false,
                    SpoofStatusTag = _spoofStatusTag,
                    SpoofFailureReason = _spoofFailureReason,
                    BannerInstalled = false,
                    BannerStatusTag = _tinyStatusTag,
                    BannerFailureReason = _tinyFailureReason,
                    AncientCardCount = _ancientCardCount,
                    SpoofMissSkips = 0L,
                    BannerMissSkips = 0L,
                    BannerPassthroughCalls = 0L
                };
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _textTerminal = false;
                _textActive = false;
                _textStatusTag = "NotInstalled";
                _textFailureReason = null;
                _textStatesObj = null;
                _fnHasTextState = null;
                _fnDocHasFormatting = null;

                _spoofTerminal = false;
                _spoofStatusTag = "NotInstalled";
                _spoofFailureReason = null;

                _tinyTerminal = false;
                _tinyStatusTag = "NotInstalled";
                _tinyFailureReason = null;
                _ancientCardCount = 0;

                Volatile.Write(ref _deferredAssembly, null);
            }
            Interlocked.Exchange(ref _textApplySkips, 0L);
            Interlocked.Exchange(ref _textClearSkips, 0L);
            Interlocked.Exchange(ref _textPassthroughs, 0L);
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
                typeof(NTinyCard),
                typeof(CardModel),
                typeof(CardPoolModel),
                typeof(CardRarity),
                null
            );
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableRegentFontLookup) return false;
            return RegentCommon.TryCompleteDeferredAssemblyInstall(LifecycleSync, ref _deferredAssembly, registry, DeferredInstallDelegate);
        }

        internal static bool TryInstallInternal(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type tinyCardType,
            Type cardModelType,
            Type cardPoolModelType,
            Type cardRarityType,
            Func<MethodBase, List<CodeInstruction>> instructionReader
        ) {
            if (regentAssembly == null || registry == null || string.IsNullOrEmpty(nsPrefix) ||
                cardType == null || tinyCardType == null || cardModelType == null ||
                cardPoolModelType == null || cardRarityType == null) {
                return false;
            }

            bool needRetry = false;
            bool installedAny = false;

            if (CompatConfig.EnableRegentTextScope) {
                if (TryInstallTextScope(regentAssembly, registry, nsPrefix, cardType)) {
                    installedAny = true;
                }
            } else {
                MarkTextTerminal(false, "Disabled", null);
            }

            if (CompatConfig.EnableRegentTinyCardScope) {
                bool pendingInit;
                AuditSpoofAndTinyCardFallback(regentAssembly, registry, nsPrefix, tinyCardType, cardModelType, cardRarityType, out pendingInit);
                if (pendingInit) needRetry = true;
            } else {
                MarkSpoofTerminal("Disabled", null);
                MarkTinyTerminal("Disabled", null);
            }

            lock (LifecycleSync) {
                Volatile.Write(ref _deferredAssembly, needRetry ? new WeakReference(regentAssembly) : null);
            }
            return installedAny;
        }

        // =========================================================================
        // Sub-adapter E: CardTextPresentation Early-Exit Scope
        // =========================================================================

        private static bool TryInstallTextScope(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType
        ) {
            lock (LifecycleSync) {
                if (_textTerminal) return false;
            }
            if (registry.CheckRestartRequiredForModReload(TextAdapterName, regentAssembly)) {
                MarkTextTerminal(false, "RestartRequired", "Mod reload requires restart");
                return false;
            }
            string adapterKey = PatchRegistry.BuildModuleKey(TextAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type presType = regentAssembly.GetType(nsPrefix + ".CardTextPresentation", false);
            Type docType = regentAssembly.GetType(nsPrefix + ".FormattedTextDocument", false);
            if (presType == null || docType == null) {
                RecordTextUnsupported(registry, adapterKey, "CardTextPresentation", "CardTextPresentation or FormattedTextDocument missing");
                return false;
            }

            FieldInfo fStates = presType.GetField("States", BindingFlags.NonPublic | BindingFlags.Static);
            object statesObj = fStates != null ? fStates.GetValue(null) : null;
            MethodInfo mStatesTryGet = statesObj != null ? statesObj.GetType().GetMethod("TryGetValue", BindingFlags.Public | BindingFlags.Instance) : null;

            PropertyInfo pHasFmt = docType.GetProperty("HasFormatting", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            MethodInfo mHasFmtGet = pHasFmt != null ? pHasFmt.GetGetMethod(true) : null;

            Type[] applyParams = new Type[] {
                cardType,
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(string),
                docType,
                docType,
                docType,
                typeof(bool?)
            };
            MethodInfo mApply = RegentCommon.ResolveStaticMethod(presType, "Apply", typeof(void), applyParams);
            MethodInfo mClearAll = RegentCommon.ResolveStaticMethod(presType, "ClearAll", typeof(void), new Type[] { cardType });

            if (statesObj == null || mStatesTryGet == null || mHasFmtGet == null || mApply == null || mClearAll == null) {
                RecordTextUnsupported(registry, adapterKey, "CardTextPresentation.Members", "Expected States/Apply/ClearAll/HasFormatting missing");
                return false;
            }

            if (RegentCommon.HasAnyHarmonyPatchOnMethod(mApply) || RegentCommon.HasAnyHarmonyPatchOnMethod(mClearAll)) {
                RecordTextSkip(registry, adapterKey, "CardTextPresentation", "ExternalPatchOnTextPresentation");
                return false;
            }

            MethodInfo preApply = typeof(RegentTextAndTinyCardAdapter).GetMethod("TextApplyEarlyExitPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preClear = typeof(RegentTextAndTinyCardAdapter).GetMethod("TextClearAllEarlyExitPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            if (preApply == null || preClear == null) {
                RecordTextUnsupported(registry, adapterKey, "TextScopeHooks", "Internal text scope hooks missing");
                return false;
            }

            Type stateType = presType.GetNestedType("State", BindingFlags.Public | BindingFlags.NonPublic);
            Func<object, object, bool> fnHasState = stateType != null
                ? BuildTryGetStateExistsDelegate(statesObj.GetType(), cardType, stateType, mStatesTryGet)
                : null;
            Func<object, bool> fnDocFmt = BuildDocHasFormattingDelegate(docType, mHasFmtGet);
            if (fnHasState == null || fnDocFmt == null) {
                RecordTextUnsupported(registry, adapterKey, "CardTextPresentation.Delegates", "Failed to build zero-alloc text state check delegates");
                return false;
            }

            lock (LifecycleSync) {
                _textStatesObj = statesObj;
                _fnHasTextState = fnHasState;
                _fnDocHasFormatting = fnDocFmt;
            }
            _textActive = true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatch(adapterKey, "CardTextPresentation.Apply", mApply, preApply, null, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatch(adapterKey, "CardTextPresentation.ClearAll", mClearAll, preClear, null, null, applied)) return AdapterInstallResult.Failed;
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                MarkTextTerminal(true, "Active(EarlyExit)", null);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] Regent CardTextPresentation early-exit scope installed.");
                return true;
            }

            AdapterState st = registry.GetAdapterState(adapterKey);
            MarkTextTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", "Install failed; state=" + st);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] Regent CardTextPresentation scope inactive (" + st + ").");
            return false;
        }

        private static bool TextApplyEarlyExitPrefix(
            object __0,
            string __2,
            string __3,
            string __4,
            object __5,
            object __6,
            object __7,
            bool? __8
        ) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentTextScope || !Volatile.Read(ref _textActive)) {
                return true;
            }
            if (__0 == null || !RegentCommon.IsValidObject(__0)) {
                return false;
            }
            if (__8.HasValue ||
                !string.IsNullOrWhiteSpace(__2) ||
                !string.IsNullOrWhiteSpace(__3) ||
                !string.IsNullOrWhiteSpace(__4) ||
                HasDocFormatting(__5) ||
                HasDocFormatting(__6) ||
                HasDocFormatting(__7) ||
                HasExistingTextState(__0)) {
                if (CompatConfig.EnableBasicDiagnostics || RegentCommon.TestValidityOverride != null) {
                    Interlocked.Increment(ref _textPassthroughs);
                }
                return true;
            }

            if (CompatConfig.EnableBasicDiagnostics || RegentCommon.TestValidityOverride != null) {
                Interlocked.Increment(ref _textApplySkips);
            }
            return false;
        }

        private static bool TextClearAllEarlyExitPrefix(object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentTextScope || !Volatile.Read(ref _textActive)) {
                return true;
            }
            if (__0 == null || !HasExistingTextState(__0)) {
                if (CompatConfig.EnableBasicDiagnostics || RegentCommon.TestValidityOverride != null) {
                    Interlocked.Increment(ref _textClearSkips);
                }
                return false;
            }
            return true;
        }

        private static bool HasDocFormatting(object docObj) {
            if (docObj == null) return false;
            Func<object, bool> fn = _fnDocHasFormatting;
            return fn != null && fn(docObj);
        }

        private static bool HasExistingTextState(object cardNode) {
            object tbl = _textStatesObj;
            Func<object, object, bool> fn = _fnHasTextState;
            if (tbl == null || fn == null || cardNode == null) return cardNode != null;
            return fn(tbl, cardNode);
        }

        private static Func<object, object, bool> BuildTryGetStateExistsDelegate(Type tblType, Type cardType, Type stateType, MethodInfo mTryGet) {
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentTextHasState",
                    typeof(bool),
                    new Type[] { typeof(object), typeof(object) },
                    typeof(RegentTextAndTinyCardAdapter).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                LocalBuilder locState = il.DeclareLocal(stateType);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, tblType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Castclass, cardType);
                il.Emit(OpCodes.Ldloca_S, locState);
                il.Emit(OpCodes.Callvirt, mTryGet);
                il.Emit(OpCodes.Ret);
                return (Func<object, object, bool>)dm.CreateDelegate(typeof(Func<object, object, bool>));
            } catch {
                return null;
            }
        }

        private static Func<object, bool> BuildDocHasFormattingDelegate(Type docType, MethodInfo mHasFmtGet) {
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentDocHasFormatting",
                    typeof(bool),
                    new Type[] { typeof(object) },
                    typeof(RegentTextAndTinyCardAdapter).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, docType);
                il.Emit(OpCodes.Callvirt, mHasFmtGet);
                il.Emit(OpCodes.Ret);
                return (Func<object, bool>)dm.CreateDelegate(typeof(Func<object, bool>));
            } catch {
                return null;
            }
        }

        // =========================================================================
        // Sub-adapters F1 & F2: Conservative Rollback Audit (Zero Hooks Mounted)
        // =========================================================================

        private static void AuditSpoofAndTinyCardFallback(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type tinyCardType,
            Type cardModelType,
            Type cardRarityType,
            out bool pendingInit
        ) {
            pendingInit = false;

            Type frameReg = regentAssembly.GetType(nsPrefix + ".FrameReplacementRegistry", false);
            Type entryType = frameReg != null ? frameReg.GetNestedType("FrameReplacementEntry", BindingFlags.Public | BindingFlags.NonPublic) : null;
            FieldInfo fLoaded = frameReg != null ? frameReg.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static) : null;
            FieldInfo fEntries = frameReg != null ? frameReg.GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static) : null;
            PropertyInfo pUiMode = entryType != null ? entryType.GetProperty("UiMode", BindingFlags.Public | BindingFlags.Instance) : null;

            if (frameReg != null && fLoaded != null && fLoaded.FieldType == typeof(bool) && !(bool)fLoaded.GetValue(null)) {
                pendingInit = true;
                lock (LifecycleSync) {
                    if (!_spoofTerminal) {
                        _spoofStatusTag = "WaitingForInit";
                        _spoofFailureReason = "FrameReplacementRegistry._loaded is false";
                    }
                    if (!_tinyTerminal) {
                        _tinyStatusTag = "WaitingForInit";
                        _tinyFailureReason = "FrameReplacementRegistry._loaded is false";
                    }
                }
                return;
            }

            if (fEntries != null && pUiMode != null) {
                IDictionary entries = fEntries.GetValue(null) as IDictionary;
                if (entries != null) {
                    int ancientCount = 0;
                    IDictionaryEnumerator en = entries.GetEnumerator();
                    while (en.MoveNext()) {
                        string key = en.Key as string;
                        object val = en.Value;
                        if (string.IsNullOrWhiteSpace(key) || val == null) continue;
                        if (string.Equals(pUiMode.GetValue(val, null) as string, "Ancient", StringComparison.OrdinalIgnoreCase)) {
                            ancientCount++;
                        }
                    }
                    lock (LifecycleSync) {
                        _ancientCardCount = ancientCount;
                    }
                }
            }

            lock (LifecycleSync) {
                if (!_spoofTerminal) {
                    Type spoofType = regentAssembly.GetType(nsPrefix + ".CardUiModeSpoofPatch", false);
                    MethodInfo mPostfix = spoofType != null
                        ? RegentCommon.ResolveStaticMethod(spoofType, "Postfix", typeof(void), new Type[] { cardModelType, cardRarityType.MakeByRefType() })
                        : null;
                    MethodBody body = null;
                    try { if (mPostfix != null) body = mPostfix.GetMethodBody(); } catch {}
                    byte[] ilBytes = body != null ? body.GetILAsByteArray() : null;
                    int ilLen = ilBytes != null ? ilBytes.Length : 0;
                    string reason = mPostfix == null ? "CardUiModeSpoofPatch.Postfix missing" : "PreInlinedSmallWrapper(il=" + ilLen + "B)";
                    _spoofTerminal = true;
                    _spoofStatusTag = mPostfix == null ? "Unsupported" : "Skipped(PreInlined)";
                    _spoofFailureReason = reason;
                    registry.Record(PatchRegistry.BuildModuleKey(UiSpoofAdapterName, regentAssembly), "CardUiModeSpoofPatch.Postfix", HookInstallStatus.Unsupported, reason);
                }

                if (!_tinyTerminal) {
                    Type tinyPatchType = regentAssembly.GetType(nsPrefix + ".TinyCardBannerColorPatch", false);
                    MethodInfo mGetBanner = RegentCommon.ResolveInstanceMethod(tinyCardType, "GetBannerColor", new Type[] { cardRarityType });
                    string tinyReason = (tinyPatchType != null && mGetBanner != null)
                        ? "NoCardModelParamInGetBannerColor"
                        : "TinyCardBannerColorPatch or GetBannerColor missing";
                    _tinyTerminal = true;
                    _tinyStatusTag = (tinyPatchType != null && mGetBanner != null) ? "Skipped(NoModelParam)" : "Unsupported";
                    _tinyFailureReason = tinyReason;
                    registry.Record(PatchRegistry.BuildModuleKey(TinyCardAdapterName, regentAssembly), "TinyCardBannerColorPatch.Postfix", HookInstallStatus.Unsupported, tinyReason);
                }
            }
        }

        private static void RecordTextUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkTextTerminal(false, "Unsupported", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void RecordTextSkip(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkTextTerminal(false, "Skipped(" + reason + ")", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkTextTerminal(bool active, string statusTag, string reason) {
            lock (LifecycleSync) {
                _textTerminal = true;
                _textActive = active;
                _textStatusTag = statusTag;
                _textFailureReason = reason;
            }
        }

        private static void MarkSpoofTerminal(string statusTag, string reason) {
            lock (LifecycleSync) {
                _spoofTerminal = true;
                _spoofStatusTag = statusTag;
                _spoofFailureReason = reason;
            }
        }

        private static void MarkTinyTerminal(string statusTag, string reason) {
            lock (LifecycleSync) {
                _tinyTerminal = true;
                _tinyStatusTag = statusTag;
                _tinyFailureReason = reason;
            }
        }
    }
}
