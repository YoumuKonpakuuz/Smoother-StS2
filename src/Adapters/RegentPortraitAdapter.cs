using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    internal struct RegentTextureCacheSafetyStats {
        public bool Installed;
        public string StatusTag;
        public int PatchedSites;
        public long CacheEvictions;
        public string FailureReason;
    }

    internal struct RegentPortraitSafetyStats {
        public bool Installed;
        public string StatusTag;
        public long SkippedDisposed;
        public long PurgedStateEntries;
        public string FailureReason;
    }

    internal struct RegentPortraitScopeStats {
        public bool Installed;
        public string StatusTag;
        public long MissSkipCalls;
        public long HitApplyCalls;
        public long AnimReusedCalls;
        public long StateRestoredCalls;
        public long AmbiguousPreservedCalls;
        public string FailureReason;
    }

    internal interface IRegentPortraitTestAccessor {
        object GetModel(object cardNode);
        ulong GetCardInstanceId(object cardNode);
        int GetLogicalCardKey(object modelObj);
        void GetPortraitRects(object cardNode, out object portraitRect, out object ancientPortraitRect);
        object GetRectTexture(object rectObj);
        void SetRectTexture(object rectObj, object textureObj);
        bool GetRectVisible(object rectObj);
        void SetRectVisible(object rectObj, bool visible);
        int GetRectStretchMode(object rectObj);
        void SetRectStretchMode(object rectObj, int mode);
        string ResolveCardId(object modelObj);
        bool TryResolveReplacementTexture(object modelObj, string cardId, ulong instanceId, int logicalCardKey, out object textureObj);
        bool HasAnimation(string cardId);
        void BindAnimation(string cardId, object rect1, object rect2);
        void UnbindAnimationTargets(object rect1, object rect2);
        void ApplyAnimationFrame(object sessionObj);
        IDictionary GetAnimSessions();
        object GetAnimSessionEntry(object sessionObj);
        string GetAnimSessionCardId(object sessionObj);
        int GetAnimSessionFrameIndex(object sessionObj);
        IList GetAnimSessionBindings(object sessionObj);
        int GetAnimEntryFrameCount(object entryObj);
        string GetAnimFrameImage(object entryObj, int frameIndex);
        object LoadAnimTexture(string path);
        object GetAnimBindingTarget(object bindingObj);
        object CreateAnimBinding(ulong targetId, object targetRect);
        void UpdatePortraitBlurParams(object cardNode);
        object ReadStateTexture(object portraitStateObj);
        int ReadStateStretchMode(object portraitStateObj);
        void InvokeOriginalRemember(string cardId, object rectObj, object cacheObj);
        void InvokeOriginalRestore(string cardId, object rectObj, object cacheObj);
        void InvokeOriginalClearGenerated(string cardId, object rectObj, object cacheObj);
        void InvokeOriginalApplyPortraitTexture(object rectObj, object texObj);
    }

    /// <summary>
    /// Isolates RegentCardsAnimeRework portrait/animation stability and scope into 3 independent sub-adapters:
    /// 1) RegentTextureCacheSafety: O(1) stale-entry eviction for static replacement/animation/random texture caches.
    /// 2) RegentPortraitSafety: IsInstanceValid guard &amp; dead-cache purging for PortraitPatch (independent of EnableRegentFontLookup).
    /// 3) RegentPortraitScope: per-(node, model, layer, displayToken) snapshot ownership, pre-write takeover revocation,
    ///    per-channel Visible/Stretch preservation, reentrancy-safe animation loop, and miss fast-skip (0B steady state).
    /// </summary>
    internal static class RegentPortraitAdapter {
        private sealed class AnimBindingOwnership {
            public long Token;
            public string CardId;
            public PortraitLayerState Layer;
            public WeakReference CardNodeRef;
            public WeakReference ModelRef;
            public volatile bool Invalidated;
        }

        private sealed class PortraitLayerState {
            public bool Active;
            public long StateEpoch;
            public WeakReference ModelRef;
            public string CardId;
            public long BindingToken;

            public bool TexSnapCaptured;
            public object OriginalTexture;
            public bool VisSnapCaptured;
            public bool OriginalVisible;
            public bool StretchSnapCaptured;
            public int OriginalStretchMode;

            public bool HasCommittedTex;
            public object LastWrittenTex;
            public bool ExternalTextureTakeover;
            public bool HasCommittedVisibility;
            public bool LastWrittenVisible;
            public bool HasCommittedStretch;
            public int LastWrittenStretch;

            public bool HasAnimBinding;
            public string BoundAnimCardId;
            public object BoundBinding;
            public AnimBindingOwnership BoundOwnership;

            public void ClearOwnership() {
                StateEpoch++;
                Active = false;
                ModelRef = null;
                CardId = null;
                BindingToken = 0L;
                TexSnapCaptured = false;
                OriginalTexture = null;
                VisSnapCaptured = false;
                OriginalVisible = false;
                StretchSnapCaptured = false;
                OriginalStretchMode = 0;
                HasCommittedTex = false;
                LastWrittenTex = null;
                ExternalTextureTakeover = false;
                HasCommittedVisibility = false;
                LastWrittenVisible = false;
                HasCommittedStretch = false;
                LastWrittenStretch = 0;
                HasAnimBinding = false;
                BoundAnimCardId = null;
                BoundBinding = null;
                if (BoundOwnership != null) {
                    BoundOwnership.Invalidated = true;
                    BoundOwnership = null;
                }
            }
        }

        private sealed class PortraitNodeState {
            public readonly PortraitLayerState Portrait = new PortraitLayerState();
            public readonly PortraitLayerState AncientPortrait = new PortraitLayerState();
            public long DisplayEpoch;
            public bool CountedActive;

            public bool AnyTracked {
                get { return Portrait.Active || Portrait.HasAnimBinding || AncientPortrait.Active || AncientPortrait.HasAnimBinding; }
            }
        }

        private sealed class PendingBindSpec {
            public string CardId;
            public object CardNode;
            public WeakReference CardNodeRef;
            public WeakReference ModelRef;
            public object Rect1;
            public PortraitLayerState Layer1;
            public long Token1;
            public object Rect2;
            public PortraitLayerState Layer2;
            public long Token2;
        }

        private struct DeferredRemoveItem {
            public object Binding;
            public long Token;
        }

        private struct DeferredAddItem {
            public object Binding;
            public AnimBindingOwnership Ownership;
        }

        private sealed class ActiveSessionEnumFrame {
            public object Session;
            public string SessionCardId;
            public IList Bindings;
            public readonly List<DeferredRemoveItem> DeferredRemoves = new List<DeferredRemoveItem>(4);
            public readonly List<DeferredAddItem> DeferredAdds = new List<DeferredAddItem>(4);

            public void Reset(object session, string cardId, IList bindings) {
                Session = session;
                SessionCardId = cardId;
                Bindings = bindings;
                DeferredRemoves.Clear();
                DeferredAdds.Clear();
            }
        }

        private delegate bool TryResolvePortraitDel(CardModel model, string cardId, ulong instanceId, int logicalCardKey, out Texture2D texture);

        private const string CacheAdapterName = "RegentTextureCacheSafety";
        private const string SafetyAdapterName = "RegentPortraitSafety";
        private const string ScopeAdapterName = "RegentPortraitScope";
        private const int RegentStretchMode = 6;

        private static readonly object LifecycleSync = new object();
        private static long _nextBindingToken = 100L;

        // Sub-adapter A: Texture cache safety
        private static bool _cacheTerminal;
        private static bool _cacheActive;
        private static string _cacheStatusTag = "NotInstalled";
        private static string _cacheFailureReason;
        private static int _cachePatchedSites;

        // Sub-adapter B: Portrait safety (default-state + apply guard)
        private static bool _safetyTerminal;
        private static bool _safetyActive;
        private static string _safetyStatusTag = "NotInstalled";
        private static string _safetyFailureReason;
        private static long _safetySkippedDisposed;
        private static long _safetyPurgedEntries;

        // Sub-adapter C: Portrait scope
        private static bool _scopeTerminal;
        private static bool _scopeActive;
        private static bool _animHooksInstalled;
        private static string _scopeStatusTag = "NotInstalled";
        private static string _scopeFailureReason;
        private static long _scopeMissSkips;
        private static long _scopeHitApplies;
        private static long _scopeAnimReused;
        private static long _scopeRestores;
        private static long _scopeAmbiguousPreserved;

        private static readonly Func<Assembly, PatchRegistry, bool> DeferredInstallDelegate = TryInstall;

        private static WeakReference _deferredAssembly;
        internal static object LifecycleSyncForTest { get { return LifecycleSync; } }
        private static IRegentPortraitTestAccessor _testAccessor;
        private static int _expectedMainThreadId;

        // Reflection metadata (for IL transpilers & static setup)
        private static PropertyInfo _pStateTexture;
        private static PropertyInfo _pStateStretch;
        private static MethodInfo _mOrigRemember;
        private static MethodInfo _mOrigRestore;
        private static MethodInfo _mOrigClearGen;
        private static MethodInfo _mOrigApplyTex;
        private static Action<string, object, object> _dOrigRemember;
        private static Action<string, object, object> _dOrigRestore;
        private static Action<string, object, object> _dOrigClearGen;
        private static Action<object, object> _dOrigApplyTex;

        // Live Regent registry dicts
        private static IDictionary _cardEntries;
        private static IDictionary _cardUpgradeEntries;
        private static IDictionary _animEntries;
        private static IDictionary _animSessions;
        private static IDictionary _randomRecords;

        // Zero-alloc compiled startup delegates
        private static Func<object, object> _dGetPortraitRect;
        private static Func<object, object> _dGetAncientRect;
        private static Action<object> _dUpdateBlurParams;
        private static Func<CardModel, string> _dResolveCardId;
        private static TryResolvePortraitDel _dTryResolveTex;
        private static Func<string, bool> _dHasAnimation;
        private static Func<string, TextureRect[], bool> _dBindAnim;
        private static Func<string, Texture2D> _dAnimLoadTexture;
        private static Action<object> _dApplyCurrentFrame;

        private static Func<object, object> _dGetAnimSessionCardId;
        private static Func<object, object> _dGetAnimSessionEntry;
        private static Func<object, int> _dGetAnimSessionFrameIndex;
        private static Func<object, object> _dGetAnimSessionBindings;
        private static Func<object, object> _dGetAnimEntryFrames;
        private static Func<object, object> _dGetAnimFrameImage;
        private static Func<object, object> _dGetAnimBindingTarget;
        private static Func<ulong, object, object> _dCreateAnimBinding;

        // Per-node / per-binding tracking (ConditionalWeakTable never pins NCard or AnimationBinding)
        private static ConditionalWeakTable<object, PortraitNodeState> _nodeStates;
        private static ConditionalWeakTable<object, AnimBindingOwnership> _bindingOwnership;
        private static int _activeTrackedNodeCount;

        // Thread-local bind/enumeration/tick guards (zero allocation during steady ticks)
        [ThreadStatic]
        private static PendingBindSpec _pendingBind;

        [ThreadStatic]
        private static List<ActiveSessionEnumFrame> _activeEnumFrames;

        [ThreadStatic]
        private static List<string> _sweepSessionKeys;

        [ThreadStatic]
        private static int _tickDepth;

        [ThreadStatic]
        private static bool _pendingEmptySessionSweep;

        public static RegentTextureCacheSafetyStats GetCacheSafetyStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentTextureCacheSafetyStats {
                    Installed = _cacheActive,
                    StatusTag = _cacheStatusTag,
                    PatchedSites = _cachePatchedSites,
                    CacheEvictions = RegentCommon.EvictedCacheTextures,
                    FailureReason = _cacheFailureReason
                };
            }
        }

        public static RegentPortraitSafetyStats GetPortraitSafetyStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentPortraitSafetyStats {
                    Installed = _safetyActive,
                    StatusTag = _safetyStatusTag,
                    SkippedDisposed = Interlocked.Read(ref _safetySkippedDisposed),
                    PurgedStateEntries = Interlocked.Read(ref _safetyPurgedEntries),
                    FailureReason = _safetyFailureReason
                };
            }
        }

        public static RegentPortraitScopeStats GetPortraitScopeStatsSnapshot() {
            lock (LifecycleSync) {
                return new RegentPortraitScopeStats {
                    Installed = _scopeActive,
                    StatusTag = _scopeStatusTag,
                    MissSkipCalls = Interlocked.Read(ref _scopeMissSkips),
                    HitApplyCalls = Interlocked.Read(ref _scopeHitApplies),
                    AnimReusedCalls = Interlocked.Read(ref _scopeAnimReused),
                    StateRestoredCalls = Interlocked.Read(ref _scopeRestores),
                    AmbiguousPreservedCalls = Interlocked.Read(ref _scopeAmbiguousPreserved),
                    FailureReason = _scopeFailureReason
                };
            }
        }

        internal static void ResetForTests() {
            lock (LifecycleSync) {
                _cacheTerminal = false;
                _cacheActive = false;
                _cacheStatusTag = "NotInstalled";
                _cacheFailureReason = null;
                _cachePatchedSites = 0;

                _safetyTerminal = false;
                _safetyActive = false;
                _safetyStatusTag = "NotInstalled";
                _safetyFailureReason = null;

                _scopeTerminal = false;
                _scopeActive = false;
                _animHooksInstalled = false;
                _scopeStatusTag = "NotInstalled";
                _scopeFailureReason = null;

                Volatile.Write(ref _deferredAssembly, null);
                _testAccessor = null;
                _expectedMainThreadId = 0;

                _pStateTexture = null;
                _pStateStretch = null;
                _mOrigRemember = null;
                _mOrigRestore = null;
                _mOrigClearGen = null;
                _mOrigApplyTex = null;
                _dOrigRemember = null;
                _dOrigRestore = null;
                _dOrigClearGen = null;
                _dOrigApplyTex = null;

                _cardEntries = null;
                _cardUpgradeEntries = null;
                _animEntries = null;
                _animSessions = null;
                _randomRecords = null;

                _dGetPortraitRect = null;
                _dGetAncientRect = null;
                _dUpdateBlurParams = null;
                _dResolveCardId = null;
                _dTryResolveTex = null;
                _dHasAnimation = null;
                _dBindAnim = null;
                _dAnimLoadTexture = null;
                _dApplyCurrentFrame = null;

                _dGetAnimSessionCardId = null;
                _dGetAnimSessionEntry = null;
                _dGetAnimSessionFrameIndex = null;
                _dGetAnimSessionBindings = null;
                _dGetAnimEntryFrames = null;
                _dGetAnimFrameImage = null;
                _dGetAnimBindingTarget = null;
                _dCreateAnimBinding = null;

                _nodeStates = null;
                _bindingOwnership = null;
            }
            _pendingBind = null;
            if (_activeEnumFrames != null) _activeEnumFrames.Clear();
            if (_sweepSessionKeys != null) _sweepSessionKeys.Clear();
            _tickDepth = 0;
            _pendingEmptySessionSweep = false;

            Interlocked.Exchange(ref _safetySkippedDisposed, 0L);
            Interlocked.Exchange(ref _safetyPurgedEntries, 0L);
            Interlocked.Exchange(ref _scopeMissSkips, 0L);
            Interlocked.Exchange(ref _scopeHitApplies, 0L);
            Interlocked.Exchange(ref _scopeAnimReused, 0L);
            Interlocked.Exchange(ref _scopeRestores, 0L);
            Interlocked.Exchange(ref _scopeAmbiguousPreserved, 0L);
            Interlocked.Exchange(ref _activeTrackedNodeCount, 0);
        }

        public static bool TryInstall(Assembly regentAssembly, PatchRegistry registry) {
            return TryInstallInternal(
                regentAssembly,
                registry,
                "regentCardsAnimeRework",
                typeof(NCard),
                typeof(TextureRect),
                typeof(Texture2D),
                null,
                null,
                Diagnostics.MainThreadId
            );
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            return RegentCommon.TryCompleteDeferredAssemblyInstall(LifecycleSync, ref _deferredAssembly, registry, DeferredInstallDelegate);
        }

        internal static bool TryInstallInternal(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type rectType,
            Type textureType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentPortraitTestAccessor testAccessor,
            int mainThreadId
        ) {
            if (regentAssembly == null || registry == null || string.IsNullOrEmpty(nsPrefix) ||
                cardType == null || rectType == null || textureType == null) {
                return false;
            }

            bool needRetry = false;
            bool installedAny = false;

            // 1. Replacement/Animation/Random texture cache safety (independent of EnableRegentFontLookup)
            if (CompatConfig.EnableRegentTextureCacheSafety) {
                if (TryInstallTextureCacheSafety(regentAssembly, registry, nsPrefix, textureType, instructionReader)) {
                    installedAny = true;
                }
            } else {
                MarkCacheTerminal(false, "Disabled", null, 0);
            }

            // 2. PortraitPatch safety guard (independent of EnableRegentFontLookup & independent of PortraitScope)
            if (CompatConfig.EnableRegentPortraitSafety) {
                if (TryInstallPortraitSafety(regentAssembly, registry, nsPrefix, cardType, rectType, textureType, instructionReader, testAccessor)) {
                    installedAny = true;
                }
            } else {
                MarkSafetyTerminal(false, "Disabled", null);
            }

            // 3. PortraitPatch scope narrowing & pool/model lifecycle (gated by EnableRegentFontLookup && EnableRegentPortraitScope)
            if (CompatConfig.EnableRegentFontLookup && CompatConfig.EnableRegentPortraitScope) {
                bool scopePending;
                if (TryInstallPortraitScope(regentAssembly, registry, nsPrefix, cardType, rectType, textureType, instructionReader, testAccessor, mainThreadId, out scopePending)) {
                    installedAny = true;
                }
                if (scopePending) needRetry = true;
            } else {
                lock (LifecycleSync) {
                    if (!_scopeTerminal) {
                        _scopeTerminal = true;
                        _scopeActive = false;
                        _scopeStatusTag = "Disabled";
                    }
                }
            }

            lock (LifecycleSync) {
                Volatile.Write(ref _deferredAssembly, needRetry ? new WeakReference(regentAssembly) : null);
            }
            return installedAny;
        }

        // =========================================================================
        // Sub-adapter A: Replacement / Animation / Random TextureCache Safety
        // =========================================================================

        private static bool TryInstallTextureCacheSafety(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type textureType,
            Func<MethodBase, List<CodeInstruction>> instructionReader
        ) {
            lock (LifecycleSync) {
                if (_cacheTerminal) return false;
            }
            if (registry.CheckRestartRequiredForModReload(CacheAdapterName, regentAssembly)) {
                MarkCacheTerminal(false, "RestartRequired", "Mod reload requires restart", 0);
                return false;
            }
            string adapterKey = PatchRegistry.BuildModuleKey(CacheAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type cardReg = regentAssembly.GetType(nsPrefix + ".CardReplacementRegistry", false);
            Type animReg = regentAssembly.GetType(nsPrefix + ".AnimationReplacementRegistry", false);
            Type randReg = regentAssembly.GetType(nsPrefix + ".RandomReplacementRegistry", false);
            if (cardReg == null || animReg == null || randReg == null) {
                RecordCacheUnsupported(registry, adapterKey, "TextureCacheRegistries", "Required registry type missing");
                return false;
            }

            FieldInfo fCardCache = cardReg.GetField("TextureCache", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fAnimCache = animReg.GetField("TextureCache", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fRandCache = randReg.GetField("TextureCache", BindingFlags.NonPublic | BindingFlags.Static);

            MethodInfo mTryGetTex = RegentCommon.ResolveStaticMethod(cardReg, "TryGetTexture", typeof(bool), new Type[] { typeof(string), textureType.MakeByRefType() });
            MethodInfo mTryGetUpg = RegentCommon.ResolveStaticMethod(cardReg, "TryGetUpgradeTexture", typeof(bool), new Type[] { typeof(string), typeof(bool), textureType.MakeByRefType() });
            MethodInfo mAnimLoad = RegentCommon.ResolveStaticMethod(animReg, "LoadTexture", textureType, new Type[] { typeof(string) });
            MethodInfo mRandLoad = RegentCommon.ResolveStaticMethod(randReg, "LoadTexture", textureType, new Type[] { typeof(string) });

            if (fCardCache == null || fAnimCache == null || fRandCache == null ||
                mTryGetTex == null || mTryGetUpg == null || mAnimLoad == null || mRandLoad == null) {
                RecordCacheUnsupported(registry, adapterKey, "TextureCacheMethods", "Expected TextureCache field or loader method missing");
                return false;
            }

            MethodInfo[] targets = new MethodInfo[] { mTryGetTex, mTryGetUpg, mAnimLoad, mRandLoad };
            FieldInfo[] fields = new FieldInfo[] { fCardCache, fCardCache, fAnimCache, fRandCache };
            string[] names = new string[] {
                "CardReplacementRegistry.TryGetTexture",
                "CardReplacementRegistry.TryGetUpgradeTexture",
                "AnimationReplacementRegistry.LoadTexture",
                "RandomReplacementRegistry.LoadTexture"
            };

            string reason;
            for (int i = 0; i < targets.Length; i++) {
                List<CodeInstruction> il = ReadInstructionsSafe(targets[i], instructionReader);
                int count = RegentCommon.CountAndRewriteDictTryGet(il, typeof(string), textureType, fields[i], null, out reason);
                if (count != 1) {
                    RecordCacheUnsupported(registry, adapterKey, names[i], "TextureCache IL mismatch: " + reason);
                    return false;
                }
            }

            MethodInfo transpiler = typeof(RegentPortraitAdapter).GetMethod("TextureCacheSafetyTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            if (transpiler == null) {
                RecordCacheUnsupported(registry, adapterKey, "TextureCacheSafetyTranspiler", "Transpiler missing");
                return false;
            }

            _cacheActive = true;
            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                for (int i = 0; i < targets.Length; i++) {
                    if (!registry.TryTranspile(adapterKey, names[i], targets[i], transpiler, applied)) {
                        return AdapterInstallResult.Failed;
                    }
                }
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                MarkCacheTerminal(true, "Active(4sites)", null, targets.Length);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] Regent texture cache validity guards installed (sites=4).");
                return true;
            }

            AdapterState st = registry.GetAdapterState(adapterKey);
            MarkCacheTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", "Install failed; state=" + st, 0);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] Regent texture cache validity guards inactive (" + st + ").");
            return false;
        }

        private static IEnumerable<CodeInstruction> TextureCacheSafetyTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original) {
            List<CodeInstruction> src = new List<CodeInstruction>(instructions);
            if (original == null || original.DeclaringType == null) return src;
            ParameterInfo[] ps = original.GetParameters();
            Type texType = null;
            MethodInfo mi = original as MethodInfo;
            if (mi != null && mi.ReturnType != typeof(void) && mi.ReturnType != typeof(bool)) {
                texType = mi.ReturnType;
            } else if (ps != null && ps.Length > 0) {
                Type last = ps[ps.Length - 1].ParameterType;
                if (last.IsByRef) texType = last.GetElementType();
            }
            if (texType == null) return src;

            List<CodeInstruction> dst = new List<CodeInstruction>(src.Count + 4);
            string reason;
            int n = RegentCommon.CountAndRewriteDictTryGet(src, typeof(string), texType, null, dst, out reason);
            if (n != 1) {
                return src;
            }
            return dst;
        }

        private static void RecordCacheUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkCacheTerminal(false, "Unsupported", reason, 0);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkCacheTerminal(bool active, string statusTag, string reason, int sites) {
            lock (LifecycleSync) {
                _cacheTerminal = true;
                _cacheActive = active;
                _cacheStatusTag = statusTag;
                _cacheFailureReason = reason;
                _cachePatchedSites = sites;
            }
        }

        // =========================================================================
        // Sub-adapter B: PortraitPatch Safety Transpiler (Independent Fallback)
        // =========================================================================

        private static bool TryInstallPortraitSafety(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type rectType,
            Type textureType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentPortraitTestAccessor testAccessor
        ) {
            lock (LifecycleSync) {
                if (_safetyTerminal) return false;
            }
            if (registry.CheckRestartRequiredForModReload(SafetyAdapterName, regentAssembly)) {
                MarkSafetyTerminal(false, "RestartRequired", "Mod reload requires restart");
                return false;
            }
            string adapterKey = PatchRegistry.BuildModuleKey(SafetyAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type portraitPatch = regentAssembly.GetType(nsPrefix + ".PortraitPatch", false);
            Type stateType = portraitPatch != null ? portraitPatch.GetNestedType("PortraitState", BindingFlags.Public | BindingFlags.NonPublic) : null;
            Type defaultsType = portraitPatch != null ? portraitPatch.GetNestedType("PortraitDefaults", BindingFlags.Public | BindingFlags.NonPublic) : null;
            if (portraitPatch == null || (stateType == null && defaultsType == null)) {
                RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch", "PortraitPatch or PortraitState/PortraitDefaults missing");
                return false;
            }

            MethodInfo mTryReplace = RegentCommon.ResolveStaticMethod(portraitPatch, "TryReplacePortrait", typeof(void), new Type[] { cardType });
            MethodInfo mTryOverride = RegentCommon.ResolveStaticMethod(portraitPatch, "TryOverridePortraitTexture", typeof(void), new Type[] { cardType });
            MethodInfo mApplyTex = RegentCommon.ResolveStaticMethod(portraitPatch, "ApplyPortraitTexture", typeof(void), new Type[] { rectType, textureType });

            MethodInfo mRemember = null;
            MethodInfo mRestore = null;
            MethodInfo mClearGen = null;
            PropertyInfo pTex = null;
            PropertyInfo pStretch = null;
            Type dictStateType = null;

            List<CodeInstruction> replaceIl;
            List<CodeInstruction> overrideIl;
            string err;

            if (stateType != null) {
                dictStateType = typeof(Dictionary<,>).MakeGenericType(new Type[] { typeof(string), stateType });
                mRemember = RegentCommon.ResolveStaticMethod(portraitPatch, "RememberDefaultState", typeof(void), new Type[] { typeof(string), rectType, dictStateType });
                mRestore = RegentCommon.ResolveStaticMethod(portraitPatch, "RestoreDefaultState", typeof(void), new Type[] { typeof(string), rectType, dictStateType });
                mClearGen = RegentCommon.ResolveStaticMethod(portraitPatch, "ClearGeneratedTextureIfUnrestored", typeof(void), new Type[] { typeof(string), rectType, dictStateType });

                pTex = stateType.GetProperty("Texture", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                pStretch = stateType.GetProperty("StretchMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (mTryReplace == null || mTryOverride == null || mRemember == null || mRestore == null ||
                    mClearGen == null || mApplyTex == null || pTex == null || pStretch == null) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.Methods", "Expected PortraitPatch methods or PortraitState properties missing");
                    return false;
                }

                replaceIl = ReadInstructionsSafe(mTryReplace, instructionReader);
                overrideIl = ReadInstructionsSafe(mTryOverride, instructionReader);
                if (!VerifyPortraitRewriteSites(replaceIl, mRemember, mRestore, mClearGen, mApplyTex, 2, 2, 2, 2, out err)) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.TryReplacePortrait", err);
                    return false;
                }
                if (!VerifyPortraitRewriteSites(overrideIl, mRemember, mRestore, mClearGen, mApplyTex, 0, 0, 0, 2, out err)) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.TryOverridePortraitTexture", err);
                    return false;
                }
            } else {
                FieldInfo fNodeDefaults = portraitPatch.GetField("NodeDefaults", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                Type[] ndArgs = (fNodeDefaults != null &&
                                 fNodeDefaults.FieldType.IsGenericType &&
                                 fNodeDefaults.FieldType.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>))
                    ? fNodeDefaults.FieldType.GetGenericArguments()
                    : null;
                object nodeDefaultsObj = null;
                if (fNodeDefaults != null) {
                    try { nodeDefaultsObj = fNodeDefaults.GetValue(null); } catch { nodeDefaultsObj = null; }
                }

                PropertyInfo pCardModel = cardType.GetProperty("Model", BindingFlags.Public | BindingFlags.Instance);
                Type cardModelType = pCardModel != null ? pCardModel.PropertyType : null;
                PropertyInfo pRectStretch = rectType.GetProperty("StretchMode", BindingFlags.Public | BindingFlags.Instance);
                FieldInfo fRectStretch = pRectStretch == null ? rectType.GetField("StretchMode", BindingFlags.Public | BindingFlags.Instance) : null;
                Type stretchEnumType = pRectStretch != null ? pRectStretch.PropertyType : (fRectStretch != null ? fRectStretch.FieldType : null);

                PropertyInfo pPortStretch = defaultsType.GetProperty("PortraitStretch", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                PropertyInfo pAncStretch = defaultsType.GetProperty("AncientPortraitStretch", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (ndArgs == null || ndArgs.Length != 2 || ndArgs[0] != cardType || ndArgs[1] != defaultsType || nodeDefaultsObj == null ||
                    stretchEnumType == null || cardModelType == null ||
                    pPortStretch == null || pPortStretch.PropertyType != stretchEnumType ||
                    pAncStretch == null || pAncStretch.PropertyType != stretchEnumType) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.PortraitDefaults", "NodeDefaults ConditionalWeakTable or PortraitDefaults stretch properties mismatch");
                    return false;
                }

                string unsafeMember;
                if (HasTextureOrGodotObjectMember(defaultsType, textureType, out unsafeMember)) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.PortraitDefaults", "UnsafeTextureOrGodotMember:" + unsafeMember);
                    return false;
                }

                MethodInfo mRestorePortraits = RegentCommon.ResolveStaticMethod(portraitPatch, "RestoreDefaultPortraits", typeof(void), new Type[] { cardType, rectType, rectType, cardModelType });
                MethodInfo mRestorePortraitSingle = RegentCommon.ResolveStaticMethod(portraitPatch, "RestoreDefaultPortrait", typeof(void), new Type[] { rectType, textureType, stretchEnumType });

                if (mTryReplace == null || mTryOverride == null || mApplyTex == null ||
                    mRestorePortraits == null || mRestorePortraitSingle == null) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.Methods", "Expected PortraitDefaults restore or apply methods missing");
                    return false;
                }

                if (RegentCommon.HasAnyHarmonyPatchOnMethod(mTryReplace) ||
                    RegentCommon.HasAnyHarmonyPatchOnMethod(mTryOverride) ||
                    RegentCommon.HasAnyHarmonyPatchOnMethod(mRestorePortraits) ||
                    RegentCommon.HasAnyHarmonyPatchOnMethod(mRestorePortraitSingle) ||
                    RegentCommon.HasAnyHarmonyPatchOnMethod(mApplyTex)) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.Safety", "ExternalPatchOnPortraitSafetyTarget");
                    return false;
                }

                replaceIl = ReadInstructionsSafe(mTryReplace, instructionReader);
                overrideIl = ReadInstructionsSafe(mTryOverride, instructionReader);
                if (!VerifyPortraitRewriteSites(replaceIl, null, null, null, mApplyTex, 0, 0, 0, 2, out err)) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.TryReplacePortrait", err);
                    return false;
                }
                if (!VerifyPortraitRewriteSites(overrideIl, null, null, null, mApplyTex, 0, 0, 0, 2, out err)) {
                    RecordSafetyUnsupported(registry, adapterKey, "PortraitPatch.TryOverridePortraitTexture", err);
                    return false;
                }
                int restorePortraitsCallsInReplace = CountExactMethodCalls(replaceIl, mRestorePortraits);
                int restorePortraitsCallsInOverride = CountExactMethodCalls(overrideIl, mRestorePortraits);
                if (restorePortraitsCallsInReplace != 1 || restorePortraitsCallsInOverride != 0) {
                    RecordSafetyUnsupported(
                        registry,
                        adapterKey,
                        "PortraitPatch.TryReplacePortrait",
                        string.Format("UnexpectedRestoreDefaultPortraitsCount(rep={0},ovr={1})", restorePortraitsCallsInReplace, restorePortraitsCallsInOverride)
                    );
                    return false;
                }
            }

            MethodInfo tReplace = typeof(RegentPortraitAdapter).GetMethod("TryReplaceSafetyTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo tOverride = typeof(RegentPortraitAdapter).GetMethod("TryOverrideSafetyTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            if (tReplace == null || tOverride == null) {
                RecordSafetyUnsupported(registry, adapterKey, "PortraitSafetyTranspilers", "Internal transpilers missing");
                return false;
            }

            lock (LifecycleSync) {
                if (_testAccessor == null && testAccessor != null) {
                    _testAccessor = testAccessor;
                }
                _pStateTexture = pTex;
                _pStateStretch = pStretch;
                _mOrigRemember = mRemember;
                _mOrigRestore = mRestore;
                _mOrigClearGen = mClearGen;
                _mOrigApplyTex = mApplyTex;
                if (testAccessor == null) {
                    _dOrigRemember = (mRemember != null && dictStateType != null) ? BuildStateOpDelegate(mRemember, rectType, dictStateType) : null;
                    _dOrigRestore = (mRestore != null && dictStateType != null) ? BuildStateOpDelegate(mRestore, rectType, dictStateType) : null;
                    _dOrigClearGen = (mClearGen != null && dictStateType != null) ? BuildStateOpDelegate(mClearGen, rectType, dictStateType) : null;
                    _dOrigApplyTex = BuildApplyTexDelegate(mApplyTex, rectType, textureType);
                }
            }

            _safetyActive = true;
            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryTranspile(adapterKey, "PortraitPatch.TryReplacePortrait(Safety)", mTryReplace, tReplace, applied)) {
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryTranspile(adapterKey, "PortraitPatch.TryOverridePortraitTexture(Safety)", mTryOverride, tOverride, applied)) {
                    return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                MarkSafetyTerminal(true, "Active(Transpiled)", null);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] Regent PortraitPatch resource validity guard installed.");
                return true;
            }

            AdapterState st = registry.GetAdapterState(adapterKey);
            MarkSafetyTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", "Install failed; state=" + st);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] Regent PortraitPatch safety guard inactive (" + st + ").");
            return false;
        }

        private static Action<string, object, object> BuildStateOpDelegate(MethodInfo target, Type rectType, Type dictType) {
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentStateOp_" + target.Name,
                    typeof(void),
                    new Type[] { typeof(string), typeof(object), typeof(object) },
                    typeof(RegentPortraitAdapter).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Castclass, rectType);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Castclass, dictType);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Action<string, object, object>)dm.CreateDelegate(typeof(Action<string, object, object>));
            } catch {
                return null;
            }
        }

        private static Action<object, object> BuildApplyTexDelegate(MethodInfo target, Type rectType, Type texType) {
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentApplyTex_" + target.Name,
                    typeof(void),
                    new Type[] { typeof(object), typeof(object) },
                    typeof(RegentPortraitAdapter).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, rectType);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Castclass, texType);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                return (Action<object, object>)dm.CreateDelegate(typeof(Action<object, object>));
            } catch {
                return null;
            }
        }

        private static bool HasTextureOrGodotObjectMember(Type targetType, Type textureType, out string memberDesc) {
            memberDesc = null;
            if (targetType == null) return false;
            BindingFlags bf = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            FieldInfo[] fields = targetType.GetFields(bf);
            for (int i = 0; i < fields.Length; i++) {
                Type ft = fields[i].FieldType;
                if (ft != null && ((textureType != null && textureType.IsAssignableFrom(ft)) || typeof(GodotObject).IsAssignableFrom(ft))) {
                    memberDesc = "field:" + fields[i].Name;
                    return true;
                }
            }
            PropertyInfo[] props = targetType.GetProperties(bf);
            for (int i = 0; i < props.Length; i++) {
                Type pt = props[i].PropertyType;
                if (pt != null && ((textureType != null && textureType.IsAssignableFrom(pt)) || typeof(GodotObject).IsAssignableFrom(pt))) {
                    memberDesc = "prop:" + props[i].Name;
                    return true;
                }
            }
            return false;
        }

        private static int CountExactMethodCalls(List<CodeInstruction> il, MethodInfo target) {
            if (il == null || target == null) return 0;
            int count = 0;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt)) continue;
                MethodInfo callee = ci.operand as MethodInfo;
                if (callee != null && IlGuardHelper.MethodEquals(callee, target)) {
                    count++;
                }
            }
            return count;
        }

        private static bool VerifyPortraitRewriteSites(
            List<CodeInstruction> il,
            MethodInfo mRemember,
            MethodInfo mRestore,
            MethodInfo mClearGen,
            MethodInfo mApplyTex,
            int expRemember,
            int expRestore,
            int expClearGen,
            int expApplyTex,
            out string reason
        ) {
            reason = null;
            if (il == null || il.Count == 0) {
                reason = "NullOrEmptyIl";
                return false;
            }
            int cRem = 0, cRes = 0, cClr = 0, cApp = 0;
            for (int i = 0; i < il.Count; i++) {
                CodeInstruction ci = il[i];
                if (ci == null || (ci.opcode != OpCodes.Call && ci.opcode != OpCodes.Callvirt)) continue;
                MethodInfo callee = ci.operand as MethodInfo;
                if (callee == null) continue;
                if (mRemember != null && IlGuardHelper.MethodEquals(callee, mRemember)) cRem++;
                else if (mRestore != null && IlGuardHelper.MethodEquals(callee, mRestore)) cRes++;
                else if (mClearGen != null && IlGuardHelper.MethodEquals(callee, mClearGen)) cClr++;
                else if (mApplyTex != null && IlGuardHelper.MethodEquals(callee, mApplyTex)) cApp++;
            }
            if (cRem != expRemember || cRes != expRestore || cClr != expClearGen || cApp != expApplyTex) {
                reason = string.Format(
                    "UnexpectedSiteCounts(rem={0}/{1},res={2}/{3},clr={4}/{5},app={6}/{7})",
                    cRem, expRemember, cRes, expRestore, cClr, expClearGen, cApp, expApplyTex
                );
                return false;
            }
            return true;
        }

        private static IEnumerable<CodeInstruction> TryReplaceSafetyTranspiler(IEnumerable<CodeInstruction> instructions) {
            return RewritePortraitSafetyCalls(instructions);
        }

        private static IEnumerable<CodeInstruction> TryOverrideSafetyTranspiler(IEnumerable<CodeInstruction> instructions) {
            return RewritePortraitSafetyCalls(instructions);
        }

        private static List<CodeInstruction> RewritePortraitSafetyCalls(IEnumerable<CodeInstruction> instructions) {
            List<CodeInstruction> src = new List<CodeInstruction>(instructions);
            MethodInfo safeRem = typeof(RegentPortraitAdapter).GetMethod("SafeRememberDefaultState", BindingFlags.Public | BindingFlags.Static);
            MethodInfo safeRes = typeof(RegentPortraitAdapter).GetMethod("SafeRestoreDefaultState", BindingFlags.Public | BindingFlags.Static);
            MethodInfo safeClr = typeof(RegentPortraitAdapter).GetMethod("SafeClearGeneratedTextureIfUnrestored", BindingFlags.Public | BindingFlags.Static);
            MethodInfo safeApp = typeof(RegentPortraitAdapter).GetMethod("SafeApplyPortraitTexture", BindingFlags.Public | BindingFlags.Static);

            if (safeApp == null || _mOrigApplyTex == null) {
                return src;
            }
            bool hasStateOps = _mOrigRemember != null || _mOrigRestore != null || _mOrigClearGen != null;
            if (hasStateOps && (safeRem == null || safeRes == null || safeClr == null ||
                _mOrigRemember == null || _mOrigRestore == null || _mOrigClearGen == null)) {
                return src;
            }

            List<CodeInstruction> dst = new List<CodeInstruction>(src.Count);
            for (int i = 0; i < src.Count; i++) {
                CodeInstruction ci = src[i];
                MethodInfo callee = (ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) ? (ci.operand as MethodInfo) : null;
                MethodInfo replTarget = null;
                if (callee != null) {
                    if (_mOrigRemember != null && IlGuardHelper.MethodEquals(callee, _mOrigRemember)) replTarget = safeRem;
                    else if (_mOrigRestore != null && IlGuardHelper.MethodEquals(callee, _mOrigRestore)) replTarget = safeRes;
                    else if (_mOrigClearGen != null && IlGuardHelper.MethodEquals(callee, _mOrigClearGen)) replTarget = safeClr;
                    else if (IlGuardHelper.MethodEquals(callee, _mOrigApplyTex)) replTarget = safeApp;
                }
                if (replTarget != null) {
                    CodeInstruction repl = new CodeInstruction(ci);
                    repl.opcode = OpCodes.Call;
                    repl.operand = replTarget;
                    dst.Add(repl);
                } else {
                    dst.Add(new CodeInstruction(ci));
                }
            }
            return dst;
        }

        public static void SafeRememberDefaultState(string cardId, object rectObj, object cacheObj) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentPortraitSafety || !Volatile.Read(ref _safetyActive)) {
                InvokeOrigStateOp(_dOrigRemember, _mOrigRemember, cardId, rectObj, cacheObj);
                return;
            }
            if (string.IsNullOrWhiteSpace(cardId) || rectObj == null || !RegentCommon.IsValidObject(rectObj)) {
                return;
            }
            IDictionary cache = cacheObj as IDictionary;
            if (cache != null && cache.Contains(cardId)) {
                object existing = cache[cardId];
                object existingTex = existing != null ? ReadPortraitStateTex(existing) : null;
                if (existingTex != null && !RegentCommon.IsValidObject(existingTex)) {
                    cache.Remove(cardId);
                    RecordSafetyPurge();
                } else {
                    return;
                }
            }
            object curTex = ReadRectTexture(rectObj);
            if (curTex != null && !RegentCommon.IsValidObject(curTex)) {
                RecordSafetySkip();
                return;
            }
            InvokeOrigStateOp(_dOrigRemember, _mOrigRemember, cardId, rectObj, cacheObj);
        }

        public static void SafeRestoreDefaultState(string cardId, object rectObj, object cacheObj) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentPortraitSafety || !Volatile.Read(ref _safetyActive)) {
                InvokeOrigStateOp(_dOrigRestore, _mOrigRestore, cardId, rectObj, cacheObj);
                return;
            }
            if (string.IsNullOrWhiteSpace(cardId) || rectObj == null || !RegentCommon.IsValidObject(rectObj)) {
                return;
            }
            IDictionary cache = cacheObj as IDictionary;
            if (cache == null || !cache.Contains(cardId)) {
                return;
            }
            object entry = cache[cardId];
            if (entry == null) {
                cache.Remove(cardId);
                return;
            }
            object cachedTex = ReadPortraitStateTex(entry);
            if (cachedTex != null && !RegentCommon.IsValidObject(cachedTex)) {
                cache.Remove(cardId);
                RecordSafetyPurge();
                RecordSafetySkip();
                return;
            }
            int stretchMode = ReadPortraitStateStretch(entry);
            WriteRectTexture(rectObj, cachedTex);
            WriteRectStretchMode(rectObj, stretchMode);
        }

        public static void SafeClearGeneratedTextureIfUnrestored(string cardId, object rectObj, object cacheObj) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentPortraitSafety || !Volatile.Read(ref _safetyActive)) {
                InvokeOrigStateOp(_dOrigClearGen, _mOrigClearGen, cardId, rectObj, cacheObj);
                return;
            }
            if (rectObj == null || !RegentCommon.IsValidObject(rectObj)) {
                return;
            }
            object curTex = ReadRectTexture(rectObj);
            if (curTex != null && !RegentCommon.IsValidObject(curTex)) {
                RecordSafetySkip();
                return;
            }
            InvokeOrigStateOp(_dOrigClearGen, _mOrigClearGen, cardId, rectObj, cacheObj);
        }

        public static void SafeApplyPortraitTexture(object rectObj, object textureObj) {
            if (!CompatConfig.EnableRegentResourceSafety || !CompatConfig.EnableRegentPortraitSafety || !Volatile.Read(ref _safetyActive)) {
                InvokeOrigApplyTex(rectObj, textureObj);
                return;
            }
            if (rectObj == null || !RegentCommon.IsValidObject(rectObj)) {
                return;
            }
            if (textureObj != null && !RegentCommon.IsValidObject(textureObj)) {
                RecordSafetySkip();
                return;
            }
            InvokeOrigApplyTex(rectObj, textureObj);
        }

        private static void RecordSafetySkip() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _safetySkippedDisposed);
            }
            RegentCommon.RecordDisposedSkip();
        }

        private static void RecordSafetyPurge() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _safetyPurgedEntries);
            }
        }

        private static void RecordSafetyUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkSafetyTerminal(false, "Unsupported", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkSafetyTerminal(bool active, string statusTag, string reason) {
            lock (LifecycleSync) {
                _safetyTerminal = true;
                _safetyActive = active;
                _safetyStatusTag = statusTag;
                _safetyFailureReason = reason;
            }
        }

        // =========================================================================
        // Sub-adapter C: PortraitPatch Scope Narrowing & Animation Display Lifetime
        // =========================================================================

        private static bool TryInstallPortraitScope(
            Assembly regentAssembly,
            PatchRegistry registry,
            string nsPrefix,
            Type cardType,
            Type rectType,
            Type textureType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            IRegentPortraitTestAccessor testAccessor,
            int mainThreadId,
            out bool pendingInit
        ) {
            pendingInit = false;
            lock (LifecycleSync) {
                if (_scopeTerminal) return false;
            }
            if (registry.CheckRestartRequiredForModReload(ScopeAdapterName, regentAssembly)) {
                RecordScopeUnsupported(registry, PatchRegistry.BuildModuleKey(ScopeAdapterName, regentAssembly), "PortraitPatch", "Mod reload requires restart");
                return false;
            }
            string adapterKey = PatchRegistry.BuildModuleKey(ScopeAdapterName, regentAssembly);
            if (registry.IsAdapterCompleted(adapterKey)) return false;

            Type portraitPatch = regentAssembly.GetType(nsPrefix + ".PortraitPatch", false);
            Type cardReg = regentAssembly.GetType(nsPrefix + ".CardReplacementRegistry", false);
            Type animReg = regentAssembly.GetType(nsPrefix + ".AnimationReplacementRegistry", false);
            Type randReg = regentAssembly.GetType(nsPrefix + ".RandomReplacementRegistry", false);
            Type animSessionType = animReg != null ? animReg.GetNestedType("AnimationSession", BindingFlags.Public | BindingFlags.NonPublic) : null;
            Type animBindingType = animReg != null ? animReg.GetNestedType("AnimationBinding", BindingFlags.Public | BindingFlags.NonPublic) : null;
            Type animEntryType = animReg != null ? animReg.GetNestedType("AnimationEntry", BindingFlags.Public | BindingFlags.NonPublic) : null;
            Type animFrameType = animReg != null ? animReg.GetNestedType("AnimationFrame", BindingFlags.Public | BindingFlags.NonPublic) : null;

            if (portraitPatch == null || cardReg == null || animReg == null || randReg == null ||
                animSessionType == null || animBindingType == null || animEntryType == null || animFrameType == null) {
                RecordScopeUnsupported(registry, adapterKey, "PortraitScopeTypes", "Required Regent portrait or registry types missing");
                return false;
            }

            FieldInfo fCardLoaded = cardReg.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fAnimLoaded = animReg.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fRandLoaded = randReg.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static);
            if (fCardLoaded == null || fCardLoaded.FieldType != typeof(bool) ||
                fAnimLoaded == null || fAnimLoaded.FieldType != typeof(bool) ||
                fRandLoaded == null || fRandLoaded.FieldType != typeof(bool)) {
                RecordScopeUnsupported(registry, adapterKey, "PortraitRegistryLoadedFlags", "Expected _loaded static fields missing");
                return false;
            }

            if (!(bool)fCardLoaded.GetValue(null) || !(bool)fAnimLoaded.GetValue(null) || !(bool)fRandLoaded.GetValue(null)) {
                pendingInit = true;
                lock (LifecycleSync) {
                    _scopeStatusTag = "WaitingForInit";
                    _scopeFailureReason = "Waiting for Card/Animation/Random registries _loaded == true";
                }
                return false;
            }

            FieldInfo fPortrait = portraitPatch.GetField("PortraitField", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fAncient = portraitPatch.GetField("AncientPortraitField", BindingFlags.NonPublic | BindingFlags.Static);
            FieldInfo fBlurField = portraitPatch.GetField("UpdatePortraitBlurParamsMethod", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mUpdateBlur = fBlurField != null ? (fBlurField.GetValue(null) as MethodInfo) : null;
            FieldInfo pFieldVal = fPortrait != null ? fPortrait.GetValue(null) as FieldInfo : null;
            FieldInfo pAncientVal = fAncient != null ? fAncient.GetValue(null) as FieldInfo : null;

            IDictionary cardEntries = GetStaticDictionaryField(cardReg, "Entries");
            IDictionary cardUpgradeEntries = GetStaticDictionaryField(cardReg, "UpgradeEntries");
            IDictionary animEntries = GetStaticDictionaryField(animReg, "Entries");
            IDictionary animSessions = GetStaticDictionaryField(animReg, "Sessions");
            IDictionary randomRecords = GetStaticDictionaryField(randReg, "Records");

            PropertyInfo pAnimBindings = animSessionType.GetProperty("Bindings", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pAnimCardId = animSessionType.GetProperty("CardId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pAnimEntry = animSessionType.GetProperty("Entry", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pAnimFrameIndex = animSessionType.GetProperty("FrameIndex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pEntryFrames = animEntryType.GetProperty("Frames", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pFrameImage = animFrameType.GetProperty("Image", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pAnimTarget = animBindingType.GetProperty("Target", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            PropertyInfo pAnimTargetId = animBindingType.GetProperty("TargetId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

            if (pFieldVal == null || pAncientVal == null ||
                cardEntries == null || cardUpgradeEntries == null || animEntries == null ||
                animSessions == null || randomRecords == null ||
                pAnimBindings == null || pAnimCardId == null || pAnimEntry == null || pAnimFrameIndex == null ||
                pEntryFrames == null || pFrameImage == null || pAnimTarget == null || pAnimTargetId == null) {
                RecordScopeUnsupported(registry, adapterKey, "PortraitScopeFields", "Required registry dictionaries or animation session properties missing");
                return false;
            }

            MethodInfo mUpdateVisPost = portraitPatch.GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mEnterPost = portraitPatch.GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mSetTexPost = portraitPatch.GetMethod("SetPortraitTexturePostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mTryReplace = RegentCommon.ResolveStaticMethod(portraitPatch, "TryReplacePortrait", typeof(void), new Type[] { cardType });
            MethodInfo mTryOverride = RegentCommon.ResolveStaticMethod(portraitPatch, "TryOverridePortraitTexture", typeof(void), new Type[] { cardType });

            MethodInfo vUpdateVis = cardType.GetMethod("UpdateVisuals", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            MethodInfo vEnter = RegentCommon.ResolveInstanceMethod(cardType, "_EnterTree", Type.EmptyTypes);
            MethodInfo vSetPortrait = RegentCommon.ResolveInstanceMethod(cardType, "SetPortraitTexture", new Type[] { textureType });

            PropertyInfo pCardModel = cardType.GetProperty("Model", BindingFlags.Public | BindingFlags.Instance);
            MethodInfo mSetModel = pCardModel != null ? pCardModel.GetSetMethod(true) : null;
            MethodInfo mFreed = RegentCommon.ResolveInstanceMethod(cardType, "OnFreedToPool", Type.EmptyTypes);
            MethodInfo mReturned = RegentCommon.ResolveInstanceMethod(cardType, "OnReturnedFromPool", Type.EmptyTypes);

            MethodInfo mHasAnim = RegentCommon.ResolveStaticMethod(animReg, "HasAnimation", typeof(bool), new Type[] { typeof(string) });
            MethodInfo mBindAnim = animReg.GetMethod("Bind", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mApplyFrame = animReg.GetMethod("ApplyCurrentFrame", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mTick = animReg.GetMethod("Tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(double) }, null);
            MethodInfo mAnimLoadTex = RegentCommon.ResolveStaticMethod(animReg, "LoadTexture", textureType, new Type[] { typeof(string) });
            MethodInfo mResolveCardId = cardReg.GetMethod("ResolveCardId", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mTryResolveTex = portraitPatch.GetMethod("TryResolveReplacementTexture", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

            if (mUpdateVisPost == null || mEnterPost == null || mSetTexPost == null ||
                mTryReplace == null || mTryOverride == null ||
                vUpdateVis == null || vEnter == null || vSetPortrait == null ||
                mSetModel == null || mSetModel.IsAbstract || mFreed == null || mReturned == null ||
                mHasAnim == null || mBindAnim == null || mApplyFrame == null || mTick == null || mAnimLoadTex == null ||
                mResolveCardId == null || mTryResolveTex == null) {
                RecordScopeUnsupported(registry, adapterKey, "PortraitScopeMethods", "Target NCard or PortraitPatch/Animation methods missing");
                return false;
            }

            if (!RegentCommon.IsMethodRegisteredAsPostfix(vUpdateVis, mUpdateVisPost) ||
                !RegentCommon.IsMethodRegisteredAsPostfix(vEnter, mEnterPost) ||
                !RegentCommon.IsMethodRegisteredAsPostfix(vSetPortrait, mSetTexPost)) {
                RecordScopeSkip(registry, adapterKey, "PortraitPatch", "RegentPortraitPatchesNotMounted");
                return false;
            }

            if (RegentCommon.HasAnyHarmonyPatchOnMethod(mTryReplace) || RegentCommon.HasAnyHarmonyPatchOnMethod(mTryOverride)) {
                if (!OnlyOwnedTranspilerPresent(mTryReplace) || !OnlyOwnedTranspilerPresent(mTryOverride)) {
                    RecordScopeSkip(registry, adapterKey, "PortraitPatch", "ExternalPatchOnPortraitEntry");
                    return false;
                }
            }

            bool needAnimHooks = animEntries.Count > 0;
            if (needAnimHooks &&
                (RegentCommon.HasAnyHarmonyPatchOnMethod(mBindAnim) ||
                 RegentCommon.HasAnyHarmonyPatchOnMethod(mApplyFrame) ||
                 RegentCommon.HasAnyHarmonyPatchOnMethod(mTick))) {
                RecordScopeSkip(registry, adapterKey, "AnimationReplacementRegistry", "ExternalPatchOnAnimationEntry");
                return false;
            }

            string ilErr;
            bool directForwarders =
                RegentCommon.VerifySingleArgForwardingIl(mUpdateVisPost, mTryReplace, instructionReader, out ilErr) &&
                RegentCommon.VerifySingleArgForwardingIl(mEnterPost, mTryReplace, instructionReader, out ilErr) &&
                RegentCommon.VerifySingleArgForwardingIl(mSetTexPost, mTryOverride, instructionReader, out ilErr);
            if (!directForwarders) {
                MethodInfo mGuardUpdate = RegentCommon.ResolveStaticMethod(portraitPatch, "GuardPortraitUpdate", typeof(void), new Type[] { cardType, typeof(bool) });
                if (mGuardUpdate == null) {
                    RecordScopeUnsupported(registry, adapterKey, "PortraitPatch.Forwarders", ilErr);
                    return false;
                }
                if (RegentCommon.HasAnyHarmonyPatchOnMethod(mGuardUpdate)) {
                    RecordScopeSkip(registry, adapterKey, "PortraitPatch", "ExternalPatchOn:GuardPortraitUpdate");
                    return false;
                }
                if (!RegentCommon.VerifyBoolArgForwardingIl(mUpdateVisPost, mGuardUpdate, false, instructionReader, out ilErr) ||
                    !RegentCommon.VerifyBoolArgForwardingIl(mEnterPost, mGuardUpdate, false, instructionReader, out ilErr) ||
                    !RegentCommon.VerifyBoolArgForwardingIl(mSetTexPost, mGuardUpdate, true, instructionReader, out ilErr)) {
                    RecordScopeUnsupported(registry, adapterKey, "PortraitPatch.Forwarders", ilErr);
                    return false;
                }
                if (!RegentCommon.VerifyGuardPortraitUpdateIl(mGuardUpdate, mTryReplace, mTryOverride, instructionReader, out ilErr)) {
                    RecordScopeUnsupported(registry, adapterKey, "PortraitPatch.GuardPortraitUpdate", ilErr);
                    return false;
                }
            }

            Func<object, object> dGetPort = testAccessor == null ? RegentCommon.BuildFieldGetter(cardType, pFieldVal) : null;
            Func<object, object> dGetAnc = testAccessor == null ? RegentCommon.BuildFieldGetter(cardType, pAncientVal) : null;
            Func<object, object> dSessCardId = testAccessor == null ? RegentCommon.BuildRefPropertyGetter(animSessionType, pAnimCardId) : null;
            Func<object, object> dSessEntry = testAccessor == null ? RegentCommon.BuildRefPropertyGetter(animSessionType, pAnimEntry) : null;
            Func<object, int> dSessIdx = testAccessor == null ? RegentCommon.BuildIntPropertyGetter(animSessionType, pAnimFrameIndex) : null;
            Func<object, object> dSessBindings = testAccessor == null ? RegentCommon.BuildRefPropertyGetter(animSessionType, pAnimBindings) : null;
            Func<object, object> dEntFrames = testAccessor == null ? RegentCommon.BuildRefPropertyGetter(animEntryType, pEntryFrames) : null;
            Func<object, object> dFrmImg = testAccessor == null ? RegentCommon.BuildRefPropertyGetter(animFrameType, pFrameImage) : null;
            Func<object, object> dBndTgt = testAccessor == null ? RegentCommon.BuildRefPropertyGetter(animBindingType, pAnimTarget) : null;
            Func<ulong, object, object> dCreateBnd = testAccessor == null ? BuildCreateAnimBindingDelegate(animBindingType, pAnimTargetId, pAnimTarget, rectType) : null;

            if (testAccessor == null &&
                (dGetPort == null || dGetAnc == null || dSessCardId == null || dSessEntry == null ||
                 dSessIdx == null || dSessBindings == null || dEntFrames == null || dFrmImg == null ||
                 dBndTgt == null || dCreateBnd == null)) {
                RecordScopeUnsupported(registry, adapterKey, "PortraitScopeDelegates", "Failed compiling zero-alloc accessor delegates");
                return false;
            }

            MethodInfo preReplace = typeof(RegentPortraitAdapter).GetMethod("ScopeTryReplacePortraitPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preOverride = typeof(RegentPortraitAdapter).GetMethod("ScopeTryOverridePortraitPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preSetModel = typeof(RegentPortraitAdapter).GetMethod("OnCardModelSettingPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo prePool = typeof(RegentPortraitAdapter).GetMethod("OnCardPoolTransitionPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preBind = typeof(RegentPortraitAdapter).GetMethod("ScopeAnimBindPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo postBind = typeof(RegentPortraitAdapter).GetMethod("ScopeAnimBindPostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preApplyFrame = typeof(RegentPortraitAdapter).GetMethod("ScopeAnimApplyFramePrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo preTick = typeof(RegentPortraitAdapter).GetMethod("ScopeAnimTickPrefix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo finTick = typeof(RegentPortraitAdapter).GetMethod("ScopeAnimTickFinalizer", BindingFlags.NonPublic | BindingFlags.Static);

            if (preReplace == null || preOverride == null || preSetModel == null || prePool == null ||
                preBind == null || postBind == null || preApplyFrame == null || preTick == null || finTick == null) {
                RecordScopeUnsupported(registry, adapterKey, "PortraitScopeHooks", "Internal scope hook methods missing");
                return false;
            }

            lock (LifecycleSync) {
                _testAccessor = testAccessor;
                _expectedMainThreadId = mainThreadId;
                _cardEntries = cardEntries;
                _cardUpgradeEntries = cardUpgradeEntries;
                _animEntries = animEntries;
                _animSessions = animSessions;
                _randomRecords = randomRecords;
                _nodeStates = new ConditionalWeakTable<object, PortraitNodeState>();
                _bindingOwnership = new ConditionalWeakTable<object, AnimBindingOwnership>();

                if (testAccessor == null) {
                    _dGetPortraitRect = dGetPort;
                    _dGetAncientRect = dGetAnc;
                    _dUpdateBlurParams = mUpdateBlur != null ? RegentCommon.BuildSingleObjectArgAction(mUpdateBlur, cardType) : null;
                    _dResolveCardId = (Func<CardModel, string>)Delegate.CreateDelegate(typeof(Func<CardModel, string>), mResolveCardId);
                    _dTryResolveTex = (TryResolvePortraitDel)Delegate.CreateDelegate(typeof(TryResolvePortraitDel), mTryResolveTex);
                    _dHasAnimation = (Func<string, bool>)Delegate.CreateDelegate(typeof(Func<string, bool>), mHasAnim);
                    _dBindAnim = (Func<string, TextureRect[], bool>)Delegate.CreateDelegate(typeof(Func<string, TextureRect[], bool>), mBindAnim);
                    _dAnimLoadTexture = (Func<string, Texture2D>)Delegate.CreateDelegate(typeof(Func<string, Texture2D>), mAnimLoadTex);
                    _dApplyCurrentFrame = RegentCommon.BuildSingleObjectArgAction(mApplyFrame, animSessionType);

                    _dGetAnimSessionCardId = dSessCardId;
                    _dGetAnimSessionEntry = dSessEntry;
                    _dGetAnimSessionFrameIndex = dSessIdx;
                    _dGetAnimSessionBindings = dSessBindings;
                    _dGetAnimEntryFrames = dEntFrames;
                    _dGetAnimFrameImage = dFrmImg;
                    _dGetAnimBindingTarget = dBndTgt;
                    _dCreateAnimBinding = dCreateBnd;
                }
            }
            Interlocked.Exchange(ref _activeTrackedNodeCount, 0);
            _animHooksInstalled = needAnimHooks;
            _scopeActive = true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatch(adapterKey, "PortraitPatch.TryReplacePortrait(Scope)", mTryReplace, preReplace, null, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatch(adapterKey, "PortraitPatch.TryOverridePortraitTexture(Scope)", mTryOverride, preOverride, null, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatch(adapterKey, "NCard.set_Model(PortraitScope)", mSetModel, preSetModel, null, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatch(adapterKey, "NCard.OnFreedToPool(PortraitScope)", mFreed, prePool, null, null, applied)) return AdapterInstallResult.Failed;
                if (!registry.TryPatch(adapterKey, "NCard.OnReturnedFromPool(PortraitScope)", mReturned, prePool, null, null, applied)) return AdapterInstallResult.Failed;
                if (needAnimHooks) {
                    if (!registry.TryPatch(adapterKey, "AnimationReplacementRegistry.Bind(Scope)", mBindAnim, preBind, postBind, null, applied)) return AdapterInstallResult.Failed;
                    if (!registry.TryPatch(adapterKey, "AnimationReplacementRegistry.ApplyCurrentFrame(Scope)", mApplyFrame, preApplyFrame, null, null, applied)) return AdapterInstallResult.Failed;
                    if (!registry.TryPatch(adapterKey, "AnimationReplacementRegistry.Tick(Scope)", mTick, preTick, null, finTick, applied)) return AdapterInstallResult.Failed;
                }
                return AdapterInstallResult.Completed;
            });

            if (ok) {
                string tag = string.Format("Active(c={0},u={1},a={2},r={3})", cardEntries.Count, cardUpgradeEntries.Count, animEntries.Count, randomRecords.Count);
                MarkScopeTerminal(true, tag, null);
                RegentCommon.EmitInfo("[Sts2PerfCompatFix] Regent portrait + animation display scope installed (" + tag + ").");
                return true;
            }

            _animHooksInstalled = false;

            AdapterState st = registry.GetAdapterState(adapterKey);
            MarkScopeTerminal(false, st == AdapterState.RolledBack ? "RolledBack" : "Failed", "Install failed; state=" + st);
            RegentCommon.EmitWarn("[Sts2PerfCompatFix] Regent portrait scope inactive (" + st + ").");
            return false;
        }

        private static Func<ulong, object, object> BuildCreateAnimBindingDelegate(Type bindingType, PropertyInfo pTargetId, PropertyInfo pTarget, Type rectType) {
            ConstructorInfo ctor = bindingType.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
            MethodInfo setId = pTargetId != null ? pTargetId.GetSetMethod(true) : null;
            MethodInfo setRect = pTarget != null ? pTarget.GetSetMethod(true) : null;
            if (ctor == null || setId == null || setRect == null) return null;
            try {
                DynamicMethod dm = new DynamicMethod(
                    "RegentNewAnimBinding",
                    typeof(object),
                    new Type[] { typeof(ulong), typeof(object) },
                    typeof(RegentPortraitAdapter).Module,
                    true
                );
                ILGenerator il = dm.GetILGenerator();
                LocalBuilder loc = il.DeclareLocal(bindingType);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Stloc, loc);
                il.Emit(OpCodes.Ldloc, loc);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Callvirt, setId);
                il.Emit(OpCodes.Ldloc, loc);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Castclass, rectType);
                il.Emit(OpCodes.Callvirt, setRect);
                il.Emit(OpCodes.Ldloc, loc);
                il.Emit(OpCodes.Ret);
                return (Func<ulong, object, object>)dm.CreateDelegate(typeof(Func<ulong, object, object>));
            } catch {
                return null;
            }
        }

        private static bool OnlyOwnedTranspilerPresent(MethodBase method) {
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return true;
            if ((info.Prefixes != null && info.Prefixes.Count > 0) ||
                (info.Postfixes != null && info.Postfixes.Count > 0) ||
                (info.Finalizers != null && info.Finalizers.Count > 0)) {
                return false;
            }
            if (info.Transpilers != null) {
                for (int i = 0; i < info.Transpilers.Count; i++) {
                    Patch p = info.Transpilers[i];
                    if (p != null && p.PatchMethod != null && p.PatchMethod.DeclaringType != typeof(RegentPortraitAdapter)) {
                        return false;
                    }
                }
            }
            return true;
        }

        // =========================================================================
        // Runtime Scope Prefixes (PortraitPatch + NCard Lifecycle + Anim Loop)
        // =========================================================================

        private static bool ScopeTryReplacePortraitPrefix(object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return true;
            }
            if (__0 == null) return false;
            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return true;
            }
            if (!RegentCommon.IsValidObject(__0)) {
                return false;
            }

            object model = ReadCardModel(__0);
            PortraitNodeState nodeState = TryGetNodeState(__0);
            if (model == null) {
                if (nodeState != null && nodeState.AnyTracked) {
                    object r1, r2;
                    ReadPortraitRects(__0, out r1, out r2);
                    CleanupPortraitNodeState(nodeState, __0, r1, r2, null);
                }
                return false;
            }

            if (nodeState != null && nodeState.AnyTracked) {
                object r1, r2;
                ReadPortraitRects(__0, out r1, out r2);
                ReleaseMismatchedModelState(nodeState, model, r1, r2);
            }

            string cardId = InvokeResolveCardId(model);
            object repTex;
            bool hasReplacement = TryResolveReplacementOnce(model, cardId, __0, out repTex);
            bool hasValidReplacement = hasReplacement && repTex != null && RegentCommon.IsValidObject(repTex);

            if (!hasValidReplacement) {
                if (nodeState == null || !nodeState.AnyTracked) {
                    IncrementScopeMiss();
                    return false;
                }
                object r1, r2;
                ReadPortraitRects(__0, out r1, out r2);
                CleanupPortraitNodeState(nodeState, __0, r1, r2, model);
                IncrementScopeMiss();
                return false;
            }

            IncrementScopeHit();
            object rect, rect2;
            ReadPortraitRects(__0, out rect, out rect2);
            ApplyScopedReplacement(__0, model, cardId, repTex, rect, rect2, nodeState, false);
            return false;
        }

        private static bool ScopeTryOverridePortraitPrefix(object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return true;
            }
            if (__0 == null) return false;
            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return true;
            }
            if (!RegentCommon.IsValidObject(__0)) {
                return false;
            }

            object model = ReadCardModel(__0);
            PortraitNodeState nodeState = TryGetNodeState(__0);
            if (model == null) {
                if (nodeState != null && nodeState.AnyTracked) {
                    object r1, r2;
                    ReadPortraitRects(__0, out r1, out r2);
                    CleanupPortraitNodeState(nodeState, __0, r1, r2, null);
                }
                return false;
            }

            if (nodeState != null && nodeState.AnyTracked) {
                object r1, r2;
                ReadPortraitRects(__0, out r1, out r2);
                ReleaseMismatchedModelState(nodeState, model, r1, r2);
            }

            string cardId = InvokeResolveCardId(model);
            object repTex;
            bool hasReplacement = TryResolveReplacementOnce(model, cardId, __0, out repTex);
            bool hasValidReplacement = hasReplacement && repTex != null && RegentCommon.IsValidObject(repTex);

            if (!hasValidReplacement) {
                if (nodeState == null || !nodeState.AnyTracked) {
                    IncrementScopeMiss();
                    return false;
                }
                object r1, r2;
                ReadPortraitRects(__0, out r1, out r2);
                CleanupPortraitNodeState(nodeState, __0, r1, r2, model);
                IncrementScopeMiss();
                return false;
            }

            IncrementScopeHit();
            object rect, rect2;
            ReadPortraitRects(__0, out rect, out rect2);
            ApplyScopedReplacement(__0, model, cardId, repTex, rect, rect2, nodeState, true);
            if (RegentCommon.IsValidObject(__0)) {
                InvokeUpdateBlurParams(__0);
            }
            return false;
        }

        private static void OnCardModelSettingPrefix(object __instance, object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return;
            }
            if (Volatile.Read(ref _activeTrackedNodeCount) <= 0 || __instance == null) {
                return;
            }
            PortraitNodeState nodeState = TryGetNodeStateRaw(__instance);
            if (nodeState == null || (!nodeState.AnyTracked && !nodeState.CountedActive)) {
                return;
            }
            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return;
            }
            if (!RegentCommon.IsValidObject(__instance)) {
                ClearTrackedStateForced(nodeState);
                return;
            }
            object currentModel = ReadCardModel(__instance);
            if (object.ReferenceEquals(currentModel, __0)) {
                return;
            }
            object rect, rect2;
            ReadPortraitRects(__instance, out rect, out rect2);
            CleanupPortraitNodeState(nodeState, __instance, rect, rect2, currentModel);
        }

        private static void OnCardPoolTransitionPrefix(object __instance) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return;
            }
            if (Volatile.Read(ref _activeTrackedNodeCount) <= 0 || __instance == null) {
                return;
            }
            PortraitNodeState nodeState = TryGetNodeStateRaw(__instance);
            if (nodeState == null || (!nodeState.AnyTracked && !nodeState.CountedActive)) {
                return;
            }
            if (_expectedMainThreadId != 0 && Thread.CurrentThread.ManagedThreadId != _expectedMainThreadId) {
                return;
            }
            if (!RegentCommon.IsValidObject(__instance)) {
                ClearTrackedStateForced(nodeState);
                return;
            }
            object currentModel = ReadCardModel(__instance);
            object rect, rect2;
            ReadPortraitRects(__instance, out rect, out rect2);
            CleanupPortraitNodeState(nodeState, __instance, rect, rect2, currentModel);
        }

        // =========================================================================
        // Animation Bind / ApplyCurrentFrame / Tick Lifecycle & Takeover Guards
        // =========================================================================

        private static bool ScopeAnimBindPrefix(string __0, object __1) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return true;
            }
            if (string.IsNullOrWhiteSpace(__0) || __1 == null) return true;
            string cardId = __0.Trim();

            object session = TryGetAnimSession(cardId);
            PendingBindSpec spec = _pendingBind;
            if (session == null) {
                return true;
            }

            IList bindings = ReadAnimSessionBindings(session);
            if (bindings == null) return true;

            ActiveSessionEnumFrame enumFrame = FindActiveEnumFrame(session);
            Array targets = __1 as Array;
            if (targets == null) return true;

            if (enumFrame != null) {
                // Reentrant Bind during active ApplyCurrentFrame enumeration on this same session:
                // invalidate stale bindings in place and queue additions cleanly for loop exit.
                for (int t = 0; t < targets.Length; t++) {
                    object rect = targets.GetValue(t);
                    if (rect == null || !RegentCommon.IsValidObject(rect)) continue;

                    long tok = spec != null ? spec.GetTokenForRect(rect) : 0L;
                    PortraitLayerState layer = spec != null ? spec.GetLayerForRect(rect) : null;
                    for (int i = 0; i < bindings.Count; i++) {
                        object b = bindings[i];
                        if (b == null) continue;
                        object bt = ReadAnimBindingTarget(b);
                        if (object.ReferenceEquals(bt, rect)) {
                            AnimBindingOwnership prevOwn = TryGetBindingOwnership(b);
                            if (prevOwn != null) {
                                prevOwn.Invalidated = true;
                                enumFrame.DeferredRemoves.Add(new DeferredRemoveItem { Binding = b, Token = prevOwn.Token });
                            } else {
                                enumFrame.DeferredRemoves.Add(new DeferredRemoveItem { Binding = b, Token = 0L });
                            }
                        }
                    }

                    ulong rectId = ReadCardInstanceId(rect);
                    object newBinding = CreateAnimBindingObject(rectId, rect);
                    if (newBinding != null) {
                        AnimBindingOwnership own = null;
                        if (layer != null && tok > 0L) {
                            own = LinkLayerAndBinding(newBinding, layer, spec.CardNodeRef, spec.ModelRef, cardId, tok);
                        }
                        if (layer != null && !layer.HasCommittedStretch) {
                            if (!layer.StretchSnapCaptured) {
                                layer.OriginalStretchMode = ReadRectStretchMode(rect);
                                layer.StretchSnapCaptured = true;
                            }
                            long preEpoch = layer.StateEpoch;
                            WriteRectStretchMode(rect, RegentStretchMode);
                            if (layer.StateEpoch == preEpoch && (own == null || !own.Invalidated) && RegentCommon.IsValidObject(rect)) {
                                layer.HasCommittedStretch = true;
                                layer.LastWrittenStretch = RegentStretchMode;
                            }
                        }
                        enumFrame.DeferredAdds.Add(new DeferredAddItem { Binding = newBinding, Ownership = own });
                    }
                }
                return false;
            }

            // Not currently iterating this session: purge any stale/invalidated entries matching incoming targets
            // so Regent's TargetId check never skips creating/updating the fresh binding for this display!
            if (spec != null) {
                for (int i = bindings.Count - 1; i >= 0; i--) {
                    object b = bindings[i];
                    if (b == null) continue;
                    object bt = ReadAnimBindingTarget(b);
                    if (bt == null || !RegentCommon.IsValidObject(bt)) {
                        bindings.RemoveAt(i);
                        continue;
                    }
                    if (spec.ContainsRect(bt)) {
                        AnimBindingOwnership prevOwn = TryGetBindingOwnership(b);
                        if (prevOwn == null || prevOwn.Invalidated || prevOwn.Token != spec.GetTokenForRect(bt)) {
                            bindings.RemoveAt(i);
                        }
                    }
                }
            }
            return true;
        }

        private static void ScopeAnimBindPostfix(string __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return;
            }
            PendingBindSpec spec = _pendingBind;
            if (spec == null || string.IsNullOrWhiteSpace(__0)) return;
            string cardId = __0.Trim();
            object session = TryGetAnimSession(cardId);
            if (session == null) return;
            EnsurePendingBindOwnershipLinked(session, cardId, spec);
        }

        private static bool ScopeAnimApplyFramePrefix(object __0) {
            if (!CompatConfig.EnableRegentFontLookup || !CompatConfig.EnableRegentPortraitScope || !Volatile.Read(ref _scopeActive)) {
                return true;
            }
            if (__0 == null) return false;
            return RunGuardedApplyCurrentFrame(__0);
        }

        private static bool RunGuardedApplyCurrentFrame(object session) {
            object entry = ReadAnimSessionEntry(session);
            if (entry == null) return false;
            int frameCount = ReadAnimEntryFrameCount(entry);
            if (frameCount <= 0) return false;

            string sessionCardId = ReadAnimSessionCardId(session);
            PendingBindSpec spec = _pendingBind;
            if (spec != null && string.Equals(spec.CardId, sessionCardId, StringComparison.OrdinalIgnoreCase)) {
                EnsurePendingBindOwnershipLinked(session, sessionCardId, spec);
            }

            int rawIdx = ReadAnimSessionFrameIndex(session);
            int idx = rawIdx < 0 ? 0 : (rawIdx >= frameCount ? frameCount - 1 : rawIdx);
            string imgPath = ReadAnimFrameImage(entry, idx);
            object tex = !string.IsNullOrEmpty(imgPath) ? InvokeAnimLoadTexture(imgPath) : null;
            bool texIsValid = tex == null || RegentCommon.IsValidObject(tex);

            IList bindings = ReadAnimSessionBindings(session);
            if (bindings == null) return false;

            ActiveSessionEnumFrame enumFrame = AcquireEnumFrame(session, sessionCardId, bindings);
            try {
                int initialCount = bindings.Count;
                for (int i = 0; i < initialCount; i++) {
                    if (i >= bindings.Count) break;
                    object binding = bindings[i];
                    if (binding == null) continue;

                    object target = ReadAnimBindingTarget(binding);
                    if (target == null || !RegentCommon.IsValidObject(target)) {
                        AnimBindingOwnership deadOwn = TryGetBindingOwnership(binding);
                        enumFrame.DeferredRemoves.Add(new DeferredRemoveItem {
                            Binding = binding,
                            Token = deadOwn != null ? deadOwn.Token : 0L
                        });
                        continue;
                    }

                    AnimBindingOwnership own = TryGetBindingOwnership(binding);
                    if (own == null) {
                        // External non-PortraitScope binding: apply Regent texture/visibility safely.
                        if (texIsValid) {
                            WriteRectTexture(target, tex);
                            if (RegentCommon.IsValidObject(target)) {
                                WriteRectVisible(target, tex != null);
                            }
                        }
                        continue;
                    }

                    if (!IsOwnershipCurrentlyActive(own, sessionCardId, target)) {
                        enumFrame.DeferredRemoves.Add(new DeferredRemoveItem { Binding = binding, Token = own.Token });
                        continue;
                    }

                    PortraitLayerState layer = own.Layer;
                    object curTex = ReadRectTexture(target);

                    // Pre-write takeover check: if another source replaced Texture, revoke this binding immediately!
                    if (layer.HasCommittedTex && !object.ReferenceEquals(curTex, layer.LastWrittenTex)) {
                        own.Invalidated = true;
                        layer.HasAnimBinding = false;
                        layer.BoundAnimCardId = null;
                        layer.BindingToken = 0L;
                        layer.HasCommittedTex = false;
                        layer.LastWrittenTex = null;
                        layer.ExternalTextureTakeover = true;
                        layer.BoundBinding = null;
                        layer.BoundOwnership = null;
                        enumFrame.DeferredRemoves.Add(new DeferredRemoveItem { Binding = binding, Token = own.Token });
                        IncrementAmbiguousPreserved();
                        continue;
                    }

                    if (!texIsValid) {
                        RegentCommon.RecordDisposedSkip();
                        continue;
                    }

                    if (!layer.TexSnapCaptured) {
                        if (curTex == null || RegentCommon.IsValidObject(curTex)) {
                            layer.OriginalTexture = curTex;
                            layer.TexSnapCaptured = true;
                        }
                    }

                    if (!layer.HasCommittedTex || !object.ReferenceEquals(curTex, tex)) {
                        WriteRectTexture(target, tex);
                        // Re-verify SAME display ownership BEFORE committing LastWrittenTex / HasCommittedTex!
                        if (!IsOwnershipCurrentlyActive(own, sessionCardId, target) || !RegentCommon.IsValidObject(target)) {
                            continue;
                        }
                        layer.HasCommittedTex = true;
                        layer.LastWrittenTex = tex;
                    } else if (!IsOwnershipCurrentlyActive(own, sessionCardId, target) || !RegentCommon.IsValidObject(target)) {
                        continue;
                    }

                    bool wantVis = tex != null;
                    bool curVis = ReadRectVisible(target);
                    if (!layer.VisSnapCaptured) {
                        layer.OriginalVisible = curVis;
                        layer.VisSnapCaptured = true;
                    }
                    if (!layer.HasCommittedVisibility) {
                        if (curVis != wantVis) {
                            WriteRectVisible(target, wantVis);
                            if (!IsOwnershipCurrentlyActive(own, sessionCardId, target) || !RegentCommon.IsValidObject(target)) {
                                continue;
                            }
                        }
                        layer.HasCommittedVisibility = true;
                        layer.LastWrittenVisible = wantVis;
                    } else if (curVis == layer.LastWrittenVisible && curVis != wantVis) {
                        // Still owned: update Visible ONLY if value changed; preserve any external hiding/showing!
                        WriteRectVisible(target, wantVis);
                        if (!IsOwnershipCurrentlyActive(own, sessionCardId, target) || !RegentCommon.IsValidObject(target)) {
                            continue;
                        }
                        layer.LastWrittenVisible = wantVis;
                    }
                }
            } finally {
                FinishSessionEnumeration(enumFrame, session, sessionCardId, bindings, tex, texIsValid);
            }
            return false;
        }

        private static void FinishSessionEnumeration(
            ActiveSessionEnumFrame enumFrame,
            object session,
            string sessionCardId,
            IList bindings,
            object tex,
            bool texIsValid
        ) {
            // Copy/process deferred ops BEFORE releasing frame slot cleanly.
            bool removedAny = false;
            if (enumFrame.DeferredRemoves.Count > 0) {
                for (int i = bindings.Count - 1; i >= 0; i--) {
                    object b = bindings[i];
                    for (int r = 0; r < enumFrame.DeferredRemoves.Count; r++) {
                        DeferredRemoveItem item = enumFrame.DeferredRemoves[r];
                        AnimBindingOwnership curOwn = b != null ? TryGetBindingOwnership(b) : null;
                        bool exactTokenMatch = item.Token > 0L
                            ? (curOwn != null && curOwn.Token == item.Token && object.ReferenceEquals(b, item.Binding))
                            : object.ReferenceEquals(b, item.Binding);
                        if (exactTokenMatch) {
                            bindings.RemoveAt(i);
                            removedAny = true;
                            break;
                        }
                    }
                }
            }

            if (enumFrame.DeferredAdds.Count > 0) {
                for (int i = 0; i < enumFrame.DeferredAdds.Count; i++) {
                    DeferredAddItem add = enumFrame.DeferredAdds[i];
                    if (add.Binding == null) continue;
                    if (add.Ownership != null && add.Ownership.Invalidated) continue;
                    bindings.Add(add.Binding);
                    object t = ReadAnimBindingTarget(add.Binding);
                    if (texIsValid && t != null && RegentCommon.IsValidObject(t) &&
                        (add.Ownership == null || IsOwnershipCurrentlyActive(add.Ownership, sessionCardId, t))) {
                        PortraitLayerState layer = add.Ownership != null ? add.Ownership.Layer : null;
                        if (layer != null && !layer.TexSnapCaptured) {
                            object ct = ReadRectTexture(t);
                            if (ct == null || RegentCommon.IsValidObject(ct)) {
                                layer.OriginalTexture = ct;
                                layer.TexSnapCaptured = true;
                            }
                        }
                        WriteRectTexture(t, tex);
                        if (!RegentCommon.IsValidObject(t) ||
                            (add.Ownership != null && !IsOwnershipCurrentlyActive(add.Ownership, sessionCardId, t))) {
                            continue;
                        }
                        if (layer != null) {
                            layer.HasCommittedTex = true;
                            layer.LastWrittenTex = tex;
                        }
                        bool wantVis = tex != null;
                        bool curVis = ReadRectVisible(t);
                        if (layer != null && !layer.VisSnapCaptured) {
                            layer.OriginalVisible = curVis;
                            layer.VisSnapCaptured = true;
                        }
                        if (curVis != wantVis) {
                            WriteRectVisible(t, wantVis);
                            if (!RegentCommon.IsValidObject(t) ||
                                (add.Ownership != null && !IsOwnershipCurrentlyActive(add.Ownership, sessionCardId, t))) {
                                continue;
                            }
                        }
                        if (layer != null) {
                            layer.HasCommittedVisibility = true;
                            layer.LastWrittenVisible = wantVis;
                        }
                    }
                }
            }

            if ((removedAny || bindings.Count == 0) && bindings.Count == 0) {
                TryRemoveEmptySessionIfSafe(sessionCardId, session, bindings);
            }

            ReleaseEnumFrame(enumFrame);
        }

        private static void ScopeAnimTickPrefix() {
            _tickDepth++;
        }

        private static Exception ScopeAnimTickFinalizer(Exception __exception) {
            if (_tickDepth > 0) _tickDepth--;
            if (_tickDepth == 0 && _pendingEmptySessionSweep) {
                _pendingEmptySessionSweep = false;
                SweepEmptySessions();
            }
            return __exception;
        }

        private static void SweepEmptySessions() {
            IDictionary sessions = GetAnimSessionsDict();
            if (sessions == null || sessions.Count == 0) return;
            List<string> keys = _sweepSessionKeys;
            if (keys == null) {
                keys = new List<string>(8);
                _sweepSessionKeys = keys;
            }
            keys.Clear();
            IDictionaryEnumerator en = sessions.GetEnumerator();
            while (en.MoveNext()) {
                string key = en.Key as string;
                object sess = en.Value;
                if (!string.IsNullOrEmpty(key) && sess != null) {
                    IList b = ReadAnimSessionBindings(sess);
                    if (b != null && b.Count == 0 && FindActiveEnumFrame(sess) == null) {
                        keys.Add(key);
                    }
                }
            }
            for (int i = 0; i < keys.Count; i++) {
                string k = keys[i];
                if (sessions.Contains(k)) {
                    object sess = sessions[k];
                    IList b = sess != null ? ReadAnimSessionBindings(sess) : null;
                    if (b != null && b.Count == 0) {
                        sessions.Remove(k);
                    }
                }
            }
            keys.Clear();
        }

        private static bool IsOwnershipCurrentlyActive(AnimBindingOwnership own, string sessionCardId, object target) {
            if (own == null || own.Invalidated || own.Layer == null) return false;
            PortraitLayerState layer = own.Layer;
            if (!layer.Active || !layer.HasAnimBinding || layer.BindingToken != own.Token) return false;
            if (!string.Equals(layer.BoundAnimCardId, sessionCardId, StringComparison.OrdinalIgnoreCase)) return false;

            object node = own.CardNodeRef != null ? own.CardNodeRef.Target : null;
            if (node == null || !RegentCommon.IsValidObject(node)) return false;
            object expectedModel = own.ModelRef != null ? own.ModelRef.Target : null;
            if (expectedModel == null || !object.ReferenceEquals(ReadCardModel(node), expectedModel)) return false;

            return layer.BoundOwnership != null && !layer.BoundOwnership.Invalidated && layer.BoundOwnership.Token == own.Token;
        }

        private static void EnsurePendingBindOwnershipLinked(object session, string sessionCardId, PendingBindSpec spec) {
            IList bindings = ReadAnimSessionBindings(session);
            if (bindings == null) return;
            for (int i = 0; i < bindings.Count; i++) {
                object b = bindings[i];
                if (b == null) continue;
                object bt = ReadAnimBindingTarget(b);
                if (bt == null) continue;

                long tok = spec.GetTokenForRect(bt);
                PortraitLayerState layer = spec.GetLayerForRect(bt);
                if (tok > 0L && layer != null) {
                    AnimBindingOwnership curOwn = TryGetBindingOwnership(b);
                    if (curOwn == null || curOwn.Token != tok || curOwn.Invalidated) {
                        LinkLayerAndBinding(b, layer, spec.CardNodeRef, spec.ModelRef, sessionCardId, tok);
                    }
                }
            }
        }

        private static AnimBindingOwnership LinkLayerAndBinding(
            object binding,
            PortraitLayerState layer,
            WeakReference cardNodeRef,
            WeakReference modelRef,
            string cardId,
            long token
        ) {
            AnimBindingOwnership own = new AnimBindingOwnership {
                Token = token,
                CardId = cardId,
                Layer = layer,
                CardNodeRef = cardNodeRef,
                ModelRef = modelRef,
                Invalidated = false
            };
            layer.BoundBinding = binding;
            layer.BoundOwnership = own;

            ConditionalWeakTable<object, AnimBindingOwnership> map = _bindingOwnership;
            if (map != null && binding != null) {
                map.Remove(binding);
                map.Add(binding, own);
            }
            return own;
        }

        private static AnimBindingOwnership TryGetBindingOwnership(object binding) {
            ConditionalWeakTable<object, AnimBindingOwnership> map = _bindingOwnership;
            AnimBindingOwnership own;
            if (map != null && binding != null && map.TryGetValue(binding, out own)) {
                return own;
            }
            return null;
        }

        private static void TryRemoveEmptySessionIfSafe(string cardId, object session, IList bindings) {
            if (string.IsNullOrWhiteSpace(cardId) || session == null || bindings == null || bindings.Count != 0) {
                return;
            }
            if (_tickDepth > 0) {
                _pendingEmptySessionSweep = true;
                return;
            }
            IDictionary sessions = GetAnimSessionsDict();
            if (sessions != null && sessions.Contains(cardId) && object.ReferenceEquals(sessions[cardId], session)) {
                sessions.Remove(cardId);
            }
        }

        // =========================================================================
        // Scoped Apply / Reuse / Per-Channel Cleanup
        // =========================================================================

        private static void MarkNodeActiveTracked(PortraitNodeState state) {
            if (!state.CountedActive) {
                state.CountedActive = true;
                Interlocked.Increment(ref _activeTrackedNodeCount);
            }
        }

        private static void ReleaseNodeActiveTrackedIfEmpty(PortraitNodeState state) {
            if (state.CountedActive && !state.AnyTracked) {
                state.CountedActive = false;
                Interlocked.Decrement(ref _activeTrackedNodeCount);
            }
        }

        private static bool IsSameDisplayContext(PortraitNodeState state, long outerEpoch, object cardNode, object expectedModel) {
            return state.DisplayEpoch == outerEpoch &&
                   RegentCommon.IsValidObject(cardNode) &&
                   object.ReferenceEquals(ReadCardModel(cardNode), expectedModel);
        }

        private static bool TryReadValidFreshAncientRect(PortraitNodeState state, long outerEpoch, object cardNode, object expectedModel, out object freshR1, out object freshR2) {
            freshR1 = null;
            freshR2 = null;
            if (!IsSameDisplayContext(state, outerEpoch, cardNode, expectedModel)) {
                return false;
            }
            ReadPortraitRects(cardNode, out freshR1, out freshR2);
            return freshR2 != null && RegentCommon.IsValidObject(freshR2);
        }

        private static void ApplyScopedReplacement(
            object cardNode,
            object model,
            string cardId,
            object repTex,
            object rect,
            object rect2,
            PortraitNodeState existingState,
            bool fromSetPortraitOverride
        ) {
            bool valid1 = rect != null && RegentCommon.IsValidObject(rect);
            bool valid2 = rect2 != null && RegentCommon.IsValidObject(rect2);
            if (!valid1 && !valid2) return;

            PortraitNodeState state = existingState ?? _nodeStates.GetOrCreateValue(cardNode);

            bool hasAnim = _animHooksInstalled && InvokeHasAnimation(cardId);
            if (hasAnim) {
                bool tookOver1 = valid1 && TryHandleExternalTakeoverOnRefresh(state.Portrait, model, rect, fromSetPortraitOverride);
                bool tookOver2 = valid2 && TryHandleExternalTakeoverOnRefresh(state.AncientPortrait, model, rect2, fromSetPortraitOverride);
                bool apply1 = valid1 && !tookOver1;
                bool apply2 = valid2 && !tookOver2;
                if (!apply1 && !apply2) {
                    return;
                }

                bool canReuse = CanReuseAnimationBinding(state, model, cardId, rect, apply1, rect2, apply2);
                if (canReuse) {
                    long outerEpoch = state.DisplayEpoch;
                    MarkNodeActiveTracked(state);
                    try {
                        // Only resync when the texture currently on the rect is either our own frame, a SetPortraitTexture
                        // inspect override, or a confirmed vanilla UpdatePortrait() writeback. If another mod wrote a custom
                        // texture during this refresh (or previously took over), yield texture ownership without overwriting it.
                        if (apply1) {
                            ApplyStaticTextureChannel(state.Portrait, model, cardId, rect, repTex, true, null, true);
                        }
                        object freshR1 = null, freshR2 = null;
                        bool hasFreshR2 = apply2 && TryReadValidFreshAncientRect(state, outerEpoch, cardNode, model, out freshR1, out freshR2);
                        bool tookOverFresh2 = hasFreshR2 &&
                                              (apply1 || !object.ReferenceEquals(freshR2, rect2)) &&
                                              TryHandleExternalTakeoverOnRefresh(state.AncientPortrait, model, freshR2, fromSetPortraitOverride);
                        if (hasFreshR2 && !tookOverFresh2) {
                            ApplyStaticTextureChannel(state.AncientPortrait, model, cardId, freshR2, repTex, true, null, true);
                        }
                        if (IsSameDisplayContext(state, outerEpoch, cardNode, model) &&
                            (state.Portrait.HasAnimBinding || state.AncientPortrait.HasAnimBinding)) {
                            InvokeApplyAnimationFrame(cardId);
                            if (!tookOver1 && !tookOver2 && !tookOverFresh2 &&
                                (state.Portrait.HasAnimBinding || state.AncientPortrait.HasAnimBinding) &&
                                (CompatConfig.EnableBasicDiagnostics || _testAccessor != null)) {
                                Interlocked.Increment(ref _scopeAnimReused);
                            }
                        }
                    } finally {
                        ReleaseNodeActiveTrackedIfEmpty(state);
                    }
                } else {
                    state.DisplayEpoch++;
                    long outerEpoch = state.DisplayEpoch;
                    MarkNodeActiveTracked(state);
                    try {
                        if (apply1) {
                            UnbindLayerIfAnimActive(state.Portrait);
                        }
                        if (!tookOver2) {
                            UnbindLayerIfAnimActive(state.AncientPortrait);
                        }

                        WeakReference nodeRef = new WeakReference(cardNode);
                        WeakReference modelRef = new WeakReference(model);
                        long tok1 = apply1 ? Interlocked.Increment(ref _nextBindingToken) : 0L;
                        long tok2 = apply2 ? Interlocked.Increment(ref _nextBindingToken) : 0L;

                        object appliedR1 = null;
                        if (apply1) {
                            ApplyStaticInitialWrite(state.Portrait, model, modelRef, cardId, rect, repTex, tok1);
                            if (IsSameDisplayContext(state, outerEpoch, cardNode, model) && RegentCommon.IsValidObject(rect)) {
                                appliedR1 = rect;
                            }
                        }

                        if (!IsSameDisplayContext(state, outerEpoch, cardNode, model)) {
                            return;
                        }

                        object freshR1, freshR2;
                        ReadPortraitRects(cardNode, out freshR1, out freshR2);
                        if (apply1 && appliedR1 == null && valid1 && freshR1 != null && RegentCommon.IsValidObject(freshR1)) {
                            appliedR1 = freshR1;
                        }

                        object appliedR2 = null;
                        if (!tookOver2 && freshR2 != null && RegentCommon.IsValidObject(freshR2)) {
                            bool tookOverFresh2 = (apply1 || !valid2 || !object.ReferenceEquals(freshR2, rect2)) &&
                                                  TryHandleExternalTakeoverOnRefresh(state.AncientPortrait, model, freshR2, fromSetPortraitOverride);
                            if (!tookOverFresh2) {
                                if (tok2 <= 0L) tok2 = Interlocked.Increment(ref _nextBindingToken);
                                ApplyStaticInitialWrite(state.AncientPortrait, model, modelRef, cardId, freshR2, repTex, tok2);
                                if (!IsSameDisplayContext(state, outerEpoch, cardNode, model)) {
                                    return;
                                }
                                if (RegentCommon.IsValidObject(freshR2)) {
                                    appliedR2 = freshR2;
                                }
                            }
                        }

                        if (appliedR1 == null && appliedR2 == null) {
                            return;
                        }

                        PendingBindSpec spec = new PendingBindSpec {
                            CardId = cardId.Trim(),
                            CardNode = cardNode,
                            CardNodeRef = nodeRef,
                            ModelRef = modelRef,
                            Rect1 = appliedR1,
                            Layer1 = appliedR1 != null ? state.Portrait : null,
                            Token1 = appliedR1 != null ? tok1 : 0L,
                            Rect2 = appliedR2,
                            Layer2 = appliedR2 != null ? state.AncientPortrait : null,
                            Token2 = appliedR2 != null ? tok2 : 0L
                        };
                        PendingBindSpec prevSpec = _pendingBind;
                        _pendingBind = spec;
                        try {
                            InvokeBindAnimation(cardId, appliedR1, appliedR2);
                        } finally {
                            _pendingBind = prevSpec;
                        }
                    } finally {
                        ReleaseNodeActiveTrackedIfEmpty(state);
                    }
                }
            } else {
                bool needEpochBump = !state.AnyTracked ||
                                     state.Portrait.HasAnimBinding ||
                                     state.AncientPortrait.HasAnimBinding ||
                                     (state.Portrait.Active && (state.Portrait.ModelRef == null || !object.ReferenceEquals(state.Portrait.ModelRef.Target, model))) ||
                                     (state.AncientPortrait.Active && (state.AncientPortrait.ModelRef == null || !object.ReferenceEquals(state.AncientPortrait.ModelRef.Target, model)));
                if (needEpochBump) {
                    state.DisplayEpoch++;
                }
                long outerEpoch = state.DisplayEpoch;
                MarkNodeActiveTracked(state);
                try {
                    UnbindLayerIfAnimActive(state.Portrait);
                    UnbindLayerIfAnimActive(state.AncientPortrait);
                    WeakReference modelRef = null;
                    if (state.Portrait.ModelRef != null && object.ReferenceEquals(state.Portrait.ModelRef.Target, model)) {
                        modelRef = state.Portrait.ModelRef;
                    } else if (state.AncientPortrait.ModelRef != null && object.ReferenceEquals(state.AncientPortrait.ModelRef.Target, model)) {
                        modelRef = state.AncientPortrait.ModelRef;
                    }
                    if (modelRef == null) {
                        modelRef = new WeakReference(model);
                    }
                    if (valid1 && !TryHandleExternalTakeoverOnRefresh(state.Portrait, model, rect, fromSetPortraitOverride)) {
                        ApplyStaticInitialWrite(state.Portrait, model, modelRef, cardId, rect, repTex, 0L);
                    }
                    object freshR1, freshR2;
                    if (TryReadValidFreshAncientRect(state, outerEpoch, cardNode, model, out freshR1, out freshR2) &&
                        !TryHandleExternalTakeoverOnRefresh(state.AncientPortrait, model, freshR2, fromSetPortraitOverride)) {
                        ApplyStaticInitialWrite(state.AncientPortrait, model, modelRef, cardId, freshR2, repTex, 0L);
                    }
                } finally {
                    ReleaseNodeActiveTrackedIfEmpty(state);
                }
            }
        }

        private static void ApplyStaticInitialWrite(
            PortraitLayerState layer,
            object model,
            WeakReference sharedModelRef,
            string cardId,
            object rect,
            object repTex,
            long animToken
        ) {
            if (!layer.Active || layer.ModelRef == null || !object.ReferenceEquals(layer.ModelRef.Target, model) ||
                layer.HasAnimBinding != (animToken > 0L) || (animToken > 0L && layer.BindingToken != animToken)) {
                layer.StateEpoch++;
            }
            long expectedEpoch = layer.StateEpoch;
            if (animToken > 0L) {
                layer.HasAnimBinding = true;
                layer.BoundAnimCardId = cardId;
                layer.BindingToken = animToken;
            } else {
                layer.HasAnimBinding = false;
                layer.BoundAnimCardId = null;
                layer.BindingToken = 0L;
            }

            ApplyStaticTextureChannel(layer, model, cardId, rect, repTex, animToken > 0L, sharedModelRef);
            if (layer.StateEpoch != expectedEpoch || !RegentCommon.IsValidObject(rect)) {
                return;
            }

            int curStretch = ReadRectStretchMode(rect);
            if (!layer.StretchSnapCaptured) {
                layer.OriginalStretchMode = curStretch;
                layer.StretchSnapCaptured = true;
            }
            if (!layer.HasCommittedStretch || curStretch == layer.LastWrittenStretch) {
                if (curStretch != RegentStretchMode) {
                    WriteRectStretchMode(rect, RegentStretchMode);
                    if (layer.StateEpoch != expectedEpoch || !RegentCommon.IsValidObject(rect)) {
                        return;
                    }
                }
                layer.HasCommittedStretch = true;
                layer.LastWrittenStretch = RegentStretchMode;
            }
        }

        private static void ApplyStaticTextureChannel(
            PortraitLayerState layer,
            object model,
            string cardId,
            object rect,
            object repTex,
            bool isAnim,
            WeakReference sharedModelRef = null,
            bool skipIfMatchesWritten = false
        ) {
            bool sameModel = layer.Active && layer.ModelRef != null && object.ReferenceEquals(layer.ModelRef.Target, model);
            object curTex = ReadRectTexture(rect);
            if (!layer.TexSnapCaptured || !sameModel) {
                if (curTex == null || RegentCommon.IsValidObject(curTex)) {
                    layer.OriginalTexture = curTex;
                    layer.TexSnapCaptured = true;
                } else {
                    layer.OriginalTexture = null;
                    layer.TexSnapCaptured = false;
                    RegentCommon.RecordDisposedSkip();
                }
            } else if (layer.OriginalTexture == null &&
                       curTex != null &&
                       !object.ReferenceEquals(curTex, repTex) &&
                       !object.ReferenceEquals(curTex, layer.LastWrittenTex) &&
                       IsConfirmedVanillaModelPortrait(model, curTex) &&
                       RegentCommon.IsValidObject(curTex)) {
                layer.OriginalTexture = curTex;
            }

            long expectedEpoch = layer.StateEpoch;
            layer.Active = true;
            if (!sameModel) {
                layer.ModelRef = sharedModelRef ?? new WeakReference(model);
            }
            layer.CardId = cardId;
            if (!isAnim) {
                layer.HasAnimBinding = false;
                layer.BoundAnimCardId = null;
            }

            if (skipIfMatchesWritten && layer.HasCommittedTex && object.ReferenceEquals(curTex, layer.LastWrittenTex)) {
                return;
            }

            if (!object.ReferenceEquals(curTex, repTex)) {
                WriteRectTexture(rect, repTex);
                if (layer.StateEpoch != expectedEpoch || !RegentCommon.IsValidObject(rect)) {
                    return;
                }
            }
            layer.HasCommittedTex = true;
            layer.LastWrittenTex = repTex;
        }

        private static bool TryHandleExternalTakeoverOnRefresh(
            PortraitLayerState layer,
            object model,
            object rect,
            bool fromSetPortraitOverride
        ) {
            if (layer == null || !layer.Active) {
                return false;
            }
            if (layer.ModelRef == null || !object.ReferenceEquals(layer.ModelRef.Target, model)) {
                return false;
            }

            if (layer.ExternalTextureTakeover) {
                object yieldedCurTex = ReadRectTexture(rect);
                if (!fromSetPortraitOverride && IsConfirmedVanillaWriteback(model, yieldedCurTex)) {
                    layer.ExternalTextureTakeover = false;
                    return false;
                }
                UnbindLayerIfAnimActive(layer);
                layer.HasCommittedTex = false;
                layer.LastWrittenTex = null;
                IncrementAmbiguousPreserved();
                return true;
            }

            if (fromSetPortraitOverride || !layer.HasCommittedTex) {
                return false;
            }
            object curTex = ReadRectTexture(rect);
            if (object.ReferenceEquals(curTex, layer.LastWrittenTex) ||
                IsConfirmedVanillaWriteback(model, curTex)) {
                return false;
            }
            UnbindLayerIfAnimActive(layer);
            layer.HasCommittedTex = false;
            layer.LastWrittenTex = null;
            layer.ExternalTextureTakeover = true;
            IncrementAmbiguousPreserved();
            return true;
        }

        private static bool IsConfirmedVanillaWriteback(object model, object curTex) {
            // Never treat layer.OriginalTexture as proof of vanilla writeback: the pre-Regent snapshot may already
            // hold a third-party texture and is strictly reserved for pool/cleanup restoration.
            return IsConfirmedVanillaModelPortrait(model, curTex);
        }

        private static bool IsConfirmedVanillaModelPortrait(object model, object candidateTex) {
            if (model == null || candidateTex == null) return false;
            object modelPortrait;
            return TryGetKnownVanillaModelPortrait(model, out modelPortrait) &&
                   object.ReferenceEquals(candidateTex, modelPortrait);
        }

        private static bool TryGetKnownVanillaModelPortrait(object model, out object portraitTex) {
            portraitTex = null;
            if (model == null) return false;
            CardModel cm = model as CardModel;
            if (cm != null) {
                try {
                    portraitTex = cm.Portrait;
                    return portraitTex != null;
                } catch {
                    portraitTex = null;
                    return false;
                }
            }
            try {
                Type mt = model.GetType();
                FieldInfo fi = mt.GetField("PortraitTex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (fi != null) {
                    portraitTex = fi.GetValue(model);
                    return portraitTex != null;
                }
                PropertyInfo pi = mt.GetProperty("Portrait", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                               ?? mt.GetProperty("PortraitTex", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (pi != null) {
                    portraitTex = pi.GetValue(model, null);
                    return portraitTex != null;
                }
            } catch {
                portraitTex = null;
            }
            return false;
        }

        private static bool CanReuseAnimationBinding(PortraitNodeState state, object model, string cardId, object r1, bool v1, object r2, bool v2) {
            if (v1 && !IsLayerAnimReusable(state.Portrait, model, cardId, r1)) return false;
            if (v2 && !IsLayerAnimReusable(state.AncientPortrait, model, cardId, r2)) return false;
            return v1 || v2;
        }

        private static bool IsLayerAnimReusable(PortraitLayerState layer, object model, string cardId, object rect) {
            if (!layer.Active || !layer.HasAnimBinding || layer.BindingToken <= 0L) return false;
            if (layer.ModelRef == null || !object.ReferenceEquals(layer.ModelRef.Target, model)) return false;
            if (!string.Equals(layer.BoundAnimCardId, cardId, StringComparison.OrdinalIgnoreCase)) return false;
            if (layer.BoundOwnership == null || layer.BoundOwnership.Invalidated || layer.BoundOwnership.Token != layer.BindingToken) return false;
            return IsExactBindingInSession(cardId, layer.BoundBinding, rect, layer.BindingToken);
        }

        private static void UnbindLayerIfAnimActive(PortraitLayerState layer) {
            if (!layer.HasAnimBinding && layer.BoundBinding == null && layer.BindingToken == 0L) {
                return;
            }
            long deadToken = layer.BindingToken;
            string deadCardId = layer.BoundAnimCardId;
            object deadBinding = layer.BoundBinding;
            AnimBindingOwnership deadOwn = layer.BoundOwnership;

            if (deadOwn != null) deadOwn.Invalidated = true;
            layer.HasAnimBinding = false;
            layer.BoundAnimCardId = null;
            layer.BindingToken = 0L;
            layer.BoundBinding = null;
            layer.BoundOwnership = null;

            RemoveExactBindingFromSession(deadCardId, deadBinding, deadToken);
        }

        private static void RemoveExactBindingFromSession(string cardId, object binding, long token) {
            if (string.IsNullOrWhiteSpace(cardId) || (binding == null && token <= 0L)) return;
            string key = cardId.Trim();
            object session = TryGetAnimSession(key);
            if (session == null) return;

            IList list = ReadAnimSessionBindings(session);
            if (list == null) return;

            ActiveSessionEnumFrame enumFrame = FindActiveEnumFrame(session);
            if (enumFrame != null) {
                enumFrame.DeferredRemoves.Add(new DeferredRemoveItem { Binding = binding, Token = token });
                return;
            }

            bool removedAny = false;
            for (int i = list.Count - 1; i >= 0; i--) {
                object b = list[i];
                if (b == null) continue;
                AnimBindingOwnership own = TryGetBindingOwnership(b);
                bool match = token > 0L
                    ? (own != null && own.Token == token && (binding == null || object.ReferenceEquals(b, binding)))
                    : object.ReferenceEquals(b, binding);
                if (match) {
                    list.RemoveAt(i);
                    removedAny = true;
                }
            }
            if (removedAny && list.Count == 0) {
                TryRemoveEmptySessionIfSafe(key, session, list);
            }
        }

        internal static bool TryAttemptStaleTokenCleanupForTests(string cardId, object binding, long token) {
            // Helper verifying stale-token cleanup cannot touch newer bindings or active layer state.
            RemoveExactBindingFromSession(cardId, binding, token);
            return true;
        }

        private static void ReleaseMismatchedModelState(PortraitNodeState state, object currentModel, object r1, object r2) {
            bool mismatch1 = (state.Portrait.Active || state.Portrait.HasAnimBinding) &&
                             (state.Portrait.ModelRef == null || !object.ReferenceEquals(state.Portrait.ModelRef.Target, currentModel));
            bool mismatch2 = (state.AncientPortrait.Active || state.AncientPortrait.HasAnimBinding) &&
                             (state.AncientPortrait.ModelRef == null || !object.ReferenceEquals(state.AncientPortrait.ModelRef.Target, currentModel));
            if (!mismatch1 && !mismatch2) return;

            state.DisplayEpoch++;
            if (mismatch1) {
                UnbindLayerIfAnimActive(state.Portrait);
                state.Portrait.ClearOwnership();
                IncrementAmbiguousPreserved();
            }
            if (mismatch2) {
                UnbindLayerIfAnimActive(state.AncientPortrait);
                state.AncientPortrait.ClearOwnership();
                IncrementAmbiguousPreserved();
            }
            ReleaseNodeActiveTrackedIfEmpty(state);
        }

        private static void CleanupPortraitNodeState(PortraitNodeState state, object cardNode, object r1, object r2, object expectedModel) {
            state.DisplayEpoch++;
            long cleanupEpoch = state.DisplayEpoch;
            try {
                UnbindLayerIfAnimActive(state.Portrait);
                UnbindLayerIfAnimActive(state.AncientPortrait);
                CleanupSingleLayer(state.Portrait, r1, expectedModel);
                if (state.DisplayEpoch != cleanupEpoch) {
                    return;
                }
                if (cardNode != null && !RegentCommon.IsValidObject(cardNode)) {
                    state.AncientPortrait.ClearOwnership();
                    return;
                }
                object freshR1, freshR2;
                object targetR2 = r2;
                if (cardNode != null) {
                    if (expectedModel != null && !object.ReferenceEquals(ReadCardModel(cardNode), expectedModel)) {
                        state.AncientPortrait.ClearOwnership();
                        IncrementAmbiguousPreserved();
                        return;
                    }
                    ReadPortraitRects(cardNode, out freshR1, out freshR2);
                    targetR2 = freshR2;
                }
                CleanupSingleLayer(state.AncientPortrait, targetR2, expectedModel);
            } finally {
                ReleaseNodeActiveTrackedIfEmpty(state);
            }
        }

        private static void CleanupSingleLayer(PortraitLayerState layer, object rect, object expectedModel) {
            if (!layer.Active && !layer.HasAnimBinding) {
                return;
            }
            long expectedEpoch = layer.StateEpoch;
            try {
                if (rect == null || !RegentCommon.IsValidObject(rect)) {
                    return;
                }
                if (expectedModel == null || layer.ModelRef == null || !object.ReferenceEquals(layer.ModelRef.Target, expectedModel)) {
                    IncrementAmbiguousPreserved();
                    return;
                }

                bool restoredAny = false;
                bool preservedExternal = false;

                // Restore each property independently ONLY when still owning that exact channel and display epoch!
                if (layer.HasCommittedTex && layer.TexSnapCaptured) {
                    object curTex = ReadRectTexture(rect);
                    if (object.ReferenceEquals(curTex, layer.LastWrittenTex)) {
                        if (layer.OriginalTexture != null && !RegentCommon.IsValidObject(layer.OriginalTexture)) {
                            RecordSafetySkip();
                        } else {
                            WriteRectTexture(rect, layer.OriginalTexture);
                            if (layer.StateEpoch != expectedEpoch || !RegentCommon.IsValidObject(rect)) {
                                return;
                            }
                            restoredAny = true;
                        }
                    } else {
                        preservedExternal = true;
                    }
                }

                if (layer.HasCommittedVisibility && layer.VisSnapCaptured) {
                    bool curVis = ReadRectVisible(rect);
                    if (curVis == layer.LastWrittenVisible) {
                        if (curVis != layer.OriginalVisible) {
                            WriteRectVisible(rect, layer.OriginalVisible);
                            if (layer.StateEpoch != expectedEpoch || !RegentCommon.IsValidObject(rect)) {
                                return;
                            }
                        }
                        restoredAny = true;
                    } else {
                        preservedExternal = true;
                    }
                }

                if (layer.HasCommittedStretch && layer.StretchSnapCaptured) {
                    int curStretch = ReadRectStretchMode(rect);
                    if (curStretch == layer.LastWrittenStretch) {
                        if (curStretch != layer.OriginalStretchMode) {
                            WriteRectStretchMode(rect, layer.OriginalStretchMode);
                            if (layer.StateEpoch != expectedEpoch) {
                                return;
                            }
                        }
                        restoredAny = true;
                    } else {
                        preservedExternal = true;
                    }
                }

                if (restoredAny && (CompatConfig.EnableBasicDiagnostics || _testAccessor != null)) {
                    Interlocked.Increment(ref _scopeRestores);
                }
                if (preservedExternal) {
                    IncrementAmbiguousPreserved();
                }
            } finally {
                if (layer.StateEpoch == expectedEpoch) {
                    layer.ClearOwnership();
                }
            }
        }

        private static void ClearTrackedStateForced(PortraitNodeState state) {
            state.DisplayEpoch++;
            UnbindLayerIfAnimActive(state.Portrait);
            UnbindLayerIfAnimActive(state.AncientPortrait);
            state.Portrait.ClearOwnership();
            state.AncientPortrait.ClearOwnership();
            ReleaseNodeActiveTrackedIfEmpty(state);
        }

        private static PortraitNodeState TryGetNodeState(object cardNode) {
            if (Volatile.Read(ref _activeTrackedNodeCount) <= 0) return null;
            return TryGetNodeStateRaw(cardNode);
        }

        private static PortraitNodeState TryGetNodeStateRaw(object cardNode) {
            ConditionalWeakTable<object, PortraitNodeState> tbl = _nodeStates;
            PortraitNodeState state;
            if (tbl != null && tbl.TryGetValue(cardNode, out state)) {
                return state;
            }
            return null;
        }

        private static bool TryResolveReplacementOnce(object model, string cardId, object cardNode, out object tex) {
            tex = null;
            if (string.IsNullOrWhiteSpace(cardId)) return false;

            if (_testAccessor == null) {
                string trimmed = cardId.Trim();
                IDictionary ce = _cardEntries;
                IDictionary cue = _cardUpgradeEntries;
                IDictionary ae = _animEntries;
                IDictionary rr = _randomRecords;
                if (ce != null && cue != null && ae != null && rr != null &&
                    cue.Count == 0 && !ce.Contains(trimmed) && !ae.Contains(trimmed) && !rr.Contains(trimmed)) {
                    return false;
                }
            }

            ulong instId = ReadCardInstanceId(cardNode);
            int logicalKey = ReadLogicalCardKey(model);
            return InvokeTryResolveReplacementTexture(model, cardId, instId, logicalKey, out tex);
        }

        // =========================================================================
        // Thread-Local Enumeration Helper & Zero-Reflection Accessor Bridges
        // =========================================================================

        private static ActiveSessionEnumFrame AcquireEnumFrame(object session, string cardId, IList bindings) {
            List<ActiveSessionEnumFrame> list = _activeEnumFrames;
            if (list == null) {
                list = new List<ActiveSessionEnumFrame>(2);
                _activeEnumFrames = list;
            }
            ActiveSessionEnumFrame f = null;
            if (list.Count == 0) {
                f = _cachedIdleEnumFrame;
                if (f != null) _cachedIdleEnumFrame = null;
            }
            if (f == null) {
                f = new ActiveSessionEnumFrame();
            }
            f.Reset(session, cardId, bindings);
            list.Add(f);
            return f;
        }

        [ThreadStatic]
        private static ActiveSessionEnumFrame _cachedIdleEnumFrame;

        private static void ReleaseEnumFrame(ActiveSessionEnumFrame f) {
            List<ActiveSessionEnumFrame> list = _activeEnumFrames;
            if (list != null) {
                for (int i = list.Count - 1; i >= 0; i--) {
                    if (object.ReferenceEquals(list[i], f)) {
                        list.RemoveAt(i);
                        break;
                    }
                }
            }
            f.Reset(null, null, null);
            if (_cachedIdleEnumFrame == null) {
                _cachedIdleEnumFrame = f;
            }
        }

        private static ActiveSessionEnumFrame FindActiveEnumFrame(object session) {
            List<ActiveSessionEnumFrame> list = _activeEnumFrames;
            if (list == null || list.Count == 0 || session == null) return null;
            for (int i = 0; i < list.Count; i++) {
                if (object.ReferenceEquals(list[i].Session, session)) {
                    return list[i];
                }
            }
            return null;
        }

        private static object ReadCardModel(object cardNode) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetModel(cardNode);
            NCard nc = cardNode as NCard;
            return nc != null ? nc.Model : null;
        }

        private static ulong ReadCardInstanceId(object obj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetCardInstanceId(obj);
            GodotObject go = obj as GodotObject;
            return go != null ? go.GetInstanceId() : 0UL;
        }

        private static int ReadLogicalCardKey(object model) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetLogicalCardKey(model);
            return RuntimeHelpers.GetHashCode(model);
        }

        private static void ReadPortraitRects(object cardNode, out object rect1, out object rect2) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.GetPortraitRects(cardNode, out rect1, out rect2);
                return;
            }
            rect1 = _dGetPortraitRect != null ? _dGetPortraitRect(cardNode) : null;
            rect2 = _dGetAncientRect != null ? _dGetAncientRect(cardNode) : null;
        }

        private static object ReadRectTexture(object rectObj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetRectTexture(rectObj);
            TextureRect tr = rectObj as TextureRect;
            return tr != null ? tr.Texture : null;
        }

        private static void WriteRectTexture(object rectObj, object texObj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.SetRectTexture(rectObj, texObj);
                return;
            }
            TextureRect tr = rectObj as TextureRect;
            if (tr != null) {
                tr.Texture = texObj as Texture2D;
            }
        }

        private static bool ReadRectVisible(object rectObj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetRectVisible(rectObj);
            CanvasItem ci = rectObj as CanvasItem;
            return ci != null && ci.Visible;
        }

        private static void WriteRectVisible(object rectObj, bool visible) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.SetRectVisible(rectObj, visible);
                return;
            }
            CanvasItem ci = rectObj as CanvasItem;
            if (ci != null) {
                ci.Visible = visible;
            }
        }

        private static int ReadRectStretchMode(object rectObj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetRectStretchMode(rectObj);
            TextureRect tr = rectObj as TextureRect;
            return tr != null ? (int)tr.StretchMode : 0;
        }

        private static void WriteRectStretchMode(object rectObj, int mode) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.SetRectStretchMode(rectObj, mode);
                return;
            }
            TextureRect tr = rectObj as TextureRect;
            if (tr != null) {
                tr.StretchMode = (TextureRect.StretchModeEnum)mode;
            }
        }

        private static IDictionary GetAnimSessionsDict() {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimSessions();
            return _animSessions;
        }

        private static object TryGetAnimSession(string cardId) {
            IDictionary sessions = GetAnimSessionsDict();
            if (sessions == null || string.IsNullOrWhiteSpace(cardId)) return null;
            string key = cardId.Trim();
            return sessions.Contains(key) ? sessions[key] : null;
        }

        private static string ReadAnimSessionCardId(object session) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimSessionCardId(session);
            return _dGetAnimSessionCardId != null ? (_dGetAnimSessionCardId(session) as string) : null;
        }

        private static object ReadAnimSessionEntry(object session) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimSessionEntry(session);
            return _dGetAnimSessionEntry != null ? _dGetAnimSessionEntry(session) : null;
        }

        private static int ReadAnimSessionFrameIndex(object session) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimSessionFrameIndex(session);
            return _dGetAnimSessionFrameIndex != null ? _dGetAnimSessionFrameIndex(session) : 0;
        }

        private static IList ReadAnimSessionBindings(object session) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimSessionBindings(session);
            return _dGetAnimSessionBindings != null ? (_dGetAnimSessionBindings(session) as IList) : null;
        }

        private static int ReadAnimEntryFrameCount(object entry) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimEntryFrameCount(entry);
            IList frames = _dGetAnimEntryFrames != null ? (_dGetAnimEntryFrames(entry) as IList) : null;
            return frames != null ? frames.Count : 0;
        }

        private static string ReadAnimFrameImage(object entry, int index) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimFrameImage(entry, index);
            IList frames = _dGetAnimEntryFrames != null ? (_dGetAnimEntryFrames(entry) as IList) : null;
            if (frames == null || index < 0 || index >= frames.Count) return null;
            object f = frames[index];
            return (f != null && _dGetAnimFrameImage != null) ? (_dGetAnimFrameImage(f) as string) : null;
        }

        private static object InvokeAnimLoadTexture(string path) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.LoadAnimTexture(path);
            return _dAnimLoadTexture != null ? _dAnimLoadTexture(path) : null;
        }

        private static object ReadAnimBindingTarget(object binding) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.GetAnimBindingTarget(binding);
            return _dGetAnimBindingTarget != null ? _dGetAnimBindingTarget(binding) : null;
        }

        private static object CreateAnimBindingObject(ulong targetId, object rect) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.CreateAnimBinding(targetId, rect);
            return _dCreateAnimBinding != null ? _dCreateAnimBinding(targetId, rect) : null;
        }

        private static bool IsExactBindingInSession(string cardId, object binding, object rectObj, long token) {
            if (binding == null || rectObj == null || token <= 0L) return false;
            object session = TryGetAnimSession(cardId);
            if (session == null) return false;
            IList list = ReadAnimSessionBindings(session);
            if (list != null) {
                for (int i = 0; i < list.Count; i++) {
                    if (object.ReferenceEquals(list[i], binding)) {
                        AnimBindingOwnership own = TryGetBindingOwnership(binding);
                        return own != null && !own.Invalidated && own.Token == token && object.ReferenceEquals(ReadAnimBindingTarget(binding), rectObj);
                    }
                }
            }
            ActiveSessionEnumFrame ef = FindActiveEnumFrame(session);
            if (ef != null) {
                for (int i = 0; i < ef.DeferredAdds.Count; i++) {
                    if (object.ReferenceEquals(ef.DeferredAdds[i].Binding, binding)) {
                        AnimBindingOwnership own = ef.DeferredAdds[i].Ownership;
                        return own != null && !own.Invalidated && own.Token == token;
                    }
                }
            }
            return false;
        }

        private static object ReadPortraitStateTex(object entry) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.ReadStateTexture(entry);
            return _pStateTexture != null ? _pStateTexture.GetValue(entry, null) : null;
        }

        private static int ReadPortraitStateStretch(object entry) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.ReadStateStretchMode(entry);
            object val = _pStateStretch != null ? _pStateStretch.GetValue(entry, null) : null;
            return val != null ? Convert.ToInt32(val) : 0;
        }

        private static string InvokeResolveCardId(object model) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.ResolveCardId(model);
            CardModel cm = model as CardModel;
            return (_dResolveCardId != null && cm != null) ? _dResolveCardId(cm) : string.Empty;
        }

        private static bool InvokeTryResolveReplacementTexture(object model, string cardId, ulong instId, int logicalKey, out object tex) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.TryResolveReplacementTexture(model, cardId, instId, logicalKey, out tex);
            CardModel cm = model as CardModel;
            if (_dTryResolveTex != null && cm != null) {
                Texture2D typed;
                bool ok = _dTryResolveTex(cm, cardId, instId, logicalKey, out typed);
                tex = typed;
                return ok;
            }
            tex = null;
            return false;
        }

        private static bool InvokeHasAnimation(string cardId) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) return acc.HasAnimation(cardId);
            return _dHasAnimation != null && _dHasAnimation(cardId);
        }

        private static void InvokeBindAnimation(string cardId, object r1, object r2) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.BindAnimation(cardId, r1, r2);
                return;
            }
            if (_dBindAnim != null) {
                _dBindAnim(cardId, BuildRectArray(r1, r2));
            }
        }

        private static void InvokeApplyAnimationFrame(string cardId) {
            object session = TryGetAnimSession(cardId);
            if (session == null) return;
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.ApplyAnimationFrame(session);
                return;
            }
            if (_dApplyCurrentFrame != null) {
                _dApplyCurrentFrame(session);
            }
        }

        private static void InvokeUpdateBlurParams(object cardNode) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.UpdatePortraitBlurParams(cardNode);
                return;
            }
            if (_dUpdateBlurParams != null) {
                _dUpdateBlurParams(cardNode);
            }
        }

        private static void InvokeOrigStateOp(Action<string, object, object> del, MethodInfo fallback, string cardId, object rectObj, object cacheObj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                if (fallback == _mOrigRemember) acc.InvokeOriginalRemember(cardId, rectObj, cacheObj);
                else if (fallback == _mOrigRestore) acc.InvokeOriginalRestore(cardId, rectObj, cacheObj);
                else if (fallback == _mOrigClearGen) acc.InvokeOriginalClearGenerated(cardId, rectObj, cacheObj);
                return;
            }
            if (del != null) {
                del(cardId, rectObj, cacheObj);
            } else if (fallback != null) {
                fallback.Invoke(null, new object[] { cardId, rectObj, cacheObj });
            }
        }

        private static void InvokeOrigApplyTex(object rectObj, object texObj) {
            IRegentPortraitTestAccessor acc = _testAccessor;
            if (acc != null) {
                acc.InvokeOriginalApplyPortraitTexture(rectObj, texObj);
                return;
            }
            if (_dOrigApplyTex != null) {
                _dOrigApplyTex(rectObj, texObj);
            } else if (_mOrigApplyTex != null) {
                _mOrigApplyTex.Invoke(null, new object[] { rectObj, texObj });
            }
        }

        private static TextureRect[] BuildRectArray(object r1, object r2) {
            TextureRect t1 = r1 as TextureRect;
            TextureRect t2 = r2 as TextureRect;
            if (t1 != null && t2 != null) return new TextureRect[] { t1, t2 };
            if (t1 != null) return new TextureRect[] { t1 };
            if (t2 != null) return new TextureRect[] { t2 };
            return new TextureRect[0];
        }

        private static IDictionary GetStaticDictionaryField(Type type, string fieldName) {
            FieldInfo fi = type.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            if (fi == null) return null;
            return fi.GetValue(null) as IDictionary;
        }

        private static List<CodeInstruction> ReadInstructionsSafe(MethodBase method, Func<MethodBase, List<CodeInstruction>> reader) {
            if (method == null) return null;
            try {
                return reader != null ? reader(method) : PatchProcessor.GetOriginalInstructions(method);
            } catch {
                return null;
            }
        }

        private static void IncrementScopeMiss() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _scopeMissSkips);
            }
        }

        private static void IncrementScopeHit() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _scopeHitApplies);
            }
        }

        private static void IncrementAmbiguousPreserved() {
            if (CompatConfig.EnableBasicDiagnostics || _testAccessor != null) {
                Interlocked.Increment(ref _scopeAmbiguousPreserved);
            }
        }

        private static void RecordScopeUnsupported(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkScopeTerminal(false, "Unsupported", reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void RecordScopeSkip(PatchRegistry registry, string adapterKey, string targetDesc, string reason) {
            MarkScopeSkipOrTerminal(reason);
            registry.Record(adapterKey, targetDesc, HookInstallStatus.Unsupported, reason);
        }

        private static void MarkScopeSkipOrTerminal(string reason) {
            MarkScopeTerminal(false, "Skipped(" + reason + ")", reason);
        }

        private static void MarkScopeTerminal(bool active, string statusTag, string reason) {
            lock (LifecycleSync) {
                _scopeTerminal = true;
                _scopeActive = active;
                _scopeStatusTag = statusTag;
                _scopeFailureReason = reason;
            }
        }

        private static long GetTokenForRect(this PendingBindSpec spec, object rect) {
            if (spec == null || rect == null) return 0L;
            if (object.ReferenceEquals(spec.Rect1, rect)) return spec.Token1;
            if (object.ReferenceEquals(spec.Rect2, rect)) return spec.Token2;
            return 0L;
        }

        private static PortraitLayerState GetLayerForRect(this PendingBindSpec spec, object rect) {
            if (spec == null || rect == null) return null;
            if (object.ReferenceEquals(spec.Rect1, rect)) return spec.Layer1;
            if (object.ReferenceEquals(spec.Rect2, rect)) return spec.Layer2;
            return null;
        }

        private static bool ContainsRect(this PendingBindSpec spec, object rect) {
            return spec != null && rect != null && (object.ReferenceEquals(spec.Rect1, rect) || object.ReferenceEquals(spec.Rect2, rect));
        }
    }
}
