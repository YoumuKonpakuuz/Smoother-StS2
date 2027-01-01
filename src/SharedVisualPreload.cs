using System;
using System.Collections.Generic;
using System.Diagnostics;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Cards;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    internal enum SharedPreloadStatus {
        InvalidResource = 0,
        InProgress = 1,
        Failed = 2,
        Loaded = 3
    }

    internal enum PreloadRetentionScope : byte {
        Combat = 0,
        RunExternalPortrait = 1
    }

    internal interface ISharedPreloadHost {
        bool FileExists(string path);
        bool HasCached(string path);
        SharedPreloadStatus GetThreadLoadStatus(string path);
        bool RequestThreadedLoad(string path);
        object LoadThreadedGet(string path);
        bool IsValidInstance(object obj);
        bool IsExpectedVisualResource(object obj);
        int TrialTextureKiB(string path,object obj);
        long EstimateResourceBytes(object obj);
        long GetTimestamp();
    }

    internal struct SharedPreloadSnapshot {
        public int Generation;
        public long EnqueuedCount;
        public long DedupSkippedCount;
        public long AlreadyCachedCount;
        public long SkippedMissingCount;
        public long SkippedBusyCount;
        public long RequestStartedCount;
        public long ClaimedCount;
        public long DrainedCount;
        public long FailedCount;
        public long UnexpectedTypeCount;
        public long UnconfirmedCount;
        public long EvictedCount;
        public long StaleDroppedCount;
        public long QueueDroppedCount;
        public long HistoryDroppedCount;
        public long ConsumeMatchedHeldCount;
        public long ConsumeHeldMismatchCount;
        public long ConsumeMatchedCacheCount;
        public long ConsumeUnmatchedCount;
        public long BudgetOverrunCount;
        public double MaxPumpDurationMs;
        public int QueuedCount;
        public int InFlightCount;
        public int ReadyToClaimCount;
        public int DrainingCount;
        public int RetainedCount;
        public long RetainedBytes;
        public int PeakQueuedCount;
        public int PeakInFlightCount;
        public int PeakReadyCount;
        public int PeakDrainingCount;
        public int PeakRetainedCount;
        public long PeakRetainedBytes;
        public int UnsettledOnShutdownCount;
        public long ClaimTotalTicks;
        public int LiveUnconfirmedCount;
        public bool HaltedByUnconfirmed;
        public string HaltReason;
        public long OversizedSkippedCount;
    }

    internal struct RunPortraitWarmupSnapshot {
        public int RunGeneration;
        public long EnqueuedCount;
        public long DeckEnqueuedCount;
        public long PoolEnqueuedCount;
        public long DedupSkippedCount;
        public long AlreadyCachedCount;
        public long RequestStartedCount;
        public long ClaimedCount;
        public long EvictedCount;
        public long FailedCount;
        public long OversizedSkippedCount;
        public int QueuedCount;
        public int InFlightCount;
        public int ReadyToClaimCount;
        public int DrainingCount;
        public int RetainedCount;
        public long RetainedBytes;
        public int PeakRetainedCount;
        public long PeakRetainedBytes;
        public double MaxPumpDurationMs;
        public long ClaimTotalTicks;
        public bool HaltedByUnconfirmed;
        public string HaltReason;
    }

    internal sealed class SharedVisualPreloadCoordinator {
        private struct PendingEntry {
            public string Path;
            public int Generation;
            public PreloadRetentionScope Scope;
        }

        private struct QueuedMeta {
            public PreloadRetentionScope Scope;
            public int Generation;
        }

        private struct RetainedEntry {
            public string Path;
            public object Resource;
            public int Generation;
            public long EstimatedBytes;
        }

        private readonly ISharedPreloadHost _host;
        private readonly int _maxInFlight;
        private readonly int _maxOutstanding;
        private readonly int _maxQueue;
        private readonly int _maxSeenHistory;
        private readonly int _maxRetained;
        private readonly long _maxRetainedBytes;
        private readonly int _maxClaimPerFrame;
        private readonly int _maxChecksPerFrame;
        private readonly double _maxPumpBudgetMs;
        private readonly double _ticksToMs;

        private int _maxRunQueue = 512;
        private int _maxRunSeenHistory = 1024;
        private int _maxRunRetained = 128;
        private long _maxRunRetainedBytes = 192L * 1024L * 1024L;
        private int _maxRunClaimPerFrame = 1;

        private readonly Queue<PendingEntry> _pendingQueue = new Queue<PendingEntry>(64);
        private readonly Queue<PendingEntry> _backgroundQueue = new Queue<PendingEntry>(128);
        private readonly Dictionary<string, QueuedMeta> _queuedPaths = new Dictionary<string, QueuedMeta>(128, StringComparer.Ordinal);
        private readonly HashSet<string> _seenGenerationPaths = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _seenRunGenerationPaths = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, QueuedMeta> _ownedInFlight = new Dictionary<string, QueuedMeta>(16, StringComparer.Ordinal);
        private readonly Queue<PendingEntry> _readyCombatToClaim = new Queue<PendingEntry>(16);
        private readonly Queue<PendingEntry> _readyRunToClaim = new Queue<PendingEntry>(16);
        private readonly Dictionary<string, SharedPreloadStatus> _drainingRequests = new Dictionary<string, SharedPreloadStatus>(16, StringComparer.Ordinal);

        private readonly List<RetainedEntry> _retainedList = new List<RetainedEntry>(64);
        private readonly Dictionary<string, int> _retainedGeneration = new Dictionary<string, int>(64, StringComparer.Ordinal);
        private readonly List<RetainedEntry> _runRetainedList = new List<RetainedEntry>(128);
        private readonly Dictionary<string, int> _runRetainedGeneration = new Dictionary<string, int>(128, StringComparer.Ordinal);

        private readonly Dictionary<string, string> _unconfirmedPaths = new Dictionary<string, string>(16, StringComparer.Ordinal);
        private readonly List<string> _scratchKeys = new List<string>(32);

        private const int MaxUnconfirmedTracked = 64;
        private int _currentGeneration = 1;
        private int _runGeneration = 1;
        private long _retainedBytes;
        private long _runRetainedBytes;

        private long _enqueuedCount;
        private long _dedupSkippedCount;
        private long _alreadyCachedCount;
        private long _skippedMissingCount;
        private long _skippedBusyCount;
        private long _requestStartedCount;
        private long _claimedCount;
        private long _drainedCount;
        private long _failedCount;
        private long _unexpectedTypeCount;
        private long _unconfirmedCount;
        private long _evictedCount;
        private long _staleDroppedCount;
        private long _queueDroppedCount;
        private long _historyDroppedCount;
        private long _consumeMatchedHeldCount;
        private long _consumeHeldMismatchCount;
        private long _consumeMatchedCacheCount;
        private long _consumeUnmatchedCount;
        private long _budgetOverrunCount;
        private long _oversizedSkippedCount;

        private long _runEnqueuedCount;
        private long _runDeckEnqueuedCount;
        private long _runPoolEnqueuedCount;
        private long _runDedupSkippedCount;
        private long _runAlreadyCachedCount;
        private long _runRequestStartedCount;
        private long _runClaimedCount;
        private long _runEvictedCount;
        private long _runFailedCount;
        private long _runOversizedSkippedCount;
        private long _runClaimTotalTicks;

        private bool _haltedByUnconfirmed;
        private string _haltReason;
        private double _maxPumpDurationMs;
        private int _peakQueuedCount;
        private int _peakInFlightCount;
        private int _peakReadyCount;
        private int _peakDrainingCount;
        private int _peakRetainedCount;
        private long _peakRetainedBytes;
        private int _peakRunRetainedCount;
        private long _peakRunRetainedBytes;
        private int _unsettledOnShutdownCount;
        private long _claimTotalTicks;

        public SharedVisualPreloadCoordinator(
            ISharedPreloadHost host,
            int maxInFlight,
            int maxQueue,
            int maxRetained,
            int maxClaimPerFrame,
            double maxPumpBudgetMs,
            double ticksToMs
        ) : this(
            host,
            maxInFlight,
            maxInFlight > 0 ? maxInFlight * 2 : 6,
            maxQueue,
            maxQueue > 0 ? maxQueue * 2 : 256,
            maxRetained,
            64L * 1024L * 1024L,
            maxClaimPerFrame,
            16,
            maxPumpBudgetMs,
            ticksToMs
        ) {
        }

        public SharedVisualPreloadCoordinator(
            ISharedPreloadHost host,
            int maxInFlight,
            int maxOutstanding,
            int maxQueue,
            int maxSeenHistory,
            int maxRetained,
            long maxRetainedBytes,
            int maxClaimPerFrame,
            int maxChecksPerFrame,
            double maxPumpBudgetMs,
            double ticksToMs
        ) {
            if (host == null) throw new ArgumentNullException("host");
            _host = host;
            _maxInFlight = maxInFlight > 0 ? maxInFlight : 3;
            _maxOutstanding = maxOutstanding >= _maxInFlight ? maxOutstanding : (_maxInFlight * 2);
            _maxQueue = maxQueue > 0 ? maxQueue : 128;
            _maxSeenHistory = maxSeenHistory >= _maxQueue ? maxSeenHistory : (_maxQueue * 2);
            _maxRetained = maxRetained > 0 ? maxRetained : 64;
            _maxRetainedBytes = maxRetainedBytes > 0L ? maxRetainedBytes : (64L * 1024L * 1024L);
            _maxClaimPerFrame = maxClaimPerFrame > 0 ? maxClaimPerFrame : 2;
            _maxChecksPerFrame = maxChecksPerFrame > 0 ? maxChecksPerFrame : 16;
            _maxPumpBudgetMs = maxPumpBudgetMs > 0.0 ? maxPumpBudgetMs : 2.0;
            _ticksToMs = ticksToMs > 0.0 ? ticksToMs : (1000.0 / Stopwatch.Frequency);
        }

        public void ConfigureRunScope(int maxRunRetained, long maxRunRetainedBytes, int maxRunQueue, int maxRunSeenHistory, int maxRunClaimPerFrame) {
            _maxRunRetained = maxRunRetained > 0 ? maxRunRetained : 128;
            _maxRunRetainedBytes = maxRunRetainedBytes > 0L ? maxRunRetainedBytes : (192L * 1024L * 1024L);
            _maxRunQueue = maxRunQueue > 0 ? maxRunQueue : 512;
            _maxRunSeenHistory = maxRunSeenHistory >= _maxRunQueue ? maxRunSeenHistory : (_maxRunQueue * 2);
            _maxRunClaimPerFrame = maxRunClaimPerFrame > 0 ? maxRunClaimPerFrame : 1;
        }

        public int CurrentGeneration {
            get { return _currentGeneration; }
        }

        public int CurrentRunGeneration {
            get { return _runGeneration; }
        }

        // Holding an already-loaded resource does not require polling. Disabled scopes
        // still release references via HasScopePendingCleanupWork before this check.
        internal bool NeedsPump {
            get {
                return _pendingQueue.Count != 0 || _backgroundQueue.Count != 0 ||
                    _ownedInFlight.Count != 0 || _drainingRequests.Count != 0 ||
                    _readyCombatToClaim.Count != 0 || _readyRunToClaim.Count != 0;
            }
        }

        public bool HasPendingCleanupWork {
            get {
                return HasScopePendingCleanupWork(PreloadRetentionScope.Combat)
                    || HasScopePendingCleanupWork(PreloadRetentionScope.RunExternalPortrait)
                    || _drainingRequests.Count > 0;
            }
        }

        public bool HasScopePendingCleanupWork(PreloadRetentionScope scope) {
            if (scope == PreloadRetentionScope.Combat) {
                if (_pendingQueue.Count > 0 && HasQueueEntriesForScope(_pendingQueue, scope)) return true;
                if (_readyCombatToClaim.Count > 0 || _retainedList.Count > 0) return true;
            } else {
                if (_backgroundQueue.Count > 0 && HasQueueEntriesForScope(_backgroundQueue, scope)) return true;
                if (_pendingQueue.Count > 0 && HasQueueEntriesForScope(_pendingQueue, scope)) return true;
                if (_readyRunToClaim.Count > 0 || _runRetainedList.Count > 0) return true;
            }
            foreach (KeyValuePair<string, QueuedMeta> kv in _ownedInFlight) {
                if (kv.Value.Scope == scope) return true;
            }
            return false;
        }

        public bool HasActiveRunWarmupWork {
            get {
                if (_backgroundQueue.Count > 0 || _readyRunToClaim.Count > 0) return true;
                if (HasQueueEntriesForScope(_pendingQueue, PreloadRetentionScope.RunExternalPortrait)) return true;
                foreach (KeyValuePair<string, QueuedMeta> kv in _ownedInFlight) {
                    if (kv.Value.Scope == PreloadRetentionScope.RunExternalPortrait) return true;
                }
                return _drainingRequests.Count > 0;
            }
        }

        private static bool HasQueueEntriesForScope(Queue<PendingEntry> q, PreloadRetentionScope scope) {
            foreach (PendingEntry e in q) {
                if (e.Scope == scope) return true;
            }
            return false;
        }

        private int GetActiveGeneration(PreloadRetentionScope scope) {
            return scope == PreloadRetentionScope.Combat ? _currentGeneration : _runGeneration;
        }

        internal bool IsScheduled(string path) {
            return IsPathActiveInOtherScopeOrCurrent(path) || _drainingRequests.ContainsKey(path) ||
                _unconfirmedPaths.ContainsKey(path);
        }

        private bool IsPathActiveInOtherScopeOrCurrent(string path) {
            int retGen;
            if (_retainedGeneration.TryGetValue(path, out retGen) && retGen == _currentGeneration) {
                return true;
            }
            if (_runRetainedGeneration.TryGetValue(path, out retGen) && retGen == _runGeneration) {
                return true;
            }
            QueuedMeta qMeta;
            if (_queuedPaths.TryGetValue(path, out qMeta) && qMeta.Generation == GetActiveGeneration(qMeta.Scope)) {
                return true;
            }
            QueuedMeta inFlightMeta;
            if (_ownedInFlight.TryGetValue(path, out inFlightMeta) && inFlightMeta.Generation == GetActiveGeneration(inFlightMeta.Scope)) {
                return true;
            }
            return false;
        }

        // Surplus slots are used only during the first combat setup.
        // New card requests keep priority under queue and retention pressure.
        private Dictionary<string,int> _spare;
        private bool _spareClosed;
        internal bool EnqueueSpare(string path,int kib) {
            if (_spareClosed || !CacheDiscovery.ImpactSize(kib) || string.IsNullOrEmpty(path) || (_spare!=null &&
                (_spare.Count>=CacheDiscovery.MaxImpact || _spare.ContainsKey(path))) ||
                _pendingQueue.Count+CacheDiscovery.MaxImpact>=_maxQueue ||
                _seenGenerationPaths.Count+CacheDiscovery.MaxImpact>=_maxSeenHistory ||
                !EnqueueCandidate(path,PreloadRetentionScope.Combat,false))return false;
            if(_spare==null)_spare=new Dictionary<string,int>(StringComparer.Ordinal);
            _spare.Add(path,kib);
            return true;
        }
        internal void CloseSpareWindow() { _spareClosed=true; }

        public bool EnqueueCandidate(string path) {
            return EnqueueCandidate(path, PreloadRetentionScope.Combat, true);
        }

        public bool EnqueueCandidate(string path, PreloadRetentionScope scope, bool highPriority) {
            if (string.IsNullOrEmpty(path)) return false;
            if (_haltedByUnconfirmed) return false;
            if (_unconfirmedPaths.ContainsKey(path)) {
                _skippedBusyCount++;
                return false;
            }

            if (scope == PreloadRetentionScope.Combat) {
                // A normal card request can arrive after an optional one was
                // queued. Keep the one ticket and remove its setup-only expiry.
                if (_spare!=null)_spare.Remove(path);
                if (_seenGenerationPaths.Contains(path) || IsPathActiveInOtherScopeOrCurrent(path)) {
                    _dedupSkippedCount++;
                    return false;
                }
                // Enforce capacity limits BEFORE mutating _seenGenerationPaths so dropped paths are not poisoned for the generation.
                if (_pendingQueue.Count >= _maxQueue) {
                    _queueDroppedCount++;
                    return false;
                }
                if (_seenGenerationPaths.Count >= _maxSeenHistory) {
                    _historyDroppedCount++;
                    return false;
                }
                _seenGenerationPaths.Add(path);
                _queuedPaths[path] = new QueuedMeta { Scope = scope, Generation = _currentGeneration };
                _pendingQueue.Enqueue(new PendingEntry {
                    Path = path,
                    Generation = _currentGeneration,
                    Scope = scope
                });
                _enqueuedCount++;
                UpdatePeaks();
                return true;
            }

            // RunExternalPortrait scope: shares global dedup & request budget with Combat while maintaining separate run retention.
            if (_seenRunGenerationPaths.Contains(path) || IsPathActiveInOtherScopeOrCurrent(path)) {
                _runDedupSkippedCount++;
                return false;
            }

            int runQueued = CountQueuedForScope(PreloadRetentionScope.RunExternalPortrait);
            if (runQueued >= _maxRunQueue) {
                _queueDroppedCount++;
                return false;
            }
            if (highPriority && _pendingQueue.Count >= _maxQueue) {
                // Keep priority queue bounded, fall back to background lane if priority lane is full.
                highPriority = false;
            }
            if (_seenRunGenerationPaths.Count >= _maxRunSeenHistory) {
                _historyDroppedCount++;
                return false;
            }

            _seenRunGenerationPaths.Add(path);
            _queuedPaths[path] = new QueuedMeta { Scope = scope, Generation = _runGeneration };
            PendingEntry entry = new PendingEntry {
                Path = path,
                Generation = _runGeneration,
                Scope = scope
            };
            if (highPriority) {
                _pendingQueue.Enqueue(entry);
                _runDeckEnqueuedCount++;
            } else {
                _backgroundQueue.Enqueue(entry);
                _runPoolEnqueuedCount++;
            }
            _runEnqueuedCount++;
            UpdatePeaks();
            return true;
        }

        private int CountQueuedForScope(PreloadRetentionScope scope) {
            int count = 0;
            foreach (KeyValuePair<string, QueuedMeta> kv in _queuedPaths) {
                if (kv.Value.Scope == scope && kv.Value.Generation == GetActiveGeneration(scope)) {
                    count++;
                }
            }
            return count;
        }

        public void InvalidateGeneration(string reason) {
            InvalidateScope(PreloadRetentionScope.Combat, reason);
        }

        public void InvalidateRunGeneration(string reason) {
            InvalidateScope(PreloadRetentionScope.RunExternalPortrait, reason);
        }

        public void InvalidateAll(string reason) {
            InvalidateScope(PreloadRetentionScope.Combat, reason);
            InvalidateScope(PreloadRetentionScope.RunExternalPortrait, reason);
        }

        private void InvalidateScope(PreloadRetentionScope scope, string reason) {
            if (scope == PreloadRetentionScope.Combat) {
                _currentGeneration++;
                _spare=null;_spareClosed=false;
                DropQueueEntriesForScope(_pendingQueue, PreloadRetentionScope.Combat);
                _seenGenerationPaths.Clear();
            } else {
                _runGeneration++;
                DropQueueEntriesForScope(_pendingQueue, PreloadRetentionScope.RunExternalPortrait);
                DropQueueEntriesForScope(_backgroundQueue, PreloadRetentionScope.RunExternalPortrait);
                _seenRunGenerationPaths.Clear();
            }

            RemoveQueuedPathsForScope(scope);

            // Retain engine settlement responsibility for every submitted request belonging to this scope.
            if (_ownedInFlight.Count > 0) {
                _scratchKeys.Clear();
                foreach (KeyValuePair<string, QueuedMeta> kv in _ownedInFlight) {
                    if (kv.Value.Scope == scope) {
                        _scratchKeys.Add(kv.Key);
                    }
                }
                for (int i = 0; i < _scratchKeys.Count; i++) {
                    string k = _scratchKeys[i];
                    _ownedInFlight.Remove(k);
                    if (!_drainingRequests.ContainsKey(k)) {
                        _drainingRequests[k] = SharedPreloadStatus.InProgress;
                    }
                    _staleDroppedCount++;
                }
                _scratchKeys.Clear();
            }

            Queue<PendingEntry> readyQ = scope == PreloadRetentionScope.Combat ? _readyCombatToClaim : _readyRunToClaim;
            while (readyQ.Count > 0) {
                PendingEntry ready = readyQ.Dequeue();
                if (!_drainingRequests.ContainsKey(ready.Path)) {
                    _drainingRequests[ready.Path] = SharedPreloadStatus.Loaded;
                }
                _staleDroppedCount++;
            }

            if (scope == PreloadRetentionScope.Combat) {
                _retainedList.Clear();
                _retainedGeneration.Clear();
                _retainedBytes = 0L;
            } else {
                _runRetainedList.Clear();
                _runRetainedGeneration.Clear();
                _runRetainedBytes = 0L;
            }
            UpdatePeaks();
        }

        private void DropQueueEntriesForScope(Queue<PendingEntry> queue, PreloadRetentionScope scope) {
            int n = queue.Count;
            for (int i = 0; i < n; i++) {
                PendingEntry e = queue.Dequeue();
                if (e.Scope == scope) {
                    _staleDroppedCount++;
                } else {
                    queue.Enqueue(e);
                }
            }
        }

        private void RemoveQueuedPathsForScope(PreloadRetentionScope scope) {
            if (_queuedPaths.Count == 0) return;
            _scratchKeys.Clear();
            foreach (KeyValuePair<string, QueuedMeta> kv in _queuedPaths) {
                if (kv.Value.Scope == scope) {
                    _scratchKeys.Add(kv.Key);
                }
            }
            for (int i = 0; i < _scratchKeys.Count; i++) {
                _queuedPaths.Remove(_scratchKeys[i]);
            }
            _scratchKeys.Clear();
        }

        public int ShutdownNonBlocking() {
            InvalidateAll("Shutdown");
            if (_drainingRequests.Count > 0) {
                long start = _host.GetTimestamp();
                int workOps = 0;
                DrainStaleBounded(start, ref workOps, false);
            }
            _unsettledOnShutdownCount = _ownedInFlight.Count + _readyCombatToClaim.Count + _readyRunToClaim.Count + _drainingRequests.Count + _unconfirmedPaths.Count;
            UpdatePeaks();
            return _unsettledOnShutdownCount;
        }

        public int MarkProcessExitWithoutMainThreadDrain() {
            InvalidateAll("ProcessExit");
            _unsettledOnShutdownCount = _ownedInFlight.Count + _readyCombatToClaim.Count + _readyRunToClaim.Count + _drainingRequests.Count + _unconfirmedPaths.Count;
            UpdatePeaks();
            return _unsettledOnShutdownCount;
        }

        public void PumpFrame(bool yieldToPriorityWarmup) {
            PumpFrame(yieldToPriorityWarmup, true, true);
        }

        public void PumpFrame(bool yieldToPriorityWarmup, bool allowCombatScope, bool allowRunScope) {
            long frameStart = _host.GetTimestamp();
            int workOps = 0;

            PollOwnedInFlight(frameStart, ref workOps);
            DrainStaleBounded(frameStart, ref workOps, yieldToPriorityWarmup);
            if (!yieldToPriorityWarmup) {
                ClaimReadyBounded(frameStart, ref workOps, allowCombatScope, allowRunScope);
                if (!_haltedByUnconfirmed) {
                    SubmitPendingBounded(frameStart, ref workOps, allowCombatScope, allowRunScope);
                }
            }

            UpdatePeaks();
            double totalMs = (_host.GetTimestamp() - frameStart) * _ticksToMs;
            if (totalMs > _maxPumpDurationMs) {
                _maxPumpDurationMs = totalMs;
            }
            if (workOps > 0 && totalMs > _maxPumpBudgetMs) {
                _budgetOverrunCount++;
            }
        }

        public void DrainWhenDisabledBounded(bool yieldToPriorityWarmup) {
            DrainScopeWhenDisabledBounded(PreloadRetentionScope.Combat, yieldToPriorityWarmup);
        }

        public void DrainScopeWhenDisabledBounded(PreloadRetentionScope scope, bool yieldToPriorityWarmup) {
            if (HasScopePendingCleanupWork(scope)) {
                InvalidateScope(scope, "ConfigDisabled");
            }
            if (_drainingRequests.Count > 0) {
                long frameStart = _host.GetTimestamp();
                int workOps = 0;
                DrainStaleBounded(frameStart, ref workOps, yieldToPriorityWarmup);
                UpdatePeaks();
            }
        }

        public bool IsRetainedForCurrentGeneration(string path) {
            if (string.IsNullOrEmpty(path)) return false;
            int gen;
            if (_retainedGeneration.TryGetValue(path, out gen) && gen == _currentGeneration) {
                return true;
            }
            if (_runRetainedGeneration.TryGetValue(path, out gen) && gen == _runGeneration) {
                return true;
            }
            return false;
        }

        public bool IsRetainedInScope(string path, PreloadRetentionScope scope) {
            if (string.IsNullOrEmpty(path)) return false;
            int gen;
            if (scope == PreloadRetentionScope.Combat) {
                return _retainedGeneration.TryGetValue(path, out gen) && gen == _currentGeneration;
            }
            return _runRetainedGeneration.TryGetValue(path, out gen) && gen == _runGeneration;
        }

        public void RecordConsumeObservation(string path, bool preCallHasCached, bool loadSucceeded, bool validReuseCacheMode) {
            if (string.IsNullOrEmpty(path)) return;
            bool held = IsRetainedForCurrentGeneration(path);
            if (held) {
                if (loadSucceeded && validReuseCacheMode) {
                    _consumeMatchedHeldCount++;
                } else {
                    _consumeHeldMismatchCount++;
                }
            } else if (preCallHasCached && loadSucceeded && validReuseCacheMode) {
                _consumeMatchedCacheCount++;
            } else {
                _consumeUnmatchedCount++;
            }
        }

        public SharedPreloadSnapshot GetSnapshot() {
            SharedPreloadSnapshot snap = new SharedPreloadSnapshot();
            snap.Generation = _currentGeneration;
            snap.EnqueuedCount = _enqueuedCount;
            snap.DedupSkippedCount = _dedupSkippedCount;
            snap.AlreadyCachedCount = _alreadyCachedCount;
            snap.SkippedMissingCount = _skippedMissingCount;
            snap.SkippedBusyCount = _skippedBusyCount;
            snap.RequestStartedCount = _requestStartedCount;
            snap.ClaimedCount = _claimedCount;
            snap.DrainedCount = _drainedCount;
            snap.FailedCount = _failedCount;
            snap.UnexpectedTypeCount = _unexpectedTypeCount;
            snap.UnconfirmedCount = _unconfirmedCount;
            snap.EvictedCount = _evictedCount;
            snap.StaleDroppedCount = _staleDroppedCount;
            snap.QueueDroppedCount = _queueDroppedCount;
            snap.HistoryDroppedCount = _historyDroppedCount;
            snap.ConsumeMatchedHeldCount = _consumeMatchedHeldCount;
            snap.ConsumeHeldMismatchCount = _consumeHeldMismatchCount;
            snap.ConsumeMatchedCacheCount = _consumeMatchedCacheCount;
            snap.ConsumeUnmatchedCount = _consumeUnmatchedCount;
            snap.BudgetOverrunCount = _budgetOverrunCount;
            snap.MaxPumpDurationMs = _maxPumpDurationMs;
            snap.QueuedCount = _pendingQueue.Count;
            snap.InFlightCount = _ownedInFlight.Count;
            snap.ReadyToClaimCount = _readyCombatToClaim.Count;
            snap.DrainingCount = _drainingRequests.Count;
            snap.RetainedCount = _retainedList.Count;
            snap.RetainedBytes = _retainedBytes;
            snap.PeakQueuedCount = _peakQueuedCount;
            snap.PeakInFlightCount = _peakInFlightCount;
            snap.PeakReadyCount = _peakReadyCount;
            snap.PeakDrainingCount = _peakDrainingCount;
            snap.PeakRetainedCount = _peakRetainedCount;
            snap.PeakRetainedBytes = _peakRetainedBytes;
            snap.UnsettledOnShutdownCount = _unsettledOnShutdownCount;
            snap.ClaimTotalTicks = _claimTotalTicks;
            snap.LiveUnconfirmedCount = _unconfirmedPaths.Count;
            snap.HaltedByUnconfirmed = _haltedByUnconfirmed;
            snap.HaltReason = _haltReason;
            snap.OversizedSkippedCount = _oversizedSkippedCount;
            return snap;
        }

        public RunPortraitWarmupSnapshot GetRunSnapshot() {
            RunPortraitWarmupSnapshot snap = new RunPortraitWarmupSnapshot();
            snap.RunGeneration = _runGeneration;
            snap.EnqueuedCount = _runEnqueuedCount;
            snap.DeckEnqueuedCount = _runDeckEnqueuedCount;
            snap.PoolEnqueuedCount = _runPoolEnqueuedCount;
            snap.DedupSkippedCount = _runDedupSkippedCount;
            snap.AlreadyCachedCount = _runAlreadyCachedCount;
            snap.RequestStartedCount = _runRequestStartedCount;
            snap.ClaimedCount = _runClaimedCount;
            snap.EvictedCount = _runEvictedCount;
            snap.FailedCount = _runFailedCount;
            snap.OversizedSkippedCount = _runOversizedSkippedCount;
            snap.QueuedCount = CountQueuedForScope(PreloadRetentionScope.RunExternalPortrait);
            int runInFlight = 0;
            foreach (KeyValuePair<string, QueuedMeta> kv in _ownedInFlight) {
                if (kv.Value.Scope == PreloadRetentionScope.RunExternalPortrait) runInFlight++;
            }
            snap.InFlightCount = runInFlight;
            snap.ReadyToClaimCount = _readyRunToClaim.Count;
            snap.DrainingCount = _drainingRequests.Count;
            snap.RetainedCount = _runRetainedList.Count;
            snap.RetainedBytes = _runRetainedBytes;
            snap.PeakRetainedCount = _peakRunRetainedCount;
            snap.PeakRetainedBytes = _peakRunRetainedBytes;
            snap.MaxPumpDurationMs = _maxPumpDurationMs;
            snap.ClaimTotalTicks = _runClaimTotalTicks;
            snap.HaltedByUnconfirmed = _haltedByUnconfirmed;
            snap.HaltReason = _haltReason;
            return snap;
        }

        private void RecordUnconfirmedSettlement(string path, string reason) {
            _unconfirmedCount++;
            if (!string.IsNullOrEmpty(path)) {
                if (_unconfirmedPaths.ContainsKey(path) || _unconfirmedPaths.Count < MaxUnconfirmedTracked) {
                    _unconfirmedPaths[path] = reason ?? "Unconfirmed";
                }
            }
            if (!_haltedByUnconfirmed) {
                _haltedByUnconfirmed = true;
                _haltReason = reason ?? "Unconfirmed";
                if (_pendingQueue.Count > 0) {
                    _staleDroppedCount += _pendingQueue.Count;
                    _pendingQueue.Clear();
                }
                if (_backgroundQueue.Count > 0) {
                    _staleDroppedCount += _backgroundQueue.Count;
                    _backgroundQueue.Clear();
                }
                _queuedPaths.Clear();
            }
        }

        private bool IsWorkBudgetExhausted(long frameStart, int workOps) {
            if (workOps >= _maxChecksPerFrame) return true;
            if (workOps <= 0) return false;
            double elapsedMs = (_host.GetTimestamp() - frameStart) * _ticksToMs;
            return elapsedMs >= _maxPumpBudgetMs;
        }

        private void PollOwnedInFlight(long frameStart, ref int workOps) {
            if (_ownedInFlight.Count == 0) return;
            _scratchKeys.Clear();
            foreach (KeyValuePair<string, QueuedMeta> kv in _ownedInFlight) {
                _scratchKeys.Add(kv.Key);
            }
            for (int i = 0; i < _scratchKeys.Count; i++) {
                if (IsWorkBudgetExhausted(frameStart, workOps)) break;
                string path = _scratchKeys[i];
                QueuedMeta meta;
                if (!_ownedInFlight.TryGetValue(path, out meta)) continue;
                int activeGen = GetActiveGeneration(meta.Scope);
                if (meta.Generation != activeGen) {
                    _ownedInFlight.Remove(path);
                    if (!_drainingRequests.ContainsKey(path)) {
                        _drainingRequests[path] = SharedPreloadStatus.InProgress;
                    }
                    _staleDroppedCount++;
                    continue;
                }

                SharedPreloadStatus status = _host.GetThreadLoadStatus(path);
                workOps++;
                if (status == SharedPreloadStatus.InProgress) continue;

                _ownedInFlight.Remove(path);
                if (status == SharedPreloadStatus.Loaded) {
                    PendingEntry ready = new PendingEntry {
                        Path = path,
                        Generation = meta.Generation,
                        Scope = meta.Scope
                    };
                    if (meta.Scope == PreloadRetentionScope.Combat) {
                        _readyCombatToClaim.Enqueue(ready);
                    } else {
                        _readyRunToClaim.Enqueue(ready);
                    }
                } else if (status == SharedPreloadStatus.Failed) {
                    if (meta.Scope == PreloadRetentionScope.Combat) _failedCount++;
                    else _runFailedCount++;
                    if (!_drainingRequests.ContainsKey(path)) {
                        _drainingRequests[path] = SharedPreloadStatus.Failed;
                    }
                } else if (_host.HasCached(path)) {
                    // Game synchronously loaded & settled this path while our threaded request was in-flight.
                    if (meta.Scope == PreloadRetentionScope.Combat) _alreadyCachedCount++;
                    else _runAlreadyCachedCount++;
                } else {
                    RecordUnconfirmedSettlement(path, "InFlightInvalidStatus");
                }
            }
            _scratchKeys.Clear();
        }

        private void DrainStaleBounded(long frameStart, ref int workOps, bool statusCheckOnly) {
            if (_drainingRequests.Count == 0) return;
            _scratchKeys.Clear();
            foreach (KeyValuePair<string, SharedPreloadStatus> kv in _drainingRequests) {
                _scratchKeys.Add(kv.Key);
            }

            int settledThisFrame = 0;
            for (int i = 0; i < _scratchKeys.Count; i++) {
                if (IsWorkBudgetExhausted(frameStart, workOps)) break;
                if (!statusCheckOnly && settledThisFrame >= _maxClaimPerFrame) break;

                string path = _scratchKeys[i];
                SharedPreloadStatus known;
                if (!_drainingRequests.TryGetValue(path, out known)) continue;

                SharedPreloadStatus status = _host.GetThreadLoadStatus(path);
                workOps++;
                _drainingRequests[path] = status;

                if (status == SharedPreloadStatus.InProgress) continue;

                if (status == SharedPreloadStatus.InvalidResource) {
                    _drainingRequests.Remove(path);
                    if (_host.HasCached(path)) {
                        _drainedCount++;
                    } else {
                        RecordUnconfirmedSettlement(path, "DrainInvalidStatus");
                    }
                    continue;
                }

                if (statusCheckOnly) continue;

                _drainingRequests.Remove(path);
                settledThisFrame++;
                long t0 = _host.GetTimestamp();
                try {
                    _host.LoadThreadedGet(path);
                    _drainedCount++;
                } catch {
                    RecordUnconfirmedSettlement(path, "DrainGetException");
                }
                long dt = _host.GetTimestamp() - t0;
                if (dt > 0L) _claimTotalTicks += dt;
            }
            _scratchKeys.Clear();
        }

        private void ClaimReadyBounded(long frameStart, ref int workOps, bool allowCombatScope, bool allowRunScope) {
            if (allowCombatScope) {
                ClaimScopeReadyBounded(_readyCombatToClaim, PreloadRetentionScope.Combat, _maxClaimPerFrame, frameStart, ref workOps);
            }
            if (allowRunScope) {
                ClaimScopeReadyBounded(_readyRunToClaim, PreloadRetentionScope.RunExternalPortrait, _maxRunClaimPerFrame, frameStart, ref workOps);
            }
        }

        private void ClaimScopeReadyBounded(Queue<PendingEntry> readyQueue, PreloadRetentionScope scope, int maxClaims, long frameStart, ref int workOps) {
            if (readyQueue.Count == 0) return;
            int claimedThisFrame = 0;
            while (readyQueue.Count > 0 && claimedThisFrame < maxClaims) {
                if (IsWorkBudgetExhausted(frameStart, workOps)) break;

                PendingEntry entry = readyQueue.Dequeue();
                if (entry.Generation != GetActiveGeneration(scope)) {
                    if (!_drainingRequests.ContainsKey(entry.Path)) {
                        _drainingRequests[entry.Path] = SharedPreloadStatus.Loaded;
                    }
                    _staleDroppedCount++;
                    continue;
                }

                SharedPreloadStatus status = _host.GetThreadLoadStatus(entry.Path);
                workOps++;
                if (status == SharedPreloadStatus.InProgress) {
                    if (!_ownedInFlight.ContainsKey(entry.Path)) {
                        _ownedInFlight[entry.Path] = new QueuedMeta { Scope = entry.Scope, Generation = entry.Generation };
                    }
                    continue;
                }
                if (status == SharedPreloadStatus.InvalidResource) {
                    if (_host.HasCached(entry.Path)) {
                        if (scope == PreloadRetentionScope.Combat) _alreadyCachedCount++;
                        else _runAlreadyCachedCount++;
                    } else {
                        RecordUnconfirmedSettlement(entry.Path, "ReadyInvalidStatus");
                    }
                    continue;
                }
                if (status == SharedPreloadStatus.Failed) {
                    if (scope == PreloadRetentionScope.Combat) _failedCount++;
                    else _runFailedCount++;
                    try {
                        _host.LoadThreadedGet(entry.Path);
                        _drainedCount++;
                    } catch {
                        RecordUnconfirmedSettlement(entry.Path, "ClaimFailedGetException");
                    }
                    claimedThisFrame++;
                    continue;
                }

                long t0 = _host.GetTimestamp();
                object res;
                bool getThrew = false;
                try {
                    res = _host.LoadThreadedGet(entry.Path);
                } catch {
                    res = null;
                    getThrew = true;
                }
                long dt = _host.GetTimestamp() - t0;
                if (dt > 0L) {
                    if (scope == PreloadRetentionScope.Combat) _claimTotalTicks += dt;
                    else _runClaimTotalTicks += dt;
                }
                claimedThisFrame++;

                if (getThrew) {
                    RecordUnconfirmedSettlement(entry.Path, "ClaimLoadedGetException");
                    continue;
                }

                if (_host.IsValidInstance(res)) {
                    // A loaded path can be remapped or overridden by another pack.
                    // Consume our ticket but do not keep mismatched extra images.
                    int charge=0;
                    bool trial=scope==PreloadRetentionScope.Combat && _spare!=null &&
                        _spare.TryGetValue(entry.Path,out charge);
                    if (_host.IsExpectedVisualResource(res) &&
                        (!trial || _host.TrialTextureKiB(entry.Path,res)==charge)) {
                        long estBytes = _host.EstimateResourceBytes(res);
                        if (estBytes < 0L) estBytes = 0L;
                        if (scope == PreloadRetentionScope.Combat) {
                            AddRetainedEntry(entry.Path, res, entry.Generation, estBytes);
                            _claimedCount++;
                        } else {
                            AddRunRetainedEntry(entry.Path, res, entry.Generation, estBytes);
                            _runClaimedCount++;
                        }
                    } else {
                        _unexpectedTypeCount++;
                    }
                } else {
                    if (scope == PreloadRetentionScope.Combat) _failedCount++;
                    else _runFailedCount++;
                }
            }
        }

        private void AddRetainedEntry(string path, object res, int generation, long estimatedBytes) {
            if (_retainedGeneration.ContainsKey(path)) {
                for (int i = 0; i < _retainedList.Count; i++) {
                    if (string.Equals(_retainedList[i].Path, path, StringComparison.Ordinal)) {
                        _retainedBytes -= _retainedList[i].EstimatedBytes;
                        if (_retainedBytes < 0L) _retainedBytes = 0L;
                        _retainedList.RemoveAt(i);
                        _retainedGeneration.Remove(path);
                        break;
                    }
                }
            }

            if (_maxRetained <= 0 || _maxRetainedBytes <= 0L || estimatedBytes > _maxRetainedBytes) {
                _oversizedSkippedCount++;
                return;
            }

            bool spare=_spare!=null && _spare.ContainsKey(path);
            if (spare && (_retainedList.Count>=_maxRetained || _retainedBytes>_maxRetainedBytes-estimatedBytes))return;
            while (_retainedList.Count > 0 && (_retainedList.Count >= _maxRetained || (_retainedBytes > _maxRetainedBytes - estimatedBytes))) {
                RetainedEntry oldest = _retainedList[0];
                _retainedList.RemoveAt(0);
                _retainedGeneration.Remove(oldest.Path);
                _retainedBytes -= oldest.EstimatedBytes;
                if (_retainedBytes < 0L) _retainedBytes = 0L;
                _evictedCount++;
            }

            _retainedList.Insert(spare?0:_retainedList.Count,new RetainedEntry {
                Path = path,
                Resource = res,
                Generation = generation,
                EstimatedBytes = estimatedBytes
            });
            _retainedBytes += estimatedBytes;
            _retainedGeneration[path] = generation;
        }

        private void AddRunRetainedEntry(string path, object res, int generation, long estimatedBytes) {
            if (_runRetainedGeneration.ContainsKey(path)) {
                for (int i = 0; i < _runRetainedList.Count; i++) {
                    if (string.Equals(_runRetainedList[i].Path, path, StringComparison.Ordinal)) {
                        _runRetainedBytes -= _runRetainedList[i].EstimatedBytes;
                        if (_runRetainedBytes < 0L) _runRetainedBytes = 0L;
                        _runRetainedList.RemoveAt(i);
                        _runRetainedGeneration.Remove(path);
                        break;
                    }
                }
            }

            if (_maxRunRetained <= 0 || _maxRunRetainedBytes <= 0L || estimatedBytes > _maxRunRetainedBytes) {
                _runOversizedSkippedCount++;
                return;
            }

            while (_runRetainedList.Count > 0 && (_runRetainedList.Count >= _maxRunRetained || (_runRetainedBytes > _maxRunRetainedBytes - estimatedBytes))) {
                RetainedEntry oldest = _runRetainedList[0];
                _runRetainedList.RemoveAt(0);
                _runRetainedGeneration.Remove(oldest.Path);
                _runRetainedBytes -= oldest.EstimatedBytes;
                if (_runRetainedBytes < 0L) _runRetainedBytes = 0L;
                _runEvictedCount++;
            }

            _runRetainedList.Add(new RetainedEntry {
                Path = path,
                Resource = res,
                Generation = generation,
                EstimatedBytes = estimatedBytes
            });
            _runRetainedBytes += estimatedBytes;
            _runRetainedGeneration[path] = generation;
        }

        private void SubmitPendingBounded(long frameStart, ref int workOps, bool allowCombatScope, bool allowRunScope) {
            if (_haltedByUnconfirmed) {
                if (_pendingQueue.Count > 0) {
                    _staleDroppedCount += _pendingQueue.Count;
                    _pendingQueue.Clear();
                }
                if (_backgroundQueue.Count > 0) {
                    _staleDroppedCount += _backgroundQueue.Count;
                    _backgroundQueue.Clear();
                }
                _queuedPaths.Clear();
                return;
            }

            SubmitFromQueueBounded(_pendingQueue, frameStart, ref workOps, allowCombatScope, allowRunScope);
            if (allowRunScope) {
                SubmitFromQueueBounded(_backgroundQueue, frameStart, ref workOps, allowCombatScope, allowRunScope);
            }
        }

        private void SubmitFromQueueBounded(Queue<PendingEntry> queue, long frameStart, ref int workOps, bool allowCombatScope, bool allowRunScope) {
            int deferredSkipCount = 0;
            int initialCount = queue.Count;
            while (queue.Count > 0 && deferredSkipCount < initialCount) {
                if (_haltedByUnconfirmed) break;
                if (IsWorkBudgetExhausted(frameStart, workOps)) break;
                int readyTotal = _readyCombatToClaim.Count + _readyRunToClaim.Count;
                int totalOutstanding = _ownedInFlight.Count + readyTotal + _drainingRequests.Count + _unconfirmedPaths.Count;
                if (_ownedInFlight.Count >= _maxInFlight || readyTotal >= _maxInFlight || totalOutstanding >= _maxOutstanding) {
                    break;
                }

                PendingEntry entry = queue.Dequeue();
                if (entry.Scope == PreloadRetentionScope.Combat && !allowCombatScope) {
                    _staleDroppedCount++;
                    continue;
                }
                if (entry.Scope == PreloadRetentionScope.RunExternalPortrait && !allowRunScope) {
                    // Preserve run entry if run scope is paused, otherwise drop.
                    queue.Enqueue(entry);
                    deferredSkipCount++;
                    continue;
                }

                QueuedMeta qMeta;
                if (_queuedPaths.TryGetValue(entry.Path, out qMeta) &&
                    qMeta.Scope == entry.Scope &&
                    qMeta.Generation == entry.Generation) {
                    _queuedPaths.Remove(entry.Path);
                }

                if (entry.Generation != GetActiveGeneration(entry.Scope)) {
                    _staleDroppedCount++;
                    continue;
                }
                if (_unconfirmedPaths.ContainsKey(entry.Path) || _drainingRequests.ContainsKey(entry.Path)) {
                    _skippedBusyCount++;
                    continue;
                }
                QueuedMeta inFlightMeta;
                if (_ownedInFlight.TryGetValue(entry.Path, out inFlightMeta) &&
                    inFlightMeta.Generation == GetActiveGeneration(inFlightMeta.Scope)) {
                    if (entry.Scope == PreloadRetentionScope.Combat) _dedupSkippedCount++;
                    else _runDedupSkippedCount++;
                    continue;
                }
                if (_spareClosed && entry.Scope==PreloadRetentionScope.Combat &&
                    _spare!=null && _spare.ContainsKey(entry.Path)) {
                    _seenGenerationPaths.Remove(entry.Path);
                    _spare.Remove(entry.Path);
                    continue;
                }
                if (RunAssets.Reserved(entry.Path) || IsRetainedForCurrentGeneration(entry.Path)) {
                    if (entry.Scope == PreloadRetentionScope.Combat) _dedupSkippedCount++;
                    else _runDedupSkippedCount++;
                    continue;
                }

                workOps++;
                if (!_host.FileExists(entry.Path)) {
                    _skippedMissingCount++;
                    continue;
                }
                workOps++;
                if (_host.HasCached(entry.Path)) {
                    if (entry.Scope == PreloadRetentionScope.Combat) _alreadyCachedCount++;
                    else _runAlreadyCachedCount++;
                    continue;
                }
                workOps++;
                if (_host.GetThreadLoadStatus(entry.Path) != SharedPreloadStatus.InvalidResource) {
                    _skippedBusyCount++;
                    continue;
                }
                workOps++;
                if (_host.RequestThreadedLoad(entry.Path)) {
                    _ownedInFlight[entry.Path] = new QueuedMeta { Scope = entry.Scope, Generation = entry.Generation };
                    if (entry.Scope == PreloadRetentionScope.Combat) _requestStartedCount++;
                    else _runRequestStartedCount++;
                } else {
                    if (entry.Scope == PreloadRetentionScope.Combat) _failedCount++;
                    else _runFailedCount++;
                }
            }
        }

        private void UpdatePeaks() {
            int totalQueued = _pendingQueue.Count + _backgroundQueue.Count;
            if (totalQueued > _peakQueuedCount) _peakQueuedCount = totalQueued;
            if (_ownedInFlight.Count > _peakInFlightCount) _peakInFlightCount = _ownedInFlight.Count;
            int totalReady = _readyCombatToClaim.Count + _readyRunToClaim.Count;
            if (totalReady > _peakReadyCount) _peakReadyCount = totalReady;
            if (_drainingRequests.Count > _peakDrainingCount) _peakDrainingCount = _drainingRequests.Count;
            if (_retainedList.Count > _peakRetainedCount) _peakRetainedCount = _retainedList.Count;
            if (_retainedBytes > _peakRetainedBytes) _peakRetainedBytes = _retainedBytes;
            if (_runRetainedList.Count > _peakRunRetainedCount) _peakRunRetainedCount = _runRetainedList.Count;
            if (_runRetainedBytes > _peakRunRetainedBytes) _peakRunRetainedBytes = _runRetainedBytes;
        }
    }

    internal static class SharedVisualPreloadManager {
        private sealed class GodotSharedPreloadHost : ISharedPreloadHost {
            public bool FileExists(string path) {
                return ResourceLoader.Exists(path, "");
            }

            public bool HasCached(string path) {
                return ResourceLoader.HasCached(path);
            }

            public SharedPreloadStatus GetThreadLoadStatus(string path) {
                ResourceLoader.ThreadLoadStatus st = ResourceLoader.LoadThreadedGetStatus(path);
                if (st == ResourceLoader.ThreadLoadStatus.InProgress) return SharedPreloadStatus.InProgress;
                if (st == ResourceLoader.ThreadLoadStatus.Failed) return SharedPreloadStatus.Failed;
                if (st == ResourceLoader.ThreadLoadStatus.Loaded) return SharedPreloadStatus.Loaded;
                return SharedPreloadStatus.InvalidResource;
            }

            public bool RequestThreadedLoad(string path) {
                return ResourceLoader.LoadThreadedRequest(path, "", false, ResourceLoader.CacheMode.Reuse) == Error.Ok;
            }

            public object LoadThreadedGet(string path) {
                return ResourceLoader.LoadThreadedGet(path);
            }

            public bool IsValidInstance(object obj) {
                Resource res = obj as Resource;
                return res != null && GodotObject.IsInstanceValid(res);
            }

            public bool IsExpectedVisualResource(object obj) {
                return obj is Texture2D;
            }

            public int TrialTextureKiB(string path,object obj) {
                return CacheDiscovery.TextureCharge(path,obj);
            }

            public long EstimateResourceBytes(object obj) {
                Texture2D tex = obj as Texture2D;
                if (tex == null) return 0L;
                try {
                    int w = tex.GetWidth();
                    int h = tex.GetHeight();
                    if (w > 0 && h > 0) {
                        return (long)w * (long)h * 4L;
                    }
                } catch {}
                return 0L;
            }

            public long GetTimestamp() {
                return Stopwatch.GetTimestamp();
            }
        }

        private static readonly HashSet<string> PilotTargetFilenames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "res://AnimeWaifuSilent/card_portraits/silent/MementoMori.png",
            "res://AnimeWaifuSilent/card_portraits/silent/Expertise.png",
            "res://AnimeWaifuSilent/card_portraits/silent/BubbleBubble.png"
        };

        private static readonly SharedVisualPreloadCoordinator _coordinator = new SharedVisualPreloadCoordinator(
            new GodotSharedPreloadHost(),
            3,
            6,
            128,
            256,
            64,
            64L * 1024L * 1024L,
            2,
            16,
            2.0,
            MainThreadFrameClock.TicksToMs
        );

        private static volatile bool _disabledByLifecycleHookFailure;
        private static string _hookFailureReason;
        private static volatile bool _disabledByRunHookFailure;
        private static string _runHookFailureReason;

        public static bool IsActive {
            get { return CompatConfig.EnableSharedVisualPreload && !_disabledByLifecycleHookFailure; }
        }

        public static bool IsRunPortraitActive {
            get { return CompatConfig.EnableRunExternalPortraitWarmup && !_disabledByRunHookFailure; }
        }

        public static bool DisabledByHookFailure {
            get { return _disabledByLifecycleHookFailure; }
        }

        public static string HookFailureReason {
            get { return _hookFailureReason; }
        }

        public static bool DisabledByRunHookFailure {
            get { return _disabledByRunHookFailure; }
        }

        public static string RunHookFailureReason {
            get { return _runHookFailureReason; }
        }

        public static void MarkDisabledByLifecycleHookFailure(string reason) {
            _disabledByLifecycleHookFailure = true;
            _hookFailureReason = string.IsNullOrEmpty(reason) ? "LifecycleHookFailed" : reason;
            _coordinator.InvalidateGeneration("HookDisabled");
        }

        public static void MarkDisabledByRunHookFailure(string reason) {
            _disabledByRunHookFailure = true;
            _runHookFailureReason = string.IsNullOrEmpty(reason) ? "RunLifecycleHookFailed" : reason;
            _coordinator.InvalidateRunGeneration("RunHookDisabled");
            WarmupActivityGate.TrackRunPortraitActivities = false;
        }

        public static bool IsPilotTrackedPath(string path) {
            if (string.IsNullOrEmpty(path)) return false;
            return PilotTargetFilenames.Contains(path);
        }

        public static void PumpFrame() {
            CombatPerfTelemetry.DrainPendingAsyncCompletions();
            bool combatActive = IsActive;
            bool runActive = IsRunPortraitActive;

            if (!combatActive && _coordinator.HasScopePendingCleanupWork(PreloadRetentionScope.Combat)) {
                bool yieldDisabled = SpirePokerVfxWarmup.UsedLoaderThisFrame;
                _coordinator.DrainScopeWhenDisabledBounded(PreloadRetentionScope.Combat, yieldDisabled);
            }
            if (!runActive && _coordinator.HasScopePendingCleanupWork(PreloadRetentionScope.RunExternalPortrait)) {
                bool yieldDisabled = SpirePokerVfxWarmup.UsedLoaderThisFrame;
                _coordinator.DrainScopeWhenDisabledBounded(PreloadRetentionScope.RunExternalPortrait, yieldDisabled);
            }
            if (!combatActive && !runActive) {
                if (_coordinator.HasPendingCleanupWork) {
                    bool yieldDisabled = SpirePokerVfxWarmup.UsedLoaderThisFrame;
                    _coordinator.DrainWhenDisabledBounded(yieldDisabled);
                }
                return;
            }

            if (!_coordinator.NeedsPump) return;

            // Yield only on a frame that actually used the loader. Paused requests can span a whole run,
            // so pending ownership alone must not block combat art. Keep the preload/save/setup gate.
            bool busyGate = runActive && WarmupActivityGate.IsBusyForBackgroundWarmup;
            bool yield = SpirePokerVfxWarmup.UsedLoaderThisFrame || busyGate;
            _coordinator.PumpFrame(yield, combatActive, runActive);
        }

        public static void OnCombatSetup(CombatState state) {
            if (!IsActive || state == null) return;
            CombatTextureReuse.Begin();
            _coordinator.InvalidateGeneration("CombatSetUp");
            CollectActiveCombatCandidates(state);
            CacheDiscovery.Submit(_coordinator);
        }

        internal static void CloseSpareWindow() { _coordinator.CloseSpareWindow(); }

        public static void OnCardGeneratedForCombat(CardModel card) {
            if (!IsActive || card == null) return;
            TryEnqueueCardPortrait(card, CompatConfig.SharedVisualPreloadMode);
        }

        public static void OnCombatEnded() {
            CombatTextureReuse.End();
            RunAssets.EndFirstCombat();
            if (!IsActive) return;
            _coordinator.InvalidateGeneration("CombatEnded");
        }

        public static void OnRunLaunched(RunState state) {
            if (!IsRunPortraitActive) return;
            _coordinator.InvalidateRunGeneration("RunLaunched");
            if (state == null) return;
            RunExternalPortraitWarmupAdapter.OnRunLaunched(state, _coordinator);
        }

        public static void OnRunCleanedUp(string reason) {
            if (System.Environment.CurrentManagedThreadId == Diagnostics.MainThreadId) RunAssets.Release();
            WarmupActivityGate.TrackRunPortraitActivities = false;
            if (_coordinator.HasScopePendingCleanupWork(PreloadRetentionScope.RunExternalPortrait)) {
                _coordinator.InvalidateRunGeneration(reason ?? "RunCleanedUp");
            }
        }

        public static int Shutdown(string reason) {
            WarmupActivityGate.TrackRunPortraitActivities = false;
            bool canTouchEngineOnMainThread = !string.Equals(reason, "ProcessExit", StringComparison.Ordinal)
                && System.Threading.Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId;
            if (canTouchEngineOnMainThread) {
                return _coordinator.ShutdownNonBlocking();
            }
            return _coordinator.MarkProcessExitWithoutMainThreadDrain();
        }

        internal static bool IsScheduled(string path) {
            return _coordinator.IsScheduled(path);
        }

        public static bool IsRetainedForCurrentGeneration(string path) {
            if (!IsActive && !IsRunPortraitActive) return false;
            return _coordinator.IsRetainedForCurrentGeneration(path);
        }

        public static void RecordConsume(string path, bool preCallHasCached, bool loadSucceeded, bool validReuseCacheMode) {
            if ((!IsActive && !IsRunPortraitActive) || string.IsNullOrEmpty(path)) return;
            _coordinator.RecordConsumeObservation(path, preCallHasCached, loadSucceeded, validReuseCacheMode);
        }

        public static SharedPreloadSnapshot GetSnapshot() {
            return _coordinator.GetSnapshot();
        }

        public static RunPortraitWarmupSnapshot GetRunSnapshot() {
            return _coordinator.GetRunSnapshot();
        }

        private static void CollectActiveCombatCandidates(CombatState state) {
            string mode = CompatConfig.SharedVisualPreloadMode;
            IReadOnlyList<Player> players = null;
            try { players = state.Players; } catch {}
            if (players == null) return;

            bool hasSilentPlayer = false;
            for (int p = 0; p < players.Count; p++) {
                Player player = players[p];
                if (player == null) continue;
                try {
                    if (player.Character != null && player.Character.GetType().Name.IndexOf("Silent", StringComparison.OrdinalIgnoreCase) >= 0) {
                        hasSilentPlayer = true;
                    }
                } catch {}

                try {
                    if (player.Deck != null && player.Deck.Cards != null) {
                        IReadOnlyList<CardModel> deckCards = player.Deck.Cards;
                        for (int i = 0; i < deckCards.Count; i++) {
                            TryEnqueueCardPortrait(deckCards[i], mode);
                        }
                    }
                } catch {}

                try {
                    if (player.PlayerCombatState != null && player.PlayerCombatState.AllCards != null) {
                        foreach (CardModel c in player.PlayerCombatState.AllCards) {
                            TryEnqueueCardPortrait(c, mode);
                        }
                    }
                } catch {}
            }

            if (string.Equals(mode, "Pilot3Png", StringComparison.Ordinal) && hasSilentPlayer) {
                TryEnqueueCanonicalPilotCard<MementoMori>(mode);
                TryEnqueueCanonicalPilotCard<Expertise>(mode);
                TryEnqueueCanonicalPilotCard<BubbleBubble>(mode);
            }
        }

        private static void TryEnqueueCanonicalPilotCard<T>(string mode) where T : CardModel {
            try {
                CardModel canonical = ModelDb.Card<T>();
                TryEnqueueCardPortrait(canonical, mode);
            } catch {}
        }

        private static void TryEnqueueCardPortrait(CardModel card, string mode) {
            if (card == null) return;
            string path = null;
            try { path = card.PortraitPath; } catch {}
            if (string.IsNullOrEmpty(path) || !path.StartsWith("res://", StringComparison.Ordinal)) return;

            if (string.Equals(mode, "Pilot3Png", StringComparison.Ordinal)) {
                if (!PilotTargetFilenames.Contains(path)) return;
            }
            _coordinator.EnqueueCandidate(path, PreloadRetentionScope.Combat, true);
        }
    }
}
