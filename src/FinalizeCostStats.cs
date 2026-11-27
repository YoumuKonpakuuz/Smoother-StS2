using System.Globalization;
using System.Text;

namespace Sts2PerfCompatFix {
    internal struct FinalizeBucketSnapshot {
        public long Calls;
        public long EmptyCalls;
        public long NonEmptyCalls;
        public long IncompleteCalls;
        public long UnsplitNonEmptyCalls;

        public long Items;
        public long CallTotalTicks;
        public long MaxCallTicks;
        public long SlowCallOver3Ms;
        public long B0, B1, B2, B3, B4, B5; // Call durations: <0.1, 0.1-0.5, 0.5-1, 1-3, 3-10, >=10ms

        public long ItemGetSamples;
        public long ItemGetTicks;
        public long ItemGetMaxTicks;
        public long ItemGetOver3MsCount;

        public long ItemAddSamples;
        public long ItemAddTicks;
        public long ItemAddMaxTicks;
        public long ItemAddOver3MsCount;

        public long OtherOrUnsplitTicks;
        public long EmptyCallTicks;

        public long OtherSessionAddCalls;
        public long OtherSessionAddTicks;
        public long OtherSessionAddMaxTicks;
    }

    internal sealed class FinalizeCostStats {
        private readonly object _sync = new object();
        private readonly double _ticksToMs;

        private FinalizeBucketSnapshot _snap;

        public FinalizeCostStats(long stopwatchFrequency) {
            long freq = stopwatchFrequency > 0L ? stopwatchFrequency : 10000000L;
            _ticksToMs = 1000.0 / (double)freq;
        }

        public void RecordItemSample(long getTicks, bool hasGetMeasured, long addCacheTicks, bool hasAddMeasured) {
            if (getTicks < 0L) getTicks = 0L;
            if (addCacheTicks < 0L) addCacheTicks = 0L;

            double getMs = getTicks * _ticksToMs;
            double addMs = addCacheTicks * _ticksToMs;

            lock (_sync) {
                if (hasGetMeasured) {
                    _snap.ItemGetSamples++;
                    _snap.ItemGetTicks += getTicks;
                    if (getTicks > _snap.ItemGetMaxTicks) _snap.ItemGetMaxTicks = getTicks;
                    if (getMs >= 3.0) _snap.ItemGetOver3MsCount++;
                }
                if (hasAddMeasured) {
                    _snap.ItemAddSamples++;
                    _snap.ItemAddTicks += addCacheTicks;
                    if (addCacheTicks > _snap.ItemAddMaxTicks) _snap.ItemAddMaxTicks = addCacheTicks;
                    if (addMs >= 3.0) _snap.ItemAddOver3MsCount++;
                }
            }
        }

        public void RecordOtherSessionAddSample(long addCacheTicks) {
            if (addCacheTicks < 0L) addCacheTicks = 0L;
            lock (_sync) {
                _snap.OtherSessionAddCalls++;
                _snap.OtherSessionAddTicks += addCacheTicks;
                if (addCacheTicks > _snap.OtherSessionAddMaxTicks) {
                    _snap.OtherSessionAddMaxTicks = addCacheTicks;
                }
            }
        }

