using System.Globalization;
using System.Text;

namespace Sts2PerfCompatFix {
    internal struct SaveStageSnapshot {
        public long ToSaveCalls;
        public long ToSaveTicks;
        public long ToSaveAllocBytes;
        public long RunSaveSyncCalls;
        public long RunSaveSyncTicks;
        public long RunSaveSyncAllocBytes;
        public long RunSaveTaskStarted;
        public long RunSaveTaskCompletedOk;
        public long RunSaveTaskFaulted;
        public long RunSaveTaskCanceled;
        public long RunSaveTaskWallTicks;
        public long ProgSaveCalls;
        public long ProgSaveTicks;
        public long ProgSaveAllocBytes;
        public long CloudWriteCalls;
        public long CloudWriteTicks;
        public long CloudWriteBytes;
        public long SteamWriteCalls;
        public long SteamWriteTicks;
        public long SteamWriteBytes;
        public long LocalLogicalWriteCalls;
        public long LocalLogicalWriteTicks;
        public long LocalLogicalWriteBytes;
        public long LocalLogicalMainCalls;
        public long LocalLogicalMainTicks;
        public long LocalLogicalBgCalls;
        public long LocalLogicalBgTicks;
        public long LocalStoreBufferCalls;
        public long LocalStoreBufferTicks;
        public long LocalStoreBufferBytes;
        public long LocalBackupCalls;
        public long LocalBackupTicks;
        public long LocalFsyncCalls;
        public long LocalFsyncTicks;
        public long LocalRenameCalls;
        public long LocalRenameTicks;

        public long RunSaveTaskPending {
            get {
                long terminal = RunSaveTaskCompletedOk + RunSaveTaskFaulted + RunSaveTaskCanceled;
                return RunSaveTaskStarted > terminal ? (RunSaveTaskStarted - terminal) : 0L;
            }
        }
    }

    internal sealed class SaveStageStats {
        private readonly object _sync = new object();
        private readonly double _ticksToMs;

        private SaveStageSnapshot _cum;
        private long _frameToSaveTicks;
        private long _frameRunSaveSyncTicks;
        private long _frameCloudWriteTicks;
        private long _frameCloudWriteBytes;
        private long _frameSteamWriteTicks;
        private long _frameSteamWriteBytes;
        private long _frameLocalLogicalWriteTicks;
        private long _frameLocalLogicalWriteBytes;

        public SaveStageStats(long stopwatchFrequency) {
            long freq = stopwatchFrequency > 0L ? stopwatchFrequency : 10000000L;
            _ticksToMs = 1000.0 / (double)freq;
        }

        public void RecordToSave(long ticks, long allocBytes) {
            if (ticks < 0L) ticks = 0L;
            if (allocBytes < 0L) allocBytes = 0L;
            lock (_sync) {
                _cum.ToSaveCalls++;
                _cum.ToSaveTicks += ticks;
                _cum.ToSaveAllocBytes += allocBytes;
                _frameToSaveTicks += ticks;
            }
        }

        public void RecordRunSaveSyncPrologue(long ticks, long allocBytes) {
            if (ticks < 0L) ticks = 0L;
            if (allocBytes < 0L) allocBytes = 0L;
            lock (_sync) {
                _cum.RunSaveSyncCalls++;
                _cum.RunSaveSyncTicks += ticks;
                _cum.RunSaveSyncAllocBytes += allocBytes;
                _frameRunSaveSyncTicks += ticks;
            }
        }

        public void RecordRunSaveTaskStarted() {
            lock (_sync) {
                _cum.RunSaveTaskStarted++;
            }
        }

        public void RecordRunSaveTaskCompletedOk(long wallTicks) {
            if (wallTicks < 0L) wallTicks = 0L;
            lock (_sync) {
                _cum.RunSaveTaskCompletedOk++;
                _cum.RunSaveTaskWallTicks += wallTicks;
            }
        }

        public void RecordRunSaveTaskFaulted(long wallTicks) {
            if (wallTicks < 0L) wallTicks = 0L;
            lock (_sync) {
                _cum.RunSaveTaskFaulted++;
                _cum.RunSaveTaskWallTicks += wallTicks;
            }
        }

