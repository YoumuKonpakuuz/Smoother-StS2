using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;

namespace Sts2PerfCompatFix {
    internal sealed class HarmonyAlcState {
        private int _subscribeClaimed;
        public volatile bool SubscriptionSucceeded;
        public volatile bool UnloadingObserved;

        public bool TryClaimSubscribe() {
            return Interlocked.CompareExchange(ref _subscribeClaimed, 1, 0) == 0;
        }
    }

    internal sealed class HarmonyWeakModuleEntry {
        public readonly WeakReference<Module> Target;
        public readonly HarmonyAlcState AlcState;

        public HarmonyWeakModuleEntry(Module module, HarmonyAlcState alcState) {
            Target = new WeakReference<Module>(module);
            AlcState = alcState;
        }
    }

    internal sealed class HarmonyModuleSnapshot {
        public readonly long Generation;
        public readonly Dictionary<Guid, Module> UniqueStrongModules;
        public readonly Dictionary<Guid, HarmonyWeakModuleEntry> UniqueWeakModules;
        public readonly HashSet<Guid> DuplicateMvids;
        public readonly HashSet<Guid> UnloadingMvids;
        public readonly HashSet<Guid> DynamicOrEmptyMvids;

        public HarmonyModuleSnapshot(
            long generation,
            Dictionary<Guid, Module> uniqueStrongModules,
            Dictionary<Guid, HarmonyWeakModuleEntry> uniqueWeakModules,
            HashSet<Guid> duplicateMvids,
            HashSet<Guid> unloadingMvids,
            HashSet<Guid> dynamicOrEmptyMvids
        ) {
            Generation = generation;
            UniqueStrongModules = uniqueStrongModules;
            UniqueWeakModules = uniqueWeakModules;
            DuplicateMvids = duplicateMvids;
            UnloadingMvids = unloadingMvids;
            DynamicOrEmptyMvids = dynamicOrEmptyMvids;
        }
    }

    internal struct HarmonyModuleCacheStats {
        public bool Installed;
        public bool Disabled;
        public string DisabledReason;
        public string StatusTag;
        public long CurrentGeneration;
        public long SnapshotGeneration;
        public int StrongModuleCount;
        public int WeakModuleCount;
        public int UniqueModuleCount;
        public int DuplicateMvidCount;
        public int UnloadingMvidCount;
        public int DynamicMvidCount;
        public int UnsupportedMvidCount;
        public long StrongHits;
        public long WeakHits;
        public long Hits;
        public long Fallbacks;
        public long FbDisabled;
        public long FbReentrancy;
        public long FbBadGuid;
        public long FbStaleOrNotReady;
        public long FbDuplicateMvid;
        public long FbUnloadingObserved;
        public long FbDynamicOrUnsupported;
        public long FbWeakTargetLost;
        public long FbNotFound;
        public long AlcSubNewCount;
        public long AlcSubErrorCount;
        public long AlcUnloadingEvents;
        public long RebuildCount;
        public long BuildErrorCount;
        public long StaleAbortedBuildCount;
        public long LastBuildTicks;
        public long MaxBuildTicks;
        public long TotalBuildTicks;
        public long TotalMainThreadBuildTicks;
        public long TranspilerApplyCount;
    }

    /// <summary>
    /// Generation-stamped, immutable read-only MVID-to-Module snapshot cache for
    /// HarmonyLib.AccessTools.GetMethodByModuleAndToken. Static assemblies use strong
    /// module references; unique non-dynamic collectible ALC assemblies use WeakReference&lt;Module&gt;
    /// paired with idempotent ALC.Unloading state tracking (without holding long-lived strong roots
    /// to collectible modules, assemblies, or load contexts).
    /// </summary>
    internal sealed class HarmonyModuleCacheEngine {
        private static readonly ConditionalWeakTable<AssemblyLoadContext, HarmonyAlcState>.CreateValueCallback AlcStateFactory = CreateAlcState;

        private readonly object _buildSync = new object();
        private readonly Func<Assembly[]> _getAssemblies;
        private readonly Func<Assembly, AssemblyLoadContext> _getLoadContext;
        private readonly Func<bool> _isSafeRebuildContext;
        private readonly Func<bool> _isShuttingDown;
        private readonly ConditionalWeakTable<AssemblyLoadContext, HarmonyAlcState> _alcStates =
            new ConditionalWeakTable<AssemblyLoadContext, HarmonyAlcState>();
        private readonly WeakReference<HarmonyModuleCacheEngine> _weakSelf;

        private long _generation = 1L;
        private long _lastAttemptedGeneration = 0L;
        private long _lastWeakLossRefreshGen = 0L;
        private HarmonyModuleSnapshot _snapshot;
        private volatile bool _installed;
        private volatile bool _disabled;
        private volatile string _disabledReason;

        private long _strongHits;
        private long _weakHits;
        private long _fbDisabled;
        private long _fbReentrancy;
        private long _fbBadGuid;
        private long _fbStaleOrNotReady;
        private long _fbDuplicateMvid;
        private long _fbUnloadingObserved;
        private long _fbDynamicOrUnsupported;
        private long _fbWeakTargetLost;
        private long _fbNotFound;
        private long _alcSubNewCount;
        private long _alcSubErrorCount;
        private long _alcUnloadingEvents;
        private long _rebuildCount;
        private long _buildErrorCount;
        private long _staleAbortedBuildCount;
        private long _lastBuildTicks;
        private long _maxBuildTicks;
        private long _totalBuildTicks;
        private long _totalMainThreadBuildTicks;
        private long _transpilerApplyCount;

        [ThreadStatic]
        private static int _reentrancyDepth;

