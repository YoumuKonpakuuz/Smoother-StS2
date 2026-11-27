using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Sts2PerfCompatFix {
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
