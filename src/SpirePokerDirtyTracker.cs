using System;
using System.Threading;

namespace Sts2PerfCompatFix {
    internal sealed class SpirePokerDirtyState {
        private readonly object _lock = new object();
        private readonly long _fallbackWindowTicks;
        private long _changeSeq = 1L;
        private long _lastScannedSeq;
        private long _lastScannedTicks;
        private bool _hasInitialScan;

        public long SkippedScans { get { return Interlocked.Read(ref _skippedScans); } }
        public long ExecutedScans { get { return Interlocked.Read(ref _executedScans); } }

        private long _skippedScans;
        private long _executedScans;

        public SpirePokerDirtyState(long fallbackWindowTicks) {
            _fallbackWindowTicks = fallbackWindowTicks > 0L ? fallbackWindowTicks : 1L;
        }

        public long CurrentSeq {
            get { return Interlocked.Read(ref _changeSeq); }
        }

        public void MarkDirty() {
            Interlocked.Increment(ref _changeSeq);
        }

        public bool TrySkipFallbackScan(long nowTicks, out long capturedSeq) {
            long seq = Interlocked.Read(ref _changeSeq);
            capturedSeq = seq;
            lock (_lock) {
                if (_hasInitialScan && seq == _lastScannedSeq && nowTicks >= _lastScannedTicks && (nowTicks - _lastScannedTicks) < _fallbackWindowTicks) {
                    Interlocked.Increment(ref _skippedScans);
                    return true;
                }
            }
            return false;
        }

        public void CompleteFallbackScan(long capturedSeq, long completedAtTicks, bool succeeded) {
            if (!succeeded) return;
            Interlocked.Increment(ref _executedScans);
            lock (_lock) {
                if (!_hasInitialScan || capturedSeq >= _lastScannedSeq) {
                    _lastScannedSeq = capturedSeq;
                    _lastScannedTicks = completedAtTicks;
                    _hasInitialScan = true;
                }
            }
        }
    }
}