        public void RecordRunSaveTaskCanceled(long wallTicks) {
            if (wallTicks < 0L) wallTicks = 0L;
            lock (_sync) {
                _cum.RunSaveTaskCanceled++;
                _cum.RunSaveTaskWallTicks += wallTicks;
            }
        }

        public void RecordRunSaveTaskSyncFaulted(long syncTicks) {
            if (syncTicks < 0L) syncTicks = 0L;
            lock (_sync) {
                _cum.RunSaveTaskStarted++;
                _cum.RunSaveTaskFaulted++;
                _cum.RunSaveTaskWallTicks += syncTicks;
            }
        }

        public void RecordProgSave(long ticks, long allocBytes) {
            if (ticks < 0L) ticks = 0L;
            if (allocBytes < 0L) allocBytes = 0L;
            lock (_sync) {
                _cum.ProgSaveCalls++;
                _cum.ProgSaveTicks += ticks;
                _cum.ProgSaveAllocBytes += allocBytes;
            }
        }

        public void RecordCloudWrite(long ticks, long bytes) {
            if (ticks < 0L) ticks = 0L;
            if (bytes < 0L) bytes = 0L;
            lock (_sync) {
                _cum.CloudWriteCalls++;
                _cum.CloudWriteTicks += ticks;
                _cum.CloudWriteBytes += bytes;
                _frameCloudWriteTicks += ticks;
                _frameCloudWriteBytes += bytes;
            }
        }

        public void RecordSteamWrite(long ticks, long bytes) {
            if (ticks < 0L) ticks = 0L;
            if (bytes < 0L) bytes = 0L;
            lock (_sync) {
                _cum.SteamWriteCalls++;
                _cum.SteamWriteTicks += ticks;
                _cum.SteamWriteBytes += bytes;
                _frameSteamWriteTicks += ticks;
                _frameSteamWriteBytes += bytes;
            }
        }

        public void RecordLocalLogicalWrite(long ticks, long bytes, bool isMainThread) {
            if (ticks < 0L) ticks = 0L;
            if (bytes < 0L) bytes = 0L;
            lock (_sync) {
                _cum.LocalLogicalWriteCalls++;
                _cum.LocalLogicalWriteTicks += ticks;
                _cum.LocalLogicalWriteBytes += bytes;
                if (isMainThread) {
                    _cum.LocalLogicalMainCalls++;
                    _cum.LocalLogicalMainTicks += ticks;
                    _frameLocalLogicalWriteTicks += ticks;
                    _frameLocalLogicalWriteBytes += bytes;
                } else {
                    _cum.LocalLogicalBgCalls++;
                    _cum.LocalLogicalBgTicks += ticks;
                }
            }
        }

        public void RecordLocalStoreBuffer(long ticks, long bytes) {
            if (ticks < 0L) ticks = 0L;
            if (bytes < 0L) bytes = 0L;
            lock (_sync) {
                _cum.LocalStoreBufferCalls++;
                _cum.LocalStoreBufferTicks += ticks;
                _cum.LocalStoreBufferBytes += bytes;
            }
        }

        public void RecordLocalBackup(long ticks) {
            if (ticks < 0L) ticks = 0L;
            lock (_sync) {
                _cum.LocalBackupCalls++;
                _cum.LocalBackupTicks += ticks;
            }
        }

        public void RecordLocalFsync(long ticks) {
            if (ticks < 0L) ticks = 0L;
            lock (_sync) {
                _cum.LocalFsyncCalls++;
                _cum.LocalFsyncTicks += ticks;
            }
        }

        public void RecordLocalRename(long ticks) {
            if (ticks < 0L) ticks = 0L;
            lock (_sync) {
                _cum.LocalRenameCalls++;
                _cum.LocalRenameTicks += ticks;
            }
        }

