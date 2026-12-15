using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Sts2PerfCompatFix {
    // Durations between ProcessFrame callbacks include game work, drawing and
    // whatever happens after drawing. Count only complete, ordered pairs.
    internal enum LightBand { Unknown, Before, Render, After, Mixed }

    internal struct DrawInterval {
        internal long Before, Draw, After;
        internal bool Complete;

        internal void AppendTo(StringBuilder line, double msPerTick) {
            if (!Complete) return;
            // Between two tree process signals. Draw includes driver waits.
            // It is not GPU execution time.
            line.AppendFormat(CultureInfo.InvariantCulture,
                " | DrawSplit(before={0:F2}ms,draw={1:F2}ms,after={2:F2}ms)",
                Before * msPerTick, Draw * msPerTick, After * msPerTick);
        }
    }

    internal struct DrawClock {
        private long _pre, _post;
        internal void Pre(long stamp) { _pre = _pre == 0 && _post == 0 ? stamp : -1; }
        internal void Post(long stamp) { _post = _pre > 0 && _post == 0 ? stamp : -1; }
        internal LightBand Read(long start, long end) {
            DrawInterval unused;
            return Read(start, end, out unused);
        }
        internal LightBand Read(long start, long end, out DrawInterval sample) {
            sample = default(DrawInterval);
            long pre = _pre, post = _post;
            _pre = _post = 0;
            if (pre <= 0 || start > pre || pre > post || post > end || end <= start) return LightBand.Unknown;
            sample.Before = pre - start;
            sample.Draw = post - pre;
            sample.After = end - post;
            sample.Complete = true;
            long half = (end - start) / 2;
            if (pre - start > half) return LightBand.Before;
            if (post - pre > half) return LightBand.Render;
            if (end - post > half) return LightBand.After;
            return LightBand.Mixed;
        }
    }

    // A separate line keeps older CombatWindow parsers usable. The busiest
    // second is a fixed bin relative to the first card, not a sliding window.
    internal struct LightSlices {
        private int _before, _render, _after, _mixed, _unknown;
        private int _second, _inSecond, _peakSec, _peak, _tail;
        private double _lastPlay;
        internal void Play(double time) { _tail = 0; _lastPlay = time; }
        internal void Add(double time, LightBand band, bool played) {
            switch (band) {
                case LightBand.Before: _before++; break;
                case LightBand.Render: _render++; break;
                case LightBand.After: _after++; break;
                case LightBand.Mixed: _mixed++; break;
                default: _unknown++; break;
            }
            if (!played) ++_tail;
            int sec = (int)(time / 1000.0);
            if (sec != _second) { _second = sec; _inSecond = 0; }
            if (++_inSecond > _peak) { _peakSec = sec; _peak = _inSecond; }
        }
        internal string Report(int token, double time) {
            return string.Format(CultureInfo.InvariantCulture,
                "CombatSlices token={0} before={1} render={2} after={3} mixed={4} unknown={5} peak={6} sec={7} afterLast={8} tailMs={9:F2}",
                token, _before, _render, _after, _mixed, _unknown, _peak,
                _peak == 0 ? "NA" : _peakSec.ToString(CultureInfo.InvariantCulture), _tail, time - _lastPlay);
        }
    }

    // The real-game log needs only a tail summary. Keep the largest intervals
    // in a fixed min-heap, beginning at the first card of each combat. No
    // per-frame allocations, CSV, timer or extra Harmony hook is required.
    internal sealed class CombatPacing {
        internal const int Capacity = 2048;
        private readonly System.Collections.Generic.PriorityQueue<double, double> _slow =
            new System.Collections.Generic.PriorityQueue<double, double>(Capacity);
        private int _token, _count, _over8, _over16, _streak, _longest, _plays;
        private double _worst;

        private readonly Action<string> _writeWindow;
        // Keep a second tail for the entire CombatPlay interval. Most of
        // the first-use work can precede the first manual card by seconds.
        private readonly System.Collections.Generic.PriorityQueue<double, double> _whole;
        private int _drawFrames, _nearDraw, _onPlay, _onCanvas, _onGc, _onPump, _withoutMarker;
        private bool _gcMissing;
        private readonly int[] _at = new int[96];
        private int _entryCount, _entryHitches, _entryCanvas, _playedHitches, _playedCanvas;
        private int _lightRuns, _heavyRuns;
        private bool _inHeavyRun;
        private double _entryMs, _entryPeak, _sinceFirst;

        private readonly bool _slicesEnabled;
        private LightSlices _slices;

        public CombatPacing(Action<string> writeWindow = null, bool slices = false) {
            _slicesEnabled = slices && writeWindow != null;
            _writeWindow = writeWindow;
            if (writeWindow != null) _whole = new System.Collections.Generic.PriorityQueue<double, double>(Capacity);
        }

        public string Observe(CombatWindowPhase phase, int token, int plays, double ms, long canvas = 0,
                              int draws = 0, long pause100Ns = -1, double pumpMs = 0, LightBand band = LightBand.Unknown) {
            string completed = null;
            if (_token != 0 && (phase != CombatWindowPhase.CombatPlay || token != _token))
                completed = Finish();
            if (phase != CombatWindowPhase.CombatPlay || token <= 0 ||
                !(ms > 0) || double.IsInfinity(ms)) return completed;
            _token = token;
            if (_whole != null) {
                Retain(_whole, ms);
                if (draws > 0) _drawFrames = 3;
                else if (_drawFrames > 0) _drawFrames--;
                if (pause100Ns < 0) _gcMissing = true;
            }
            // The first-frame tail used by beta.8 begins on the first play.
            // Keep entrance costs separate, including fights with no submission.
            if (_count == 0 && plays <= 0) {
                _entryCount++;
                _entryMs += ms;
                _entryPeak = Math.Max(_entryPeak, ms);
                if (ms >= 35.0) {
                    _entryHitches++;
                    if (canvas > 0) _entryCanvas++;
                }
                return completed;
            }
            if (_count > 0) _sinceFirst += ms;
            if (plays > 0) {
                if (_slicesEnabled) _slices.Play(_sinceFirst);
                for (int i = _plays; i < _plays + plays && i < _at.Length; i++)
                    _at[i] = (int)Math.Round(_sinceFirst);
                _plays += plays;
            }
            if (ms >= 35.0) {
                _playedHitches++;
                if (canvas > 0) _playedCanvas++;
            }
            _count++;
            if (ms > 1000.0 / 120) {
                _over8++;
                // Markers may overlap. They describe what else was observed
                // around a light frame, not which code caused the delay.
                if (ms <= 1000.0 / 60 && _whole != null) {
                    if (_slicesEnabled) _slices.Add(_sinceFirst, band, plays > 0);
                    if (_drawFrames > 0) _nearDraw++;
                    if (plays > 0) _onPlay++;
                    if (canvas > 0) _onCanvas++;
                    if (pause100Ns > 0) _onGc++;
                    if (pumpMs >= 1.0) _onPump++;
                    if (_drawFrames == 0 && plays <= 0 && canvas <= 0 && pause100Ns <= 0 && pumpMs < 1.0)
                        _withoutMarker++;
                }
                if (_streak == 0) { _inHeavyRun = false; _lightRuns++; }
                _longest = Math.Max(_longest, ++_streak);
            } else _streak = 0;
            if (ms > 1000.0 / 60) {
                _over16++;
                // A severe frame upgrades its entire contiguous slow section.
                if (!_inHeavyRun) { _inHeavyRun = true; _heavyRuns++; _lightRuns--; }
            }
            if (ms > _worst) _worst = ms;
            Retain(_slow, ms);
            return completed;
        }

        private static void Retain(System.Collections.Generic.PriorityQueue<double, double> queue, double ms) {
            if (queue.Count < Capacity) queue.Enqueue(ms, ms);
            else if (ms > queue.Peek()) queue.EnqueueDequeue(ms, ms);
        }
        private string WholeLow() {
            int n = (_entryCount + _count + 99) / 100;
            double total = 0;
            while (_whole.Count != 0) {
                int rank = _whole.Count;
                double value = _whole.Dequeue();
                if (rank <= n) total += value;
            }
            return Rate(n, total);
        }

        private void WriteWindow() {
            var sb = new StringBuilder(272);
            sb.AppendFormat(CultureInfo.InvariantCulture,
                "CombatWindow token={0} preFrames={1} preMs={2:F2} preMaxMs={3:F2} pre35={4} preCanvas35={5} play35={6} playCanvas35={7} lightRuns={8} heavyRuns={9} fullLow1={10} lightDraw3={11} lightPlay={12} lightCanvas={13} lightGc={14} lightPump1={15} lightUnmarked={16} playAtMs=",
                _token, _entryCount, _entryMs, _entryPeak, _entryHitches, _entryCanvas,
                _playedHitches, _playedCanvas, _lightRuns, _heavyRuns, WholeLow(),
                _nearDraw, _onPlay, _onCanvas, _gcMissing ? "NA" : _onGc.ToString(CultureInfo.InvariantCulture),
                _onPump, _withoutMarker);
            // Report timing only. Never write card identities or a truncated route.
            if (_plays == 0 || _plays > _at.Length) sb.Append("NA");
            else {
                for (int i = 0; i < _plays; i++) {
                    if (i > 0) sb.Append(',');
                    sb.Append(_at[i]);
                }
            }
            _writeWindow(sb.ToString());
        }

        public string Finish() {
            if (_token == 0) return null;
            if (_writeWindow != null) WriteWindow();
            if (_slicesEnabled && _count > 0) _writeWindow(_slices.Report(_token, _sinceFirst));
            _slices = default(LightSlices);
            _entryCount = _entryHitches = _entryCanvas = _playedHitches = _playedCanvas = 0;
            _lightRuns = _heavyRuns = 0;
            _drawFrames = _nearDraw = _onPlay = _onCanvas = _onGc = _onPump = _withoutMarker = 0;
            _gcMissing = false;
            _entryMs = _entryPeak = _sinceFirst = 0;
            if (_count == 0) { _token = 0; return null; }
            int k = (_count + 99) / 100;
            int j = (_count + 999) / 1000;
            double one = 0, tenth = 0;
            while (_slow.Count != 0) {
                int rank = _slow.Count;
                double ms = _slow.Dequeue();
                if (rank <= k) one += ms;
                if (rank <= j) tenth += ms;
            }
            // For exceptionally long fights, never label a truncated tail as exact.
            string message = string.Format(CultureInfo.InvariantCulture,
                "CombatPacing token={0} frames={1} plays={2} low1={3} low01={4} over8_33={5} over16_67={6} streak8_33={7} maxMs={8:F2}",
                _token, _count, _plays, Rate(k, one), Rate(j, tenth), _over8, _over16, _longest, _worst);
            _token = _count = _over8 = _over16 = _streak = _longest = _plays = 0;
            _worst = 0;
            return message;
        }

        private static string Rate(int k, double elapsedMs) {
            return k > Capacity ? "NA" : (k * 1000.0 / elapsedMs).ToString("F2", CultureInfo.InvariantCulture);
        }
    }

    internal struct FrameSampleOutcome {
        public bool PastBoot;
        public bool HasSyncPreloadCall;
        public int BucketIndex;
    }

    internal sealed class FrameStatsTracker {
        // 10 fixed frame-interval histogram buckets (ms):
        // [0]<=17, [1]<=25, [2]<=35, [3]<=50, [4]<=60, [5]<=100, [6]<=250, [7]<=1000, [8]<=15000, [9]>15000
        public static readonly string[] BucketLabels = new string[] {
            "<=17ms", "<=25ms", "<=35ms", "<=50ms", "<=60ms", "<=100ms", "<=250ms", "<=1000ms", "<=15000ms", ">15000ms"
        };

        private readonly long[] _otherBuckets = new long[10];
        private readonly long[] _syncPreloadBuckets = new long[10];

        public long TotalFrames { get; private set; }
        public long WarmupFrames { get; private set; }
        public long OtherFrames { get; private set; }
        public long SyncPreloadFrames { get; private set; }
        public long OtherHitch35 { get; private set; }
        public long OtherHitch60 { get; private set; }
        public long OtherHitch100 { get; private set; }
        public long SyncPreloadHitch35 { get; private set; }
        public long Over15sCount { get; private set; }
        public double MaxOtherFrameMs { get; private set; }
        public double MaxSyncPreloadFrameMs { get; private set; }
        public double MaxOver15sMs { get; private set; }

        public FrameSampleOutcome RecordFrame(double elapsedSinceInitMs, double frameMs, bool hasSyncPreloadCall) {
            bool pastBoot = elapsedSinceInitMs >= 5000.0;
            TotalFrames++;

            if (!pastBoot) {
                WarmupFrames++;
                return new FrameSampleOutcome {
                    PastBoot = false,
                    HasSyncPreloadCall = hasSyncPreloadCall,
                    BucketIndex = -1
                };
            }

            int bucket = ClassifyBucket(frameMs);
            if (hasSyncPreloadCall) {
                SyncPreloadFrames++;
                _syncPreloadBuckets[bucket]++;
            } else {
                OtherFrames++;
                _otherBuckets[bucket]++;
            }

            if (frameMs > 15000.0) {
                Over15sCount++;
                if (frameMs > MaxOver15sMs) MaxOver15sMs = frameMs;
            } else if (hasSyncPreloadCall) {
                if (frameMs >= 35.0) SyncPreloadHitch35++;
                if (frameMs > MaxSyncPreloadFrameMs) MaxSyncPreloadFrameMs = frameMs;
            } else {
                if (frameMs >= 35.0) OtherHitch35++;
                if (frameMs >= 60.0) OtherHitch60++;
                if (frameMs >= 100.0) OtherHitch100++;
                if (frameMs > MaxOtherFrameMs) MaxOtherFrameMs = frameMs;
            }

            return new FrameSampleOutcome {
                PastBoot = true,
                HasSyncPreloadCall = hasSyncPreloadCall,
                BucketIndex = bucket
            };
        }

        public long GetOtherBucketCount(int idx) {
            return _otherBuckets[idx];
        }

        public long GetSyncPreloadBucketCount(int idx) {
            return _syncPreloadBuckets[idx];
        }

        public string GetOtherQuantileLabel(double q) {
            return EstimateQuantileBucket(_otherBuckets, OtherFrames, q);
        }

        public string GetSyncPreloadQuantileLabel(double q) {
            return EstimateQuantileBucket(_syncPreloadBuckets, SyncPreloadFrames, q);
        }

        public static int ClassifyBucket(double ms) {
            if (ms < 17.0) return 0;
            if (ms < 25.0) return 1;
            if (ms < 35.0) return 2;
            if (ms < 50.0) return 3;
            if (ms < 60.0) return 4;
            if (ms < 100.0) return 5;
            if (ms < 250.0) return 6;
            if (ms < 1000.0) return 7;
            if (ms <= 15000.0) return 8;
            return 9;
        }

        private static string EstimateQuantileBucket(long[] buckets, long total, double q) {
            if (total <= 0) return "n/a";
            long target = (long)Math.Ceiling(total * q);
            if (target < 1) target = 1;
            long cum = 0;
            for (int i = 0; i < buckets.Length; i++) {
                cum += buckets[i];
                if (cum >= target) return BucketLabels[i];
            }
            return BucketLabels[buckets.Length - 1];
        }
    }

    internal struct CombatFrameRecord {
        public long FrameIndex;
        public double SinceInitMs;
        public double FrameMs;
        public int CombatToken;
        public byte Phase;
        public int CardPlays;
        public int CardDraws;
        public byte HasSyncPreload;
        public string PlayedCardId;
    }

    internal sealed class CombatFrameWindowRecorder {
        private readonly string _outputPath;
        private readonly CombatFrameRecord[] _buffer;
        private readonly bool _isEnabled;
        private int _count;
        private int _dropped;
        private bool _flushed;

        public CombatFrameWindowRecorder(string outputPath, int capacity = 65536) {
            if (string.IsNullOrWhiteSpace(outputPath)) {
                _outputPath = null;
                _buffer = null;
                _isEnabled = false;
                return;
            }
            if (capacity <= 0) capacity = 65536;
            _outputPath = outputPath.Trim();
            _buffer = new CombatFrameRecord[capacity];
            _isEnabled = true;
        }

        public bool IsEnabled {
            get { return _isEnabled; }
        }

        public string OutputPath {
            get { return _outputPath; }
        }

        public int RecordedCount {
            get { return _count; }
        }

        public int DroppedCount {
            get { return _dropped; }
        }

        public void TryRecord(
            long frameIndex,
            double sinceInitMs,
            double frameMs,
            int combatToken,
            CombatWindowPhase phase,
            int cardPlays,
            int cardDraws,
            bool hasSyncPreload,
            string playedCardId = null
        ) {
            if (!_isEnabled) return;
            if (phase != CombatWindowPhase.CombatSetup
                && phase != CombatWindowPhase.CombatPlay
                && phase != CombatWindowPhase.CombatTransition) {
                return;
            }
            if (_count < _buffer.Length) {
                _buffer[_count].FrameIndex = frameIndex;
                _buffer[_count].SinceInitMs = sinceInitMs;
                _buffer[_count].FrameMs = frameMs;
                _buffer[_count].CombatToken = combatToken;
                _buffer[_count].Phase = (byte)phase;
                _buffer[_count].CardPlays = cardPlays;
                _buffer[_count].CardDraws = cardDraws;
                _buffer[_count].HasSyncPreload = hasSyncPreload ? (byte)1 : (byte)0;
                _buffer[_count].PlayedCardId = playedCardId;
                _count++;
            } else {
                _dropped++;
            }
        }

        public bool FlushToFile(out string errorMessage) {
            errorMessage = null;
            if (!_isEnabled) {
                errorMessage = "disabled";
                return false;
            }
            if (_flushed) return true;

            try {
                string parent = Path.GetDirectoryName(_outputPath);
                if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent)) {
                    Directory.CreateDirectory(parent);
                }

                UTF8Encoding utf8NoBom = new UTF8Encoding(false);
                using (FileStream fs = new FileStream(_outputPath, FileMode.Create, FileAccess.Write, FileShare.Read))
                using (StreamWriter sw = new StreamWriter(fs, utf8NoBom)) {
                    sw.WriteLine("frame_index,since_init_ms,frame_ms,combat_token,phase,card_plays,card_draws,has_sync_preload,played_card_id");
                    StringBuilder sb = new StringBuilder(128);
                    for (int i = 0; i < _count; i++) {
                        CombatFrameRecord r = _buffer[i];
                        sb.Clear();
                        sb.Append(r.FrameIndex).Append(',');
                        sb.Append(r.SinceInitMs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
                        sb.Append(r.FrameMs.ToString("F4", CultureInfo.InvariantCulture)).Append(',');
                        sb.Append(r.CombatToken).Append(',');
                        sb.Append(FormatPhase((CombatWindowPhase)r.Phase)).Append(',');
                        sb.Append(r.CardPlays).Append(',');
                        sb.Append(r.CardDraws).Append(',');
                        sb.Append(r.HasSyncPreload).Append(',');
                        string safeId = SanitizeCsvToken(r.PlayedCardId);
                        if (!string.IsNullOrEmpty(safeId)) sb.Append(safeId);
                        sw.WriteLine(sb.ToString());
                    }
                    sw.Flush();
                }

                _flushed = true;
                return true;
            } catch (Exception ex) {
                errorMessage = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static string SanitizeCsvToken(string val) {
            if (string.IsNullOrEmpty(val)) return "";
            for (int i = 0; i < val.Length; i++) {
                char c = val[i];
                if (c == ',' || c == '\r' || c == '\n' || c == '"') {
                    StringBuilder sb = new StringBuilder(val.Length);
                    for (int j = 0; j < val.Length; j++) {
                        char ch = val[j];
                        if (ch == ',' || ch == '\r' || ch == '\n' || ch == '"') sb.Append('_');
                        else sb.Append(ch);
                    }
                    return sb.ToString();
                }
            }
            return val;
        }

        private static string FormatPhase(CombatWindowPhase phase) {
            if (phase == CombatWindowPhase.CombatSetup) return "CombatSetup";
            if (phase == CombatWindowPhase.CombatPlay) return "CombatPlay";
            if (phase == CombatWindowPhase.CombatTransition) return "CombatTransition";
            return "Unknown";
        }
    }
}
