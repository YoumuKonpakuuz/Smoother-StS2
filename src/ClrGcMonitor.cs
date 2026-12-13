using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;

namespace Sts2PerfCompatFix {
    internal struct ClrGcFrameSnapshot {
        public bool Active;
        public long Pause100Ns;
        public int PauseCount;
        public long MaxSinglePause100Ns;
        public int Gen0Starts;
        public int Gen1Starts;
        public int Gen2Starts;
        public int InducedStarts;
        public int ApiInducedStarts;
        public int LowMemStarts;
        public int LastReason;
        public bool HasLastReason;
        public int ActiveSuspendDepth;
    }

    internal struct ClrGcCumulativeSnapshot {
        public bool Active;
        public long CumPause100Ns;
        public long CumPauseCount;
        public long CumMaxPause100Ns;
        public long CumGen0Starts;
        public long CumGen1Starts;
        public long CumGen2Starts;
        public long CumInducedStarts;
        public long CumApiInducedStarts;
        public long CumLowMemStarts;
    }

    internal sealed class ClrGcMonitor : EventListener {
        public const double HundredNsToMs = 1.0 / 10000.0;
        private const string DotNetRuntimeSourceName = "Microsoft-Windows-DotNETRuntime";
        private const EventKeywords GcKeyword = (EventKeywords)0x1;

        private const int EventIdGcStartV2 = 1;
        private const int EventIdGcEndV1 = 2;
        private const int EventIdGcRestartEeEndV1 = 3;
        private const int EventIdGcSuspendEeBeginV1 = 9;

        private readonly object _sync = new object();
        private bool _subscribed;
        private bool _disposed;

        private int _suspendDepth;
        private bool _gcSuspension;
        private long _suspendStart100Ns;

        private long _accPause100Ns;
        private int _accPauseCount;
        private long _accMaxSinglePause100Ns;
        private int _accGen0Starts;
        private int _accGen1Starts;
        private int _accGen2Starts;
        private int _accInducedStarts;
        private int _accApiInducedStarts;
        private int _accLowMemStarts;
        private int _accLastReason;
        private bool _accHasLastReason;

        private long _cumPause100Ns;
        private long _cumPauseCount;
        private long _cumMaxPause100Ns;
        private long _cumGen0Starts;
        private long _cumGen1Starts;
        private long _cumGen2Starts;
        private long _cumInducedStarts;
        private long _cumApiInducedStarts;
        private long _cumLowMemStarts;

        public bool IsSubscribed {
            get {
                lock (_sync) {
                    return _subscribed && !_disposed;
                }
            }
        }

        protected override void OnEventSourceCreated(EventSource eventSource) {
            if (eventSource == null || eventSource.Name != DotNetRuntimeSourceName) return;
            lock (_sync) {
                if (_disposed) return;
                try {
                    EnableEvents(eventSource, EventLevel.Informational, GcKeyword);
                    _subscribed = true;
                } catch {
                    _subscribed = false;
                }
            }
        }

        // CoreCLR SUSPEND_FOR_GC and SUSPEND_FOR_GC_PREP. EventPipe's sampler also
        // suspends the runtime (SuspendOther), which must not count as a GC pause.
        internal static bool IsGcSuspension(int reason) {
            return reason == 1 || reason == 6;
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) {
            if (eventData == null) return;
            int id = eventData.EventId;
            if (id != EventIdGcSuspendEeBeginV1 && id != EventIdGcRestartEeEndV1 && id != EventIdGcStartV2 && id != EventIdGcEndV1) {
                return;
            }

            long event100Ns = eventData.TimeStamp.Ticks;
            lock (_sync) {
                if (_disposed) return;
                if (id == EventIdGcSuspendEeBeginV1) {
                    if (_suspendDepth == 0) {
                        _gcSuspension = IsGcSuspension(ReadPayloadInt(eventData, 0, -1));
                        _suspendStart100Ns = event100Ns;
                    }
                    _suspendDepth++;
                } else if (id == EventIdGcRestartEeEndV1) {
                    if (_suspendDepth > 0) {
                        _suspendDepth--;
                        if (_suspendDepth == 0 && _gcSuspension) {
                            long dt = event100Ns - _suspendStart100Ns;
                            if (dt < 0L) dt = 0L;
                            _accPause100Ns += dt;
                            _accPauseCount++;
                            if (dt > _accMaxSinglePause100Ns) _accMaxSinglePause100Ns = dt;
                            _cumPause100Ns += dt;
                            _cumPauseCount++;
                            if (dt > _cumMaxPause100Ns) _cumMaxPause100Ns = dt;
                        }
                    }
                } else if (id == EventIdGcStartV2) {
                    int depth = ReadPayloadInt(eventData, 1, -1);
                    int reason = ReadPayloadInt(eventData, 2, -1);
                    if (depth == 0) {
                        _accGen0Starts++;
                        _cumGen0Starts++;
                    } else if (depth == 1) {
                        _accGen1Starts++;
                        _cumGen1Starts++;
                    } else if (depth >= 2) {
                        _accGen2Starts++;
                        _cumGen2Starts++;
                    }

                    if (reason >= 0) {
                        _accLastReason = reason;
                        _accHasLastReason = true;
                        if (IsApiInducedReason(reason)) {
                            _accApiInducedStarts++;
                            _cumApiInducedStarts++;
                            _accInducedStarts++;
                            _cumInducedStarts++;
                        } else if (IsLowMemReason(reason)) {
                            _accLowMemStarts++;
                            _cumLowMemStarts++;
                            _accInducedStarts++;
                            _cumInducedStarts++;
                        }
                    }
                }
            }
        }

