using System;

namespace Sts2PerfCompatFix {
    // Updated only on Godot's main thread. CardFrames.Tick already refreshes
    // the live cards it knows. Its second, global query searches by engine
    // class name, which does not normally resolve to the game's C# NCard.
    internal sealed class SpirePokerScanState {
        private readonly long _interval;
        private long _lastScan;
        private bool _empty, _possible;
        internal long ExecutedScans { get; private set; }
        internal long SkippedScans { get; private set; }

        internal SpirePokerScanState(long interval) {
            _interval = Math.Max(1L, interval);
        }

        internal bool CanSkip(long now) {
            return _empty && !_possible && now >= _lastScan && now - _lastScan < _interval;
        }

        internal void RecordSkipped() { SkippedScans++; }

        internal void RecordScan(long now, bool found) {
            ExecutedScans++;
            _lastScan = now;
            _empty = !found;
            if (found) _possible = true;
        }

        // If the name resolves, or a read fails, use the full query from now on.
        internal void UseOriginal() { _possible = true; }
    }
}