        public HarmonyModuleCacheEngine(
            Func<Assembly[]> getAssemblies,
            Func<Assembly, AssemblyLoadContext> getLoadContext,
            Func<bool> isSafeRebuildContext,
            Func<bool> isShuttingDown
        ) {
            _getAssemblies = getAssemblies;
            _getLoadContext = getLoadContext;
            _isSafeRebuildContext = isSafeRebuildContext;
            _isShuttingDown = isShuttingDown;
            _weakSelf = new WeakReference<HarmonyModuleCacheEngine>(this);
        }

        private static HarmonyAlcState CreateAlcState(AssemblyLoadContext alc) {
            return new HarmonyAlcState();
        }

        private static Action<AssemblyLoadContext> CreateUnloadingHandler(
            HarmonyAlcState state,
            WeakReference<HarmonyModuleCacheEngine> weakEngine
        ) {
            return delegate(AssemblyLoadContext unloadingAlc) {
                try {
                    if (state != null) {
                        state.UnloadingObserved = true;
                    }
                    HarmonyModuleCacheEngine eng;
                    if (weakEngine != null && weakEngine.TryGetTarget(out eng) && eng != null) {
                        eng.OnAlcUnloadingObserved();
                    }
                } catch {}
            };
        }

        private void OnAlcUnloadingObserved() {
            Interlocked.Increment(ref _alcUnloadingEvents);
            Interlocked.Increment(ref _generation);
        }

        private HarmonyAlcState GetOrSubscribeAlcState(AssemblyLoadContext alc) {
            if (alc == null) return null;
            HarmonyAlcState state = _alcStates.GetValue(alc, AlcStateFactory);
            if (state == null) return null;

            if (!state.SubscriptionSucceeded && !state.UnloadingObserved && state.TryClaimSubscribe()) {
                try {
                    alc.Unloading += CreateUnloadingHandler(state, _weakSelf);
                    state.SubscriptionSucceeded = true;
                    Interlocked.Increment(ref _alcSubNewCount);
                } catch {
                    state.SubscriptionSucceeded = false;
                    Interlocked.Increment(ref _alcSubErrorCount);
                }
            }
            return state;
        }

        public bool IsInstalled { get { return _installed; } }
        public bool IsDisabled { get { return _disabled; } }
        public long CurrentGeneration { get { return Volatile.Read(ref _generation); } }

        public void MarkInstalled() {
            _installed = true;
        }

        public void RecordTranspilerApplied() {
            Interlocked.Increment(ref _transpilerApplyCount);
        }

        public void Disable(string reason) {
            if (!_disabled) {
                _disabledReason = string.IsNullOrEmpty(reason) ? "Disabled" : reason;
                _disabled = true;
            }
            Volatile.Write(ref _snapshot, null);
        }

        public long NotifyAssemblyLoaded() {
            return Interlocked.Increment(ref _generation);
        }

        internal void InjectSnapshotForTest(HarmonyModuleSnapshot snap) {
            Volatile.Write(ref _snapshot, snap);
        }

        public bool TryGetUniqueModule(string moduleGUID, out Module module) {
            module = null;
            if (_reentrancyDepth > 0) {
                Interlocked.Increment(ref _fbReentrancy);
                return false;
            }

            _reentrancyDepth++;
            try {
                if (!_installed || _disabled || (_isShuttingDown != null && _isShuttingDown())) {
                    Interlocked.Increment(ref _fbDisabled);
                    return false;
                }

                HarmonyModuleSnapshot snap = Volatile.Read(ref _snapshot);
                long curGen = Volatile.Read(ref _generation);
                if (snap == null || snap.Generation != curGen) {
                    Interlocked.Increment(ref _fbStaleOrNotReady);
                    return false;
                }

                if (string.IsNullOrEmpty(moduleGUID)) {
                    Interlocked.Increment(ref _fbBadGuid);
                    return false;
                }
                Guid mvid;
                if (!Guid.TryParse(moduleGUID, out mvid)) {
                    Interlocked.Increment(ref _fbBadGuid);
                    return false;
                }

                Module strongMod;
                if (snap.UniqueStrongModules.TryGetValue(mvid, out strongMod) && strongMod != null) {
                    if (Volatile.Read(ref _generation) != snap.Generation) {
                        Interlocked.Increment(ref _fbStaleOrNotReady);
                        return false;
                    }
                    module = strongMod;
                    Interlocked.Increment(ref _strongHits);
                    return true;
                }

                HarmonyWeakModuleEntry weakEntry;
                if (snap.UniqueWeakModules.TryGetValue(mvid, out weakEntry) && weakEntry != null) {
                    if (weakEntry.AlcState == null || weakEntry.AlcState.UnloadingObserved) {
                        Interlocked.Increment(ref _fbUnloadingObserved);
                        return false;
                    }
                    if (Volatile.Read(ref _generation) != snap.Generation) {
                        Interlocked.Increment(ref _fbStaleOrNotReady);
                        return false;
                    }

                    Module weakMod;
                    if (!weakEntry.Target.TryGetTarget(out weakMod) || weakMod == null) {
                        Interlocked.Increment(ref _fbWeakTargetLost);
                        long prevLossGen = Volatile.Read(ref _lastWeakLossRefreshGen);
                        if (snap.Generation > prevLossGen &&
                            Interlocked.CompareExchange(ref _lastWeakLossRefreshGen, snap.Generation, prevLossGen) == prevLossGen) {
                            Interlocked.Increment(ref _generation);
                        }
                        return false;
                    }

                    if (weakEntry.AlcState.UnloadingObserved) {
                        weakMod = null;
                        Interlocked.Increment(ref _fbUnloadingObserved);
                        return false;
                    }
                    if (Volatile.Read(ref _generation) != snap.Generation) {
                        weakMod = null;
                        Interlocked.Increment(ref _fbStaleOrNotReady);
                        return false;
                    }

                    module = weakMod;
                    Interlocked.Increment(ref _weakHits);
                    return true;
                }

                if (snap.DuplicateMvids.Contains(mvid)) {
                    Interlocked.Increment(ref _fbDuplicateMvid);
                    return false;
                }
                if (snap.UnloadingMvids.Contains(mvid)) {
                    Interlocked.Increment(ref _fbUnloadingObserved);
                    return false;
                }
                if (snap.DynamicOrEmptyMvids.Contains(mvid)) {
                    Interlocked.Increment(ref _fbDynamicOrUnsupported);
                    return false;
                }

                Interlocked.Increment(ref _fbNotFound);
                return false;
            } finally {
                _reentrancyDepth--;
            }
        }