        public ClrGcFrameSnapshot DrainFrame() {
            lock (_sync) {
                ClrGcFrameSnapshot snap = new ClrGcFrameSnapshot {
                    Active = _subscribed && !_disposed,
                    Pause100Ns = _accPause100Ns,
                    PauseCount = _accPauseCount,
                    MaxSinglePause100Ns = _accMaxSinglePause100Ns,
                    Gen0Starts = _accGen0Starts,
                    Gen1Starts = _accGen1Starts,
                    Gen2Starts = _accGen2Starts,
                    InducedStarts = _accInducedStarts,
                    ApiInducedStarts = _accApiInducedStarts,
                    LowMemStarts = _accLowMemStarts,
                    LastReason = _accLastReason,
                    HasLastReason = _accHasLastReason,
                    ActiveSuspendDepth = _suspendDepth
                };
                _accPause100Ns = 0L;
                _accPauseCount = 0;
                _accMaxSinglePause100Ns = 0L;
                _accGen0Starts = 0;
                _accGen1Starts = 0;
                _accGen2Starts = 0;
                _accInducedStarts = 0;
                _accApiInducedStarts = 0;
                _accLowMemStarts = 0;
                _accLastReason = 0;
                _accHasLastReason = false;
                return snap;
            }
        }

        public ClrGcCumulativeSnapshot GetCumulativeSnapshot() {
            lock (_sync) {
                return new ClrGcCumulativeSnapshot {
                    Active = _subscribed && !_disposed,
                    CumPause100Ns = _cumPause100Ns,
                    CumPauseCount = _cumPauseCount,
                    CumMaxPause100Ns = _cumMaxPause100Ns,
                    CumGen0Starts = _cumGen0Starts,
                    CumGen1Starts = _cumGen1Starts,
                    CumGen2Starts = _cumGen2Starts,
                    CumInducedStarts = _cumInducedStarts,
                    CumApiInducedStarts = _cumApiInducedStarts,
                    CumLowMemStarts = _cumLowMemStarts
                };
            }
        }

        public override void Dispose() {
            lock (_sync) {
                _disposed = true;
                _subscribed = false;
            }
            base.Dispose();
        }

        public static bool IsApiInducedReason(int reason) {
            return reason == 1 || reason == 7 || reason == 10 || reason == 17;
        }

        public static bool IsLowMemReason(int reason) {
            return reason == 2 || reason == 9 || reason == 11 || reason == 13;
        }

        public static bool IsInducedReason(int reason) {
            return IsApiInducedReason(reason) || IsLowMemReason(reason);
        }

        public static string FormatReasonName(int reason) {
            switch (reason) {
                case 0: return "AllocSmall";
                case 1: return "Induced";
                case 2: return "LowMem";
                case 3: return "Empty";
                case 4: return "AllocLarge";
                case 5: return "OOS_SOH";
                case 6: return "OOS_LOH";
                case 7: return "InducedNF";
                case 8: return "Internal";
                case 9: return "LowMemBlocking";
                case 10: return "InducedCompact";
                case 11: return "LowMemHost";
                case 12: return "PMFullGC";
                case 13: return "LowMemHostBlocking";
                case 14: return "BgcTuningSOH";
                case 15: return "BgcTuningLOH";
                case 16: return "BgcStepping";
                case 17: return "InducedAggressive";
                default: return "Unknown(" + reason + ")";
            }
        }

        private static int ReadPayloadInt(EventWrittenEventArgs data, int index, int fallback) {
            if (data == null || data.Payload == null || index < 0 || index >= data.Payload.Count) return fallback;
            object val = data.Payload[index];
            if (val is int) return (int)val;
            if (val is uint) return unchecked((int)(uint)val);
            if (val is byte) return (int)(byte)val;
            if (val is short) return (int)(short)val;
            if (val is ushort) return (int)(ushort)val;
            if (val is long) return unchecked((int)(long)val);
            return fallback;
        }
    }
}