        public void DrainFrameBreakdown(
            out double toSaveMs,
            out double runSaveSyncMs,
            out double cloudMs,
            out long cloudBytes,
            out double steamMs,
            out long steamBytes,
            out double localMs,
            out long localBytes
        ) {
            lock (_sync) {
                toSaveMs = _frameToSaveTicks * _ticksToMs;
                runSaveSyncMs = _frameRunSaveSyncTicks * _ticksToMs;
                cloudMs = _frameCloudWriteTicks * _ticksToMs;
                cloudBytes = _frameCloudWriteBytes;
                steamMs = _frameSteamWriteTicks * _ticksToMs;
                steamBytes = _frameSteamWriteBytes;
                localMs = _frameLocalLogicalWriteTicks * _ticksToMs;
                localBytes = _frameLocalLogicalWriteBytes;
                _frameToSaveTicks = 0L;
                _frameRunSaveSyncTicks = 0L;
                _frameCloudWriteTicks = 0L;
                _frameCloudWriteBytes = 0L;
                _frameSteamWriteTicks = 0L;
                _frameSteamWriteBytes = 0L;
                _frameLocalLogicalWriteTicks = 0L;
                _frameLocalLogicalWriteBytes = 0L;
            }
        }

        public SaveStageSnapshot GetCumulativeSnapshot() {
            lock (_sync) {
                return _cum;
            }
        }

        internal void ResetForTest() {
            lock (_sync) {
                _cum = default(SaveStageSnapshot);
                _frameToSaveTicks = 0L;
                _frameRunSaveSyncTicks = 0L;
                _frameCloudWriteTicks = 0L;
                _frameCloudWriteBytes = 0L;
                _frameSteamWriteTicks = 0L;
                _frameSteamWriteBytes = 0L;
                _frameLocalLogicalWriteTicks = 0L;
                _frameLocalLogicalWriteBytes = 0L;
            }
        }

        public string FormatSummary() {
            SaveStageSnapshot s = GetCumulativeSnapshot();
            StringBuilder sb = new StringBuilder(384);
            sb.Append("SaveSplit[incl](ToSave=").Append((s.ToSaveTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/x").Append(s.ToSaveCalls).Append('/').Append(s.ToSaveAllocBytes / 1024L).Append("KB");
            sb.Append(",RunSync=").Append((s.RunSaveSyncTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/x").Append(s.RunSaveSyncCalls).Append('/').Append(s.RunSaveSyncAllocBytes / 1024L).Append("KB");
            sb.Append(",RunTask=").Append((s.RunSaveTaskWallTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms(start=").Append(s.RunSaveTaskStarted)
              .Append(",ok=").Append(s.RunSaveTaskCompletedOk)
              .Append(",flt=").Append(s.RunSaveTaskFaulted)
              .Append(",cnc=").Append(s.RunSaveTaskCanceled)
              .Append(",pend=").Append(s.RunSaveTaskPending).Append(')');
            sb.Append(",Prog=").Append((s.ProgSaveTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/x").Append(s.ProgSaveCalls);
            sb.Append(",CloudW[incl]=").Append((s.CloudWriteTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/").Append(s.CloudWriteBytes / 1024L).Append("KB/x").Append(s.CloudWriteCalls);
            sb.Append(",SteamW=").Append((s.SteamWriteTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/").Append(s.SteamWriteBytes / 1024L).Append("KB/x").Append(s.SteamWriteCalls);
            sb.Append(",LocalW[logical,incl]=").Append((s.LocalLogicalWriteTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/").Append(s.LocalLogicalWriteBytes / 1024L).Append("KB/x").Append(s.LocalLogicalWriteCalls)
              .Append("(main=").Append((s.LocalLogicalMainTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture)).Append("ms/x").Append(s.LocalLogicalMainCalls)
              .Append(",bg=").Append((s.LocalLogicalBgTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture)).Append("ms/x").Append(s.LocalLogicalBgCalls).Append(')');
            sb.Append(",LocalLeaf(Buf=").Append((s.LocalStoreBufferTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append("ms/").Append(s.LocalStoreBufferBytes / 1024L).Append("KB/x").Append(s.LocalStoreBufferCalls)
              .Append(",Backup[incl]=").Append((s.LocalBackupTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture)).Append("ms/x").Append(s.LocalBackupCalls)
              .Append(",Fsync=").Append((s.LocalFsyncTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture)).Append("ms/x").Append(s.LocalFsyncCalls)
              .Append(",Rename=").Append((s.LocalRenameTicks * _ticksToMs).ToString("F1", CultureInfo.InvariantCulture)).Append("ms/x").Append(s.LocalRenameCalls)
              .Append("))");
            return sb.ToString();
        }
    }
}
