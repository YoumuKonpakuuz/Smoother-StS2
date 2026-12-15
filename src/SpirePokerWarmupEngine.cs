using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Sts2PerfCompatFix {
    internal enum WarmAssetKind : byte {
        Texture2D = 0,
        Shader = 1
    }

    internal enum WarmThreadLoadStatus {
        InvalidResource = 0,
        InProgress = 1,
        Failed = 2,
        Loaded = 3
    }

    internal enum WarmItemState : byte {
        Pending = 0,
        Loading = 1,
        Done = 2,
        Skipped = 3
    }

    internal enum WarmRequestOwnership : byte {
        None = 0,
        OwnedInFlight = 1,
        Consuming = 2,
        Unconfirmed = 3,
        ConfirmedConsumed = 4
    }

    internal interface IWarmupHost {
        bool TryGetCacheEntry(string path, out object value);
        void RemoveCacheEntry(string path);
        bool FileExists(string path);
        WarmThreadLoadStatus GetThreadLoadStatus(string path);
        bool RequestThreadedLoad(string path);
        object LoadThreadedGet(string path);
        object InvokeNativeLoad(string path, WarmAssetKind kind);
        bool IsValidInstance(object obj);
        bool MatchesExpectedType(object obj, WarmAssetKind kind);
        long GetTimestamp();
    }

    internal sealed class SpirePokerWarmupEngine {
        private readonly string[] _paths;
        private readonly WarmItemState[] _states;
        private readonly WarmRequestOwnership[] _ownership;
        private readonly List<int> _inFlightIndices = new List<int>(4);
        private readonly List<int> _unconfirmedIndices = new List<int>(4);
        private readonly int _maxInFlight;

        private int _nextCursor;
        private bool _abortRequested;
        private bool _halted;

        public int TotalAssets { get { return _paths.Length; } }
        public int OwnedPendingCount { get { return _inFlightIndices.Count; } }
        public int UnconfirmedCount { get { return _unconfirmedIndices.Count; } }
        public bool AbortRequested { get { return _abortRequested; } }
        public bool IsHalted { get { return _halted; } }

        // N01: Completed is ONLY true when cleanly finished with zero abort, zero pending owned handles, and zero unconfirmed Get exceptions.
        public bool Completed {
            get {
                return _halted && !_abortRequested && _unconfirmedIndices.Count == 0 && _inFlightIndices.Count == 0;
            }
        }

        public bool IsAbortCleanlyDrained {
            get {
                return _halted && _abortRequested && _unconfirmedIndices.Count == 0 && _inFlightIndices.Count == 0;
            }
        }

        // Ownership can persist while the game is busy. Only actual loader
        // work on this frame should defer another preload queue.
        internal bool UsedLoaderThisFrame { get; private set; }
        public int RequestLoadedCount { get; private set; }
        public int AlreadyValidCacheCount { get; private set; }
        public int WarmCommittedCount { get; private set; }
        public int WarmFailedCount { get; private set; }
        public int ExistingInvalidCacheCount { get; private set; }
        public int SkippedMissingCount { get; private set; }
        public int MismatchLostCount { get; private set; }
        public int SkippedBusyCount { get; private set; }
        public int AbortedDrainedCount { get; private set; }

        public long TotalGetTicks { get; private set; }
        public long TotalNativeLoadTicks { get; private set; }
        public long MaxItemTicks { get; private set; }

        public string LastErrorMessage { get; private set; }

        public SpirePokerWarmupEngine(string[] assetPaths, int maxInFlight) {
            _paths = assetPaths ?? new string[0];
            _states = new WarmItemState[_paths.Length];
            _ownership = new WarmRequestOwnership[_paths.Length];
            _maxInFlight = maxInFlight > 0 ? maxInFlight : 2;
            if (_paths.Length == 0) {
                _halted = true;
            }
        }

        public WarmRequestOwnership GetItemOwnership(int index) {
            if (index < 0 || index >= _ownership.Length) return WarmRequestOwnership.None;
            return _ownership[index];
        }

        public static WarmAssetKind ClassifyKind(string path) {
            if (!string.IsNullOrEmpty(path) && path.EndsWith(".gdshader", StringComparison.OrdinalIgnoreCase)) {
                return WarmAssetKind.Shader;
            }
            return WarmAssetKind.Texture2D;
        }

        public void RequestAbort(string reason) {
            if (!_abortRequested) {
                _abortRequested = true;
                LastErrorMessage = reason;
            } else if (string.IsNullOrEmpty(LastErrorMessage) && !string.IsNullOrEmpty(reason)) {
                LastErrorMessage = reason;
            }
            if (_inFlightIndices.Count == 0) {
                _halted = true;
            }
        }

        /// <summary>
        /// Runs one frame step against <paramref name="host"/>.
        /// Returns true on the transition frame where the engine first halts (<see cref="IsHalted"/> becomes true).
        /// </summary>
        public bool StepFrame(IWarmupHost host, bool pauseNewWork) {
            UsedLoaderThisFrame = false;
            if (_halted || host == null) return false;

            bool haltedNow = false;
            try {
                // 1. Poll owned in-flight requests cleanly (finish at most ONE non-aborted Native.Load per frame;
                //    when aborting, non-blockingly drain all already-ready Loaded/Failed handles via single LoadThreadedGet).
                for (int i = 0; i < _inFlightIndices.Count; i++) {
                    int idx = _inFlightIndices[i];
                    if (_ownership[idx] != WarmRequestOwnership.OwnedInFlight) {
                        _inFlightIndices.RemoveAt(i);
                        i--;
                        continue;
                    }

                    string path = _paths[idx];
                    WarmThreadLoadStatus st = host.GetThreadLoadStatus(path);
                    if (st == WarmThreadLoadStatus.InProgress) {
                        continue;
                    }

                    if (st == WarmThreadLoadStatus.InvalidResource) {
                        // Never call LoadThreadedGet on InvalidResource
                        _ownership[idx] = WarmRequestOwnership.None;
                        _inFlightIndices.RemoveAt(i);
                        i--;
                        _states[idx] = WarmItemState.Skipped;
                        MismatchLostCount++;
                        continue;
                    }

                    if (st == WarmThreadLoadStatus.Failed) {
                        // Transition to Consuming BEFORE calling LoadThreadedGet; never drop ownership until Get returns cleanly (N01)
                        _ownership[idx] = WarmRequestOwnership.Consuming;
                        _inFlightIndices.RemoveAt(i);
                        i--;
                        _states[idx] = WarmItemState.Skipped;
                        WarmFailedCount++;

                        UsedLoaderThisFrame = true;
                        long g0 = host.GetTimestamp();
                        try {
                            host.LoadThreadedGet(path);
                            long gDt = SafeDelta(host.GetTimestamp(), g0);
                            TotalGetTicks += gDt;
                            _ownership[idx] = WarmRequestOwnership.ConfirmedConsumed;
                        } catch (Exception exGetFail) {
                            _ownership[idx] = WarmRequestOwnership.Unconfirmed;
                            _unconfirmedIndices.Add(idx);
                            RequestAbort("LoadThreadedGet(Failed) threw for " + path + ": " + exGetFail.GetType().Name + ": " + exGetFail.Message);
                        }
                        continue;
                    }

                    // st == Loaded
                    if (pauseNewWork && !_abortRequested) {
                        continue;
                    }

                    // Transition to Consuming BEFORE calling LoadThreadedGet (N01)
                    _ownership[idx] = WarmRequestOwnership.Consuming;
                    _inFlightIndices.RemoveAt(i);
                    i--;

                    object loaded;
                    UsedLoaderThisFrame = true;
                    long tGetStart = host.GetTimestamp();
                    long tGet;
                    try {
                        loaded = host.LoadThreadedGet(path);
                        tGet = SafeDelta(host.GetTimestamp(), tGetStart);
                        TotalGetTicks += tGet;
                        if (tGet > MaxItemTicks) MaxItemTicks = tGet;
                        _ownership[idx] = WarmRequestOwnership.ConfirmedConsumed;
                    } catch (Exception exGetLoad) {
                        _ownership[idx] = WarmRequestOwnership.Unconfirmed;
                        _unconfirmedIndices.Add(idx);
                        _states[idx] = WarmItemState.Skipped;
                        WarmFailedCount++;
                        RequestAbort("LoadThreadedGet(Loaded) threw for " + path + ": " + exGetLoad.GetType().Name + ": " + exGetLoad.Message);
                        continue;
                    }

                    if (_abortRequested) {
                        _states[idx] = WarmItemState.Done;
                        AbortedDrainedCount++;
                        continue;
                    }

                    RequestLoadedCount++;
                    WarmAssetKind kind = ClassifyKind(path);
                    if (loaded == null || !host.IsValidInstance(loaded) || !host.MatchesExpectedType(loaded, kind)) {
                        _states[idx] = WarmItemState.Skipped;
                        WarmFailedCount++;
                        continue;
                    }

                    object existing;
                    if (host.TryGetCacheEntry(path, out existing)) {
                        if (existing != null && host.IsValidInstance(existing) && host.MatchesExpectedType(existing, kind)) {
                            _states[idx] = WarmItemState.Done;
                            AlreadyValidCacheCount++;
                        } else {
                            // Preserve third-party null/disposed/wrong-type entry untouched
                            _states[idx] = WarmItemState.Skipped;
                            ExistingInvalidCacheCount++;
                        }
                        break;
                    }

                    long tNatStart = host.GetTimestamp();
                    object nativeRes = host.InvokeNativeLoad(path, kind);
                    long tNat = SafeDelta(host.GetTimestamp(), tNatStart);
                    TotalNativeLoadTicks += tNat;
                    long combined = tGet + tNat;
                    if (combined > MaxItemTicks) MaxItemTicks = combined;

                    object afterCacheVal;
                    bool nowInCache = host.TryGetCacheEntry(path, out afterCacheVal);
                    bool nativeValid = nativeRes != null && host.IsValidInstance(nativeRes) && host.MatchesExpectedType(nativeRes, kind);
                    bool cacheValid = nowInCache && afterCacheVal != null && host.IsValidInstance(afterCacheVal) && host.MatchesExpectedType(afterCacheVal, kind);

                    if (nativeValid && cacheValid) {
                        _states[idx] = WarmItemState.Done;
                        WarmCommittedCount++;
                    } else {
                        if (nowInCache && (afterCacheVal == null || !host.IsValidInstance(afterCacheVal) || !host.MatchesExpectedType(afterCacheVal, kind))) {
                            host.RemoveCacheEntry(path);
                        }
                        _states[idx] = WarmItemState.Skipped;
                        WarmFailedCount++;
                    }
                    break;
                }

                // 2. Dispatch new threaded requests only when safe, active, and non-aborted
                while (!_abortRequested && !pauseNewWork && _inFlightIndices.Count < _maxInFlight && _nextCursor < _paths.Length) {
                    int idx = _nextCursor++;
                    if (_states[idx] != WarmItemState.Pending) continue;

                    string path = _paths[idx];
                    WarmAssetKind kind = ClassifyKind(path);

                    object existing;
                    if (host.TryGetCacheEntry(path, out existing)) {
                        if (existing != null && host.IsValidInstance(existing) && host.MatchesExpectedType(existing, kind)) {
                            _states[idx] = WarmItemState.Done;
                            AlreadyValidCacheCount++;
                        } else {
                            _states[idx] = WarmItemState.Skipped;
                            ExistingInvalidCacheCount++;
                        }
                        continue;
                    }

                    if (!host.FileExists(path)) {
                        _states[idx] = WarmItemState.Skipped;
                        SkippedMissingCount++;
                        continue;
                    }

                    WarmThreadLoadStatus preStatus = host.GetThreadLoadStatus(path);
                    if (preStatus != WarmThreadLoadStatus.InvalidResource) {
                        _states[idx] = WarmItemState.Skipped;
                        SkippedBusyCount++;
                        continue;
                    }

                    UsedLoaderThisFrame = true;
                    if (host.RequestThreadedLoad(path)) {
                        _states[idx] = WarmItemState.Loading;
                        _ownership[idx] = WarmRequestOwnership.OwnedInFlight;
                        _inFlightIndices.Add(idx);
                    } else {
                        _states[idx] = WarmItemState.Skipped;
                        WarmFailedCount++;
                    }
                }

                if ((_abortRequested || _nextCursor >= _paths.Length) && _inFlightIndices.Count == 0) {
                    _halted = true;
                    haltedNow = true;
                }
            } catch (Exception ex) {
                RequestAbort(ex.GetType().Name + ": " + ex.Message);
                if (_inFlightIndices.Count == 0 && !_halted) {
                    _halted = true;
                    haltedNow = true;
                }
            }

            return haltedNow;
        }

        private static long SafeDelta(long end, long start) {
            long d = end - start;
            return d > 0L ? d : 0L;
        }
    }
}