        public bool TryRebuildIfSafeAndNeeded(bool forceSafePoint, bool onMainThread) {
            if (_reentrancyDepth > 0) return false;
            if (!_installed || _disabled || (_isShuttingDown != null && _isShuttingDown())) return false;

            long curGen = Volatile.Read(ref _generation);
            if (curGen == Volatile.Read(ref _lastAttemptedGeneration)) return false;

            HarmonyModuleSnapshot curSnap = Volatile.Read(ref _snapshot);
            if (curSnap != null && curSnap.Generation == curGen) return false;

            if (!forceSafePoint && _isSafeRebuildContext != null && !_isSafeRebuildContext()) {
                return false;
            }

            // Never wait on build lock from frame/pump calls.
            if (!Monitor.TryEnter(_buildSync)) return false;

            _reentrancyDepth++;
            try {
                long targetGen = Volatile.Read(ref _generation);
                if (!_installed || _disabled || (_isShuttingDown != null && _isShuttingDown())) return false;
                if (targetGen == Volatile.Read(ref _lastAttemptedGeneration)) return false;

                HarmonyModuleSnapshot snapInside = Volatile.Read(ref _snapshot);
                if (snapInside != null && snapInside.Generation == targetGen) return false;

                if (!forceSafePoint && _isSafeRebuildContext != null && !_isSafeRebuildContext()) {
                    return false;
                }

                // Attempt at most once per generation.
                Volatile.Write(ref _lastAttemptedGeneration, targetGen);
                return BuildAndPublishSnapshotLocked(targetGen, onMainThread);
            } finally {
                _reentrancyDepth--;
                Monitor.Exit(_buildSync);
            }
        }

        private bool BuildAndPublishSnapshotLocked(long targetGen, bool onMainThread) {
            long startTicks = Stopwatch.GetTimestamp();
            Dictionary<Guid, Module> seenFirstModule = null;
            try {
                Assembly[] assemblies = _getAssemblies != null ? _getAssemblies() : AppDomain.CurrentDomain.GetAssemblies();
                if (assemblies == null) {
                    Interlocked.Increment(ref _buildErrorCount);
                    return false;
                }

                int cap = Math.Max(64, assemblies.Length);
                seenFirstModule = new Dictionary<Guid, Module>(cap);
                Dictionary<Guid, Module> uniqueStrong = new Dictionary<Guid, Module>(cap);
                Dictionary<Guid, HarmonyWeakModuleEntry> uniqueWeak = new Dictionary<Guid, HarmonyWeakModuleEntry>(32);
                HashSet<Guid> duplicateMvids = new HashSet<Guid>();
                HashSet<Guid> unloadingMvids = new HashSet<Guid>();
                HashSet<Guid> dynamicOrEmptyMvids = new HashSet<Guid>();

                for (int i = 0; i < assemblies.Length; i++) {
                    if (Volatile.Read(ref _generation) != targetGen || _disabled || (_isShuttingDown != null && _isShuttingDown())) {
                        Interlocked.Increment(ref _staleAbortedBuildCount);
                        return false;
                    }

                    Assembly asm = assemblies[i];
                    if (asm == null) {
                        Interlocked.Increment(ref _buildErrorCount);
                        return false;
                    }

                    bool asmDynamic = asm.IsDynamic;
                    AssemblyLoadContext alc = _getLoadContext != null ? _getLoadContext(asm) : AssemblyLoadContext.GetLoadContext(asm);
                    bool isCollectible = alc != null && alc.IsCollectible;
                    HarmonyAlcState alcState = (!asmDynamic && isCollectible) ? GetOrSubscribeAlcState(alc) : null;
                    bool alcUnloadingOrBad = isCollectible && (alcState == null || !alcState.SubscriptionSucceeded || alcState.UnloadingObserved);

                    Module[] mods = asm.GetModules();
                    if (mods == null) {
                        Interlocked.Increment(ref _buildErrorCount);
                        return false;
                    }

                    for (int m = 0; m < mods.Length; m++) {
                        Module mod = mods[m];
                        if (mod == null) {
                            Interlocked.Increment(ref _buildErrorCount);
                            return false;
                        }

                        Guid mvid = mod.ModuleVersionId;
                        if (mvid == Guid.Empty) {
                            continue;
                        }

                        if (duplicateMvids.Contains(mvid)) {
                            continue;
                        }

                        // Cross-classification identity check across all strong/weak/unloading/dynamic assemblies.
                        Module prevMod;
                        if (seenFirstModule.TryGetValue(mvid, out prevMod)) {
                            if (!object.ReferenceEquals(prevMod, mod)) {
                                uniqueStrong.Remove(mvid);
                                uniqueWeak.Remove(mvid);
                                unloadingMvids.Remove(mvid);
                                dynamicOrEmptyMvids.Remove(mvid);
                                duplicateMvids.Add(mvid);
                            }
                            continue;
                        }

                        seenFirstModule[mvid] = mod;
                        bool isDynamicMod = asmDynamic || (mod is ModuleBuilder);
                        if (isDynamicMod) {
                            dynamicOrEmptyMvids.Add(mvid);
                            continue;
                        }

                        if (!isCollectible) {
                            uniqueStrong[mvid] = mod;
                            continue;
                        }

                        if (alcUnloadingOrBad) {
                            unloadingMvids.Add(mvid);
                            continue;
                        }

                        uniqueWeak[mvid] = new HarmonyWeakModuleEntry(mod, alcState);
                    }
                }

                // Clear local module identity table before final publish so no extra refs linger on stack frame.
                seenFirstModule.Clear();
                seenFirstModule = null;

                if (Volatile.Read(ref _generation) != targetGen || _disabled || (_isShuttingDown != null && _isShuttingDown())) {
                    Interlocked.Increment(ref _staleAbortedBuildCount);
                    return false;
                }

                HarmonyModuleSnapshot created = new HarmonyModuleSnapshot(
                    targetGen,
                    uniqueStrong,
                    uniqueWeak,
                    duplicateMvids,
                    unloadingMvids,
                    dynamicOrEmptyMvids
                );
                Volatile.Write(ref _snapshot, created);
                return true;
            } catch {
                // Never publish partial results; revert visibility if failure occurred.
                Interlocked.Increment(ref _buildErrorCount);
                return false;
            } finally {
                if (seenFirstModule != null) {
                    seenFirstModule.Clear();
                }
                long elapsed = Stopwatch.GetTimestamp() - startTicks;
                if (elapsed < 0L) elapsed = 0L;
                Interlocked.Increment(ref _rebuildCount);
                Volatile.Write(ref _lastBuildTicks, elapsed);
                Interlocked.Add(ref _totalBuildTicks, elapsed);
                if (onMainThread) {
                    Interlocked.Add(ref _totalMainThreadBuildTicks, elapsed);
                }
                UpdateMaxTicks(elapsed);
            }
        }

