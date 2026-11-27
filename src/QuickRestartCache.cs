using System;
using System.Threading;

namespace Sts2PerfCompatFix {
    internal sealed class HasRunSaveCache {
        private readonly object _lock = new object();
        private readonly long _ttlTicks;
        private bool _hasValue;
        private bool _cachedValue;
        private long _cachedAtTicks;
        private long _invalidationGen;
        private WeakReference _ownerRef;
        private int _cachedProfileId;

        public long Hits { get { return Interlocked.Read(ref _hits); } }
        public long Misses { get { return Interlocked.Read(ref _misses); } }
        public long Invalidations { get { return Interlocked.Read(ref _invalidations); } }

        private long _hits;
        private long _misses;
        private long _invalidations;

        public HasRunSaveCache(long ttlTicks) {
            _ttlTicks = ttlTicks > 0L ? ttlTicks : 1L;
        }

        public bool TryGet(long nowTicks, bool allowCache, object owner, int profileId, out bool cachedResult, out long generation) {
            lock (_lock) {
                generation = _invalidationGen;
                if (allowCache &&
                    owner != null &&
                    _hasValue &&
                    _cachedProfileId == profileId &&
                    _ownerRef != null &&
                    object.ReferenceEquals(_ownerRef.Target, owner) &&
                    nowTicks >= _cachedAtTicks &&
                    (nowTicks - _cachedAtTicks) < _ttlTicks) {
                    cachedResult = _cachedValue;
                    Interlocked.Increment(ref _hits);
                    return true;
                }
            }
            cachedResult = false;
            return false;
        }

        public void CommitRefresh(bool result, bool ranOriginal, bool hadException, object owner, int profileId, long startedGeneration, long completedAtTicks) {
            if (hadException) {
                Invalidate();
                return;
            }
            if (!ranOriginal) {
                return;
            }
            Interlocked.Increment(ref _misses);
            if (owner == null) {
                return;
            }
            lock (_lock) {
                if (startedGeneration == _invalidationGen) {
                    _hasValue = true;
                    _cachedValue = result;
                    _cachedAtTicks = completedAtTicks;
                    _ownerRef = new WeakReference(owner);
                    _cachedProfileId = profileId;
                }
            }
        }

        public void Invalidate() {
            lock (_lock) {
                _invalidationGen++;
                _hasValue = false;
                _ownerRef = null;
            }
            Interlocked.Increment(ref _invalidations);
        }
    }

    internal struct QuickRestartIdleState {
        private bool _uiIdleInvalidated;

        public bool ShouldInvalidateOnUiIdle() {
            if (_uiIdleInvalidated) return false;
            _uiIdleInvalidated = true;
            return true;
        }

        public void MarkUiHoldActive() {
            _uiIdleInvalidated = false;
        }

        public void Reset() {
            _uiIdleInvalidated = false;
        }
    }

    internal struct QuickRestartScopeState {
        public int UiHoldDepth;
        public int CanRestartUiDepth;
        public int RestartBypassDepth;

        public bool AllowUiCache(int mainThreadId, bool triggered, bool hooksReady) {
            return hooksReady &&
                   !triggered &&
                   UiHoldDepth > 0 &&
                   CanRestartUiDepth > 0 &&
                   RestartBypassDepth == 0 &&
                   Thread.CurrentThread.ManagedThreadId == mainThreadId;
        }
    }

    internal struct HasRunSaveAttempt {
        public bool IsMiss;
        public long StartedGen;
        public object Owner;
        public int ProfileId;
    }
}