        public void RecordCallSummary(
            int itemCount,
            long callTotalTicks,
            long measuredGetTicksInCall,
            bool hasGetProbeInCall,
            long measuredAddTicksInCall,
            bool incomplete
        ) {
            if (itemCount < 0) itemCount = 0;
            if (callTotalTicks < 0L) callTotalTicks = 0L;
            if (measuredGetTicksInCall < 0L) measuredGetTicksInCall = 0L;
            if (measuredAddTicksInCall < 0L) measuredAddTicksInCall = 0L;

            long accounted = (hasGetProbeInCall ? measuredGetTicksInCall : 0L) + measuredAddTicksInCall;
            long residual = callTotalTicks > accounted ? (callTotalTicks - accounted) : 0L;
            double callMs = callTotalTicks * _ticksToMs;

            lock (_sync) {
                _snap.Calls++;
                if (itemCount == 0) {
                    _snap.EmptyCalls++;
                    _snap.EmptyCallTicks += callTotalTicks;
                } else {
                    _snap.NonEmptyCalls++;
                    if (!hasGetProbeInCall) {
                        _snap.UnsplitNonEmptyCalls++;
                    }
                }
                if (incomplete) {
                    _snap.IncompleteCalls++;
                }

                _snap.Items += itemCount;
                _snap.CallTotalTicks += callTotalTicks;
                if (callTotalTicks > _snap.MaxCallTicks) _snap.MaxCallTicks = callTotalTicks;
                _snap.OtherOrUnsplitTicks += residual;

                if (callMs >= 3.0) _snap.SlowCallOver3Ms++;

                if (callMs < 0.1) _snap.B0++;
                else if (callMs < 0.5) _snap.B1++;
                else if (callMs < 1.0) _snap.B2++;
                else if (callMs < 3.0) _snap.B3++;
                else if (callMs < 10.0) _snap.B4++;
                else _snap.B5++;
            }
        }

        public FinalizeBucketSnapshot GetSnapshot() {
            lock (_sync) {
                return _snap;
            }
        }

        internal void ResetForTest() {
            lock (_sync) {
                _snap = default(FinalizeBucketSnapshot);
            }
        }

        public string FormatSummary() {
            FinalizeBucketSnapshot s = GetSnapshot();
            StringBuilder sb = new StringBuilder(280);
            sb.Append("FinAll(Calls=").Append(s.Calls)
              .Append("[e=").Append(s.EmptyCalls)
              .Append(",ne=").Append(s.NonEmptyCalls)
              .Append(",inc=").Append(s.IncompleteCalls).Append(']');
            sb.Append(",CallTot=").Append((s.CallTotalTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture)).Append("ms");
            sb.Append(",CallMax=").Append((s.MaxCallTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture)).Append("ms");
            sb.Append(",CallSlow3ms=").Append(s.SlowCallOver3Ms);
            sb.Append(",CallBins=[").Append(s.B0).Append(',').Append(s.B1).Append(',').Append(s.B2)
              .Append(',').Append(s.B3).Append(',').Append(s.B4).Append(',').Append(s.B5).Append(']');
            sb.Append(",Items=").Append(s.Items);

            if (s.ItemGetSamples > 0L) {
                sb.Append(",ItemGet=").Append((s.ItemGetTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture))
                  .Append("ms/max").Append((s.ItemGetMaxTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture))
                  .Append("ms/n=").Append(s.ItemGetSamples);
                if (s.ItemGetOver3MsCount > 0L) sb.Append("(>3ms=").Append(s.ItemGetOver3MsCount).Append(')');
            } else if (s.Items > 0L) {
                sb.Append(",ItemGet=unsplit");
            } else {
                sb.Append(",ItemGet=0.00ms/max0.00ms/n=0");
            }

            if (s.ItemAddSamples > 0L) {
                sb.Append(",ItemAddC=").Append((s.ItemAddTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture))
                  .Append("ms/max").Append((s.ItemAddMaxTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture))
                  .Append("ms/n=").Append(s.ItemAddSamples);
                if (s.ItemAddOver3MsCount > 0L) sb.Append("(>3ms=").Append(s.ItemAddOver3MsCount).Append(')');
            } else if (s.Items > 0L) {
                sb.Append(",ItemAddC=unsplit");
            } else {
                sb.Append(",ItemAddC=0.00ms/max0.00ms/n=0");
            }

            sb.Append(",OtherOrUnsplit=").Append((s.OtherOrUnsplitTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture))
              .Append("ms(empty=").Append((s.EmptyCallTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture)).Append("ms");
            if (s.UnsplitNonEmptyCalls > 0L) {
                sb.Append(",unsplitCalls=").Append(s.UnsplitNonEmptyCalls);
            }
            sb.Append(')');
            sb.Append(",OtherAddC=").Append((s.OtherSessionAddTicks * _ticksToMs).ToString("F2", CultureInfo.InvariantCulture))
              .Append("ms/n=").Append(s.OtherSessionAddCalls).Append(')');
            return sb.ToString();
        }
    }
}