        private void UpdateMaxTicks(long elapsed) {
            while (true) {
                long prev = Volatile.Read(ref _maxBuildTicks);
                if (elapsed <= prev) return;
                if (Interlocked.CompareExchange(ref _maxBuildTicks, elapsed, prev) == prev) return;
            }
        }

        public HarmonyModuleCacheStats GetStats(bool configEnabled) {
            HarmonyModuleCacheStats s = new HarmonyModuleCacheStats();
            s.Installed = _installed;
            s.Disabled = _disabled;
            s.DisabledReason = _disabledReason;
            s.CurrentGeneration = Volatile.Read(ref _generation);

            HarmonyModuleSnapshot snap = Volatile.Read(ref _snapshot);
            if (snap != null) {
                s.SnapshotGeneration = snap.Generation;
                s.StrongModuleCount = snap.UniqueStrongModules.Count;
                s.WeakModuleCount = snap.UniqueWeakModules.Count;
                s.UniqueModuleCount = s.StrongModuleCount + s.WeakModuleCount;
                s.DuplicateMvidCount = snap.DuplicateMvids.Count;
                s.UnloadingMvidCount = snap.UnloadingMvids.Count;
                s.DynamicMvidCount = snap.DynamicOrEmptyMvids.Count;
                s.UnsupportedMvidCount = s.DuplicateMvidCount + s.UnloadingMvidCount + s.DynamicMvidCount;
            }

            s.StrongHits = Interlocked.Read(ref _strongHits);
            s.WeakHits = Interlocked.Read(ref _weakHits);
            s.Hits = s.StrongHits + s.WeakHits;
            s.FbDisabled = Interlocked.Read(ref _fbDisabled);
            s.FbReentrancy = Interlocked.Read(ref _fbReentrancy);
            s.FbBadGuid = Interlocked.Read(ref _fbBadGuid);
            s.FbStaleOrNotReady = Interlocked.Read(ref _fbStaleOrNotReady);
            s.FbDuplicateMvid = Interlocked.Read(ref _fbDuplicateMvid);
            s.FbUnloadingObserved = Interlocked.Read(ref _fbUnloadingObserved);
            s.FbDynamicOrUnsupported = Interlocked.Read(ref _fbDynamicOrUnsupported);
            s.FbWeakTargetLost = Interlocked.Read(ref _fbWeakTargetLost);
            s.FbNotFound = Interlocked.Read(ref _fbNotFound);
            s.Fallbacks = s.FbDisabled + s.FbReentrancy + s.FbBadGuid + s.FbStaleOrNotReady +
                          s.FbDuplicateMvid + s.FbUnloadingObserved + s.FbDynamicOrUnsupported +
                          s.FbWeakTargetLost + s.FbNotFound;
            s.AlcSubNewCount = Interlocked.Read(ref _alcSubNewCount);
            s.AlcSubErrorCount = Interlocked.Read(ref _alcSubErrorCount);
            s.AlcUnloadingEvents = Interlocked.Read(ref _alcUnloadingEvents);
            s.RebuildCount = Interlocked.Read(ref _rebuildCount);
            s.BuildErrorCount = Interlocked.Read(ref _buildErrorCount);
            s.StaleAbortedBuildCount = Interlocked.Read(ref _staleAbortedBuildCount);
            s.LastBuildTicks = Volatile.Read(ref _lastBuildTicks);
            s.MaxBuildTicks = Interlocked.Read(ref _maxBuildTicks);
            s.TotalBuildTicks = Interlocked.Read(ref _totalBuildTicks);
            s.TotalMainThreadBuildTicks = Interlocked.Read(ref _totalMainThreadBuildTicks);
            s.TranspilerApplyCount = Interlocked.Read(ref _transpilerApplyCount);

            if (!configEnabled) {
                s.StatusTag = "Disabled(Config)";
            } else if (_disabled) {
                s.StatusTag = "Disabled(" + (_disabledReason ?? "Runtime") + ")";
            } else if (!_installed) {
                s.StatusTag = "NotInstalled";
            } else if (snap != null && snap.Generation == s.CurrentGeneration) {
                s.StatusTag = "Active(Cached)";
            } else {
                s.StatusTag = "Active(PendingRebuild)";
            }
            return s;
        }
    }

    public static class HarmonyModuleCacheBridge {
        internal static HarmonyModuleCacheEngine ActiveEngine;

        public static bool TryGetUniqueModule(string moduleGUID, out Module module) {
            module = null;
            HarmonyModuleCacheEngine engine = Volatile.Read(ref ActiveEngine);
            if (engine == null) return false;
            return engine.TryGetUniqueModule(moduleGUID, out module);
        }
    }

    internal static class HarmonyModuleCacheAdapter {
        private static readonly object LifecycleSync = new object();
        private static HarmonyModuleCacheEngine _engine;
        private static bool _inInitialInstall;
        private static string _initialMismatchReason;
        private static int _initialApplyCount;
        private static bool _installAttempted;
        private static Action<string> _infoLog = GodotInfoLog;
        private static Action<string> _warnLog = GodotWarnLog;

        private static void GodotInfoLog(string msg) {
            try { GD.Print(msg); } catch {}
        }

        private static void GodotWarnLog(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        private static void EmitInfo(string msg) {
            Action<string> fn = Volatile.Read(ref _infoLog);
            if (fn != null) {
                try { fn(msg); } catch {}
            }
        }

        private static void EmitWarn(string msg) {
            Action<string> fn = Volatile.Read(ref _warnLog);
            if (fn != null) {
                try { fn(msg); } catch {}
            }
        }

        public static void TryInstall(PatchRegistry registry) {
            TryInstall(registry, GodotInfoLog, GodotWarnLog);
        }

        internal static void TryInstall(PatchRegistry registry, Action<string> infoLog, Action<string> warnLog) {
            if (!CompatConfig.EnableHarmonyModuleCache || registry == null) return;

            string adapterKey = "HarmonyModuleCache:" + PatchRegistry.BuildModuleKey("0Harmony", typeof(AccessTools).Assembly);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            HarmonyModuleCacheEngine engine = new HarmonyModuleCacheEngine(
                GetCurrentDomainAssemblies,
                GetLoadContextSafe,
                IsSafeMenuOrNonCombatPoint,
                IsShutdownSafe
            );

            string lookupFailure;
            MethodInfo target = MethodLookup.ResolveNonGenericMethodExact(
                typeof(AccessTools),
                "GetMethodByModuleAndToken",
                BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly,
                true,
                typeof(MethodInfo),
                new Type[] { typeof(string), typeof(int) },
                out lookupFailure
            );

            if (target == null) {
                registry.Record(adapterKey, "AccessTools.GetMethodByModuleAndToken", HookInstallStatus.Unsupported, lookupFailure ?? "Method not found");
                return;
            }

            MethodInfo transpiler = typeof(HarmonyModuleCacheAdapter).GetMethod("GetMethodByModuleAndTokenTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
            if (transpiler == null) {
                registry.Record(adapterKey, "AccessTools.GetMethodByModuleAndToken", HookInstallStatus.Failed, "Transpiler method missing");
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                lock (LifecycleSync) {
                    _initialMismatchReason = null;
                    _initialApplyCount = 0;
                    _inInitialInstall = true;
                    _engine = engine;
                    Volatile.Write(ref HarmonyModuleCacheBridge.ActiveEngine, engine);
                }

                try {
                    if (!registry.TryTranspile(adapterKey, "AccessTools.GetMethodByModuleAndToken(string,int)", target, transpiler, applied)) {
                        engine.Disable("PatchFailed");
                        return AdapterInstallResult.Failed;
                    }
                    if (!string.IsNullOrEmpty(_initialMismatchReason) || _initialApplyCount != 1) {
                        string reason = string.IsNullOrEmpty(_initialMismatchReason)
                            ? "Transpiler did not apply cleanly (count=" + _initialApplyCount + ")"
                            : _initialMismatchReason;
                        engine.Disable("InitialMismatch:" + reason);
                        registry.Record(adapterKey, "AccessTools.GetMethodByModuleAndToken", HookInstallStatus.Unsupported, reason);
                        return AdapterInstallResult.Failed;
                    }
                    engine.MarkInstalled();
                    return AdapterInstallResult.Completed;
                } finally {
                    lock (LifecycleSync) {
                        _inInitialInstall = false;
                    }
                }
            });

            if (!ok) {
                Volatile.Write(ref HarmonyModuleCacheBridge.ActiveEngine, null);
                _engine = null;
                EmitWarn("[Sts2PerfCompatFix] Harmony module location cache skipped (" + (_initialMismatchReason ?? "rollback") + "); original path preserved.");
                return;
            }

            // Build initial snapshot during mod initialization before gameplay frames begin.
            bool built = engine.TryRebuildIfSafeAndNeeded(true, Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId);
            HarmonyModuleCacheStats st = engine.GetStats(true);
            EmitInfo(
                "[Sts2PerfCompatFix] Harmony module location cache installed (status=" + st.StatusTag +
                ", built=" + built +
                ", strongMods=" + st.StrongModuleCount +
                ", weakMods=" + st.WeakModuleCount +
                ", dup=" + st.DuplicateMvidCount +
                ", unld=" + st.UnloadingMvidCount +
                ", dyn=" + st.DynamicMvidCount +
                ", alcSub=" + st.AlcSubNewCount +
                ", buildMs=" + (st.LastBuildTicks * Diagnostics.TicksToMs).ToString("F2") + ")."
            );
        }

        public static void OnAssemblyLoadEvent() {
            HarmonyModuleCacheEngine engine = Volatile.Read(ref _engine);
            if (engine != null) {
                engine.NotifyAssemblyLoaded();
            }
        }

        public static void TryPumpSafeRebuild() {
            if (!CompatConfig.EnableHarmonyModuleCache) return;
            HarmonyModuleCacheEngine engine = Volatile.Read(ref _engine);
            if (engine == null || !engine.IsInstalled || engine.IsDisabled) return;
            engine.TryRebuildIfSafeAndNeeded(false, Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId);
        }

        public static void Shutdown(string reason) {
            HarmonyModuleCacheEngine engine = Volatile.Read(ref _engine);
            if (engine != null) {
                engine.Disable(string.IsNullOrEmpty(reason) ? "Shutdown" : "Shutdown:" + reason);
            }
        }

        public static HarmonyModuleCacheStats GetStatsSnapshot() {
            HarmonyModuleCacheEngine engine = Volatile.Read(ref _engine);
            if (engine == null) {
                HarmonyModuleCacheStats empty = new HarmonyModuleCacheStats();
                empty.StatusTag = CompatConfig.EnableHarmonyModuleCache ? "NotInstalled" : "Disabled(Config)";
                return empty;
            }
            return engine.GetStats(CompatConfig.EnableHarmonyModuleCache);
        }

        internal static void ResetForTest() {
            lock (LifecycleSync) {
                _inInitialInstall = false;
                _initialMismatchReason = null;
                _initialApplyCount = 0;
                _installAttempted = false;
                _engine = null;
                Volatile.Write(ref HarmonyModuleCacheBridge.ActiveEngine, null);
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
        }

        private static Assembly[] GetCurrentDomainAssemblies() {
            return AppDomain.CurrentDomain.GetAssemblies();
        }

        private static AssemblyLoadContext GetLoadContextSafe(Assembly asm) {
            if (asm == null) return null;
            return AssemblyLoadContext.GetLoadContext(asm);
        }

        private static bool IsSafeMenuOrNonCombatPoint() {
            try {
                if (Diagnostics.IsShuttingDown) return false;
                CombatManager cm = CombatManager.Instance;
                if (cm == null) return true;
                return !cm.IsInProgress && !cm.IsStarting;
            } catch {
                return false;
            }
        }

        private static bool IsShutdownSafe() {
            return Diagnostics.IsShuttingDown;
        }

        private static IEnumerable<CodeInstruction> GetMethodByModuleAndTokenTranspiler(
            IEnumerable<CodeInstruction> instructions,
            ILGenerator il
        ) {
            List<CodeInstruction> original = new List<CodeInstruction>(instructions);
            HarmonyModuleCacheEngine engine = Volatile.Read(ref _engine);
            if (engine != null && engine.IsDisabled) {
                return original;
            }

            MethodInfo mBridge = typeof(HarmonyModuleCacheBridge).GetMethod(
                "TryGetUniqueModule",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new Type[] { typeof(string), typeof(Module).MakeByRefType() },
                null
            );

            List<CodeInstruction> rewritten;
            string failReason;
            if (!TryRewriteModuleAndTokenInstructions(original, il, mBridge, out rewritten, out failReason)) {
                if (_inInitialInstall) {
                    _initialMismatchReason = failReason;
                } else {
                    if (engine != null) {
                        engine.Disable("RebuildMismatch:" + failReason);
                    }
                    EmitWarn("[Sts2PerfCompatFix] Harmony module cache deactivated due to subsequent IL mismatch: " + failReason);
                    Diagnostics.EnqueueNote("HARMONY_MODULE_CACHE_DEACTIVATED reason=" + failReason);
                }
                // Return original input completely untouched so other mods are never blocked.
                return original;
            }

            if (_inInitialInstall) {
                _initialApplyCount++;
            }
            if (engine != null) {
                engine.RecordTranspilerApplied();
            }
            return rewritten;
        }

        /// <summary>
        /// Validates the exact AccessTools.GetMethodByModuleAndToken module-scan IL structure
        /// without assuming compiler closure type names, producing a copy-on-write IL list that
        /// executes a lock-free unique-module lookup first and branches directly into the original
        /// Module.ResolveMethod(token) sequence on cache hit, falling back untouched on miss.
        /// </summary>
        internal static bool TryRewriteModuleAndTokenInstructions(
            IList<CodeInstruction> original,
            ILGenerator il,
            MethodInfo bridgeTryGetModule,
            out List<CodeInstruction> rewritten,
            out string failureReason
        ) {
            rewritten = null;
            failureReason = null;

            if (original == null || original.Count < 16) {
                failureReason = "InstructionCountTooSmall";
                return false;
            }
            if (il == null) {
                failureReason = "MissingILGenerator";
                return false;
            }
            if (bridgeTryGetModule == null) {
                failureReason = "MissingBridgeMethod";
                return false;
            }

            // 1. Locate exact single call to Parallel.ForEach<Assembly>(...)
            int parallelCallIdx = -1;
            int parallelCallCount = 0;
            for (int i = 0; i < original.Count; i++) {
                CodeInstruction ci = original[i];
                if (ci.opcode == OpCodes.Call) {
                    MethodInfo m = ci.operand as MethodInfo;
                    if (m != null &&
                        m.DeclaringType == typeof(System.Threading.Tasks.Parallel) &&
                        string.Equals(m.Name, "ForEach", StringComparison.Ordinal) &&
                        m.GetParameters().Length == 2) {
                        parallelCallIdx = i;
                        parallelCallCount++;
                    }
                }
            }
            if (parallelCallCount != 1 || parallelCallIdx < 4 || parallelCallIdx + 8 >= original.Count) {
                failureReason = "ParallelForEachCount=" + parallelCallCount;
                return false;
            }
            if (original[parallelCallIdx + 1].opcode != OpCodes.Pop) {
                failureReason = "ExpectedPopAfterParallel";
                return false;
            }

            // 2. Locate closure construction prologue: newobj <closure> followed by stloc
            int closureNewIdx = -1;
            object closureLocalKey = null;
            for (int i = parallelCallIdx - 1; i >= 0; i--) {
                CodeInstruction ci = original[i];
                if (ci.opcode == OpCodes.Newobj) {
                    ConstructorInfo ctor = ci.operand as ConstructorInfo;
                    if (ctor != null &&
                        ctor.DeclaringType != null &&
                        ctor.GetParameters().Length == 0 &&
                        ctor.DeclaringType.DeclaringType == typeof(AccessTools)) {
                        if (i + 1 < parallelCallIdx && TryGetStlocKey(original[i + 1], out closureLocalKey)) {
                            closureNewIdx = i;
                            break;
                        }
                    }
                }
            }
            if (closureNewIdx < 0 || closureLocalKey == null) {
                failureReason = "ClosurePrologueNotFound";
                return false;
            }

            // 3. Verify expected scan calls appear inside [closureNewIdx, parallelCallIdx]:
            //    AppDomain.get_CurrentDomain, AppDomain.GetAssemblies, new Guid(string)
            bool sawGetAssemblies = false;
            bool sawGuidCtor = false;
            for (int i = closureNewIdx; i < parallelCallIdx; i++) {
                CodeInstruction ci = original[i];
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && ci.operand is MethodInfo) {
                    MethodInfo mi = (MethodInfo)ci.operand;
                    if (mi.DeclaringType == typeof(AppDomain) && string.Equals(mi.Name, "GetAssemblies", StringComparison.Ordinal)) {
                        sawGetAssemblies = true;
                    }
                } else if (ci.opcode == OpCodes.Newobj && ci.operand is ConstructorInfo) {
                    ConstructorInfo ciCtor = (ConstructorInfo)ci.operand;
                    ParameterInfo[] ps = ciCtor.GetParameters();
                    if (ciCtor.DeclaringType == typeof(Guid) && ps.Length == 1 && ps[0].ParameterType == typeof(string)) {
                        sawGuidCtor = true;
                    }
                }
            }
            if (!sawGetAssemblies || !sawGuidCtor) {
                failureReason = "MissingExpectedScanCalls(asm=" + sawGetAssemblies + ",guid=" + sawGuidCtor + ")";
                return false;
            }

            // 4. Verify post-Parallel check & ResolveMethod(token) sequence immediately after Pop:
            //    ldloc(closure), ldfld(Module), ldnull, Module.op_Equality, brtrue, ldloc(closure), ldfld(Module), ldarg.1, ResolveMethod(int32), castclass MethodInfo, ret
            int p = parallelCallIdx + 2;
            object chkLocal;
            FieldInfo moduleField = null;
            if (!TryMatchClosureFieldLoad(original, p, closureLocalKey, out chkLocal, out moduleField)) {
                failureReason = "PostParallelNullCheckLoadMismatch";
                return false;
            }
            if (original[p + 2].opcode != OpCodes.Ldnull || !IsModuleEqualityCall(original[p + 3]) || !IsBrtrueOpcode(original[p + 4].opcode)) {
                failureReason = "PostParallelNullBranchMismatch";
                return false;
            }

            int resolveModLoadIdx = p + 5;
            object resLocal;
            FieldInfo resField;
            if (!TryMatchClosureFieldLoad(original, resolveModLoadIdx, closureLocalKey, out resLocal, out resField) || resField != moduleField) {
                failureReason = "ResolveModuleLoadMismatch";
                return false;
            }

            int resolveTokenArgIdx = resolveModLoadIdx + 2;
            if (resolveTokenArgIdx + 3 >= original.Count) {
                failureReason = "ResolveSequenceTruncated";
                return false;
            }
            if (!IsLdarg1(original[resolveTokenArgIdx])) {
                failureReason = "ExpectedLdarg1BeforeResolveMethod";
                return false;
            }
            MethodInfo resolveMethodMi = original[resolveTokenArgIdx + 1].operand as MethodInfo;
            if ((original[resolveTokenArgIdx + 1].opcode != OpCodes.Callvirt && original[resolveTokenArgIdx + 1].opcode != OpCodes.Call) ||
                resolveMethodMi == null ||
                resolveMethodMi.DeclaringType != typeof(Module) ||
                !string.Equals(resolveMethodMi.Name, "ResolveMethod", StringComparison.Ordinal)) {
                failureReason = "ExpectedModuleResolveMethod";
                return false;
            }
            ParameterInfo[] rmParams = resolveMethodMi.GetParameters();
            if (rmParams.Length != 1 || rmParams[0].ParameterType != typeof(int)) {
                failureReason = "UnexpectedResolveMethodParams";
                return false;
            }
            if (original[resolveTokenArgIdx + 2].opcode != OpCodes.Castclass ||
                !object.Equals(original[resolveTokenArgIdx + 2].operand, typeof(MethodInfo)) ||
                original[resolveTokenArgIdx + 3].opcode != OpCodes.Ret) {
                failureReason = "ExpectedCastAndRetAfterResolveMethod";
                return false;
            }

            // 5. Ensure no exception handler blocks or unexpected interior branch labels intersect the bypassed span.
            for (int i = closureNewIdx; i <= resolveTokenArgIdx + 3; i++) {
                if (original[i].blocks != null && original[i].blocks.Count > 0) {
                    failureReason = "ExceptionBlockInsideScanRegion";
                    return false;
                }
                if (i > closureNewIdx && original[i].labels != null && original[i].labels.Count > 0) {
                    failureReason = "InteriorLabelAtOffset=" + i;
                    return false;
                }
            }

            // 6. Build pure copy-on-write rewritten list. Original list is never mutated.
            LocalBuilder fastModLocal = il.DeclareLocal(typeof(Module));
            System.Reflection.Emit.Label origLookupLabel = il.DefineLabel();
            System.Reflection.Emit.Label origResolveTokenLabel = il.DefineLabel();

            List<CodeInstruction> outList = new List<CodeInstruction>(original.Count + 8);
            for (int i = 0; i < closureNewIdx; i++) {
                outList.Add(CloneInstruction(original[i]));
            }

            // Entry point for lookup fast path inherits any labels originally placed at closureNewIdx.
            CodeInstruction firstFast = new CodeInstruction(OpCodes.Ldarg_0, null);
            if (original[closureNewIdx].labels != null && original[closureNewIdx].labels.Count > 0) {
                firstFast.labels.AddRange(original[closureNewIdx].labels);
            }
            outList.Add(firstFast);
            outList.Add(new CodeInstruction(OpCodes.Ldloca_S, fastModLocal));
            outList.Add(new CodeInstruction(OpCodes.Call, bridgeTryGetModule));
            outList.Add(new CodeInstruction(OpCodes.Brfalse, origLookupLabel));
            outList.Add(new CodeInstruction(OpCodes.Ldloc_S, fastModLocal));
            outList.Add(new CodeInstruction(OpCodes.Br, origResolveTokenLabel));

            // Original scan block [closureNewIdx .. resolveTokenArgIdx - 1]
            CodeInstruction scanHead = new CodeInstruction(original[closureNewIdx].opcode, original[closureNewIdx].operand);
            scanHead.labels.Add(origLookupLabel);
            outList.Add(scanHead);
            for (int i = closureNewIdx + 1; i < resolveTokenArgIdx; i++) {
                outList.Add(CloneInstruction(original[i]));
            }

            // Original Module.ResolveMethod(token) -> castclass MethodInfo -> ret
            CodeInstruction resolveHead = CloneInstruction(original[resolveTokenArgIdx]);
            resolveHead.labels.Add(origResolveTokenLabel);
            outList.Add(resolveHead);
            for (int i = resolveTokenArgIdx + 1; i < original.Count; i++) {
                outList.Add(CloneInstruction(original[i]));
            }

            rewritten = outList;
            return true;
        }

        private static CodeInstruction CloneInstruction(CodeInstruction src) {
            CodeInstruction copy = new CodeInstruction(src.opcode, src.operand);
            if (src.labels != null && src.labels.Count > 0) {
                copy.labels.AddRange(src.labels);
            }
            if (src.blocks != null && src.blocks.Count > 0) {
                copy.blocks.AddRange(src.blocks);
            }
            return copy;
        }

        private static bool TryGetStlocKey(CodeInstruction ci, out object key) {
            key = null;
            if (ci == null) return false;
            if (ci.opcode == OpCodes.Stloc_0) { key = 0; return true; }
            if (ci.opcode == OpCodes.Stloc_1) { key = 1; return true; }
            if (ci.opcode == OpCodes.Stloc_2) { key = 2; return true; }
            if (ci.opcode == OpCodes.Stloc_3) { key = 3; return true; }
            if ((ci.opcode == OpCodes.Stloc || ci.opcode == OpCodes.Stloc_S) && ci.operand != null) {
                key = NormalizeLocalOperand(ci.operand);
                return true;
            }
            return false;
        }

        private static bool TryGetLdlocKey(CodeInstruction ci, out object key) {
            key = null;
            if (ci == null) return false;
            if (ci.opcode == OpCodes.Ldloc_0) { key = 0; return true; }
            if (ci.opcode == OpCodes.Ldloc_1) { key = 1; return true; }
            if (ci.opcode == OpCodes.Ldloc_2) { key = 2; return true; }
            if (ci.opcode == OpCodes.Ldloc_3) { key = 3; return true; }
            if ((ci.opcode == OpCodes.Ldloc || ci.opcode == OpCodes.Ldloc_S) && ci.operand != null) {
                key = NormalizeLocalOperand(ci.operand);
                return true;
            }
            return false;
        }

        private static object NormalizeLocalOperand(object operand) {
            LocalBuilder lb = operand as LocalBuilder;
            if (lb != null) return lb.LocalIndex;
            return operand;
        }

        private static bool TryMatchClosureFieldLoad(
            IList<CodeInstruction> list,
            int idx,
            object expectedLocalKey,
            out object matchedLocalKey,
            out FieldInfo field
        ) {
            matchedLocalKey = null;
            field = null;
            if (idx + 1 >= list.Count) return false;
            if (!TryGetLdlocKey(list[idx], out matchedLocalKey)) return false;
            if (!object.Equals(matchedLocalKey, expectedLocalKey)) return false;
            if (list[idx + 1].opcode != OpCodes.Ldfld) return false;
            field = list[idx + 1].operand as FieldInfo;
            return field != null && field.FieldType == typeof(Module);
        }

        private static bool IsModuleEqualityCall(CodeInstruction ci) {
            if (ci == null || ci.opcode != OpCodes.Call) return false;
            MethodInfo mi = ci.operand as MethodInfo;
            return mi != null && mi.DeclaringType == typeof(Module) && string.Equals(mi.Name, "op_Equality", StringComparison.Ordinal);
        }

        private static bool IsBrtrueOpcode(OpCode op) {
            return op == OpCodes.Brtrue_S || op == OpCodes.Brtrue;
        }

        private static bool IsLdarg1(CodeInstruction ci) {
            if (ci == null) return false;
            if (ci.opcode == OpCodes.Ldarg_1) return true;
            if ((ci.opcode == OpCodes.Ldarg || ci.opcode == OpCodes.Ldarg_S) && ci.operand != null) {
                if (ci.operand is int && ((int)ci.operand) == 1) return true;
                if (ci.operand is byte && ((byte)ci.operand) == 1) return true;
                ParameterInfo pi = ci.operand as ParameterInfo;
                if (pi != null && pi.Position == 1) return true;
            }
            return false;
        }
    }
}
