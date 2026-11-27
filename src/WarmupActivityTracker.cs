using System.Threading;
using System.Threading.Tasks;

namespace Sts2PerfCompatFix {
    /// <summary>
    /// Tracks full synchronous + asynchronous lifecycle of asset preloading and save tasks
    /// independently of optional VanillaTelemetry hooks (N03). Fail-closed when trackers are not ready.
    /// </summary>
    internal sealed class WarmupActivityTracker {
        private int _preloadTrackerReady;
        private int _saveTrackerReady;

        private int _syncPreloadDepth;
        private int _activeAsyncPreloadSessions;
        private int _syncSaveDepth;
        private int _activeAsyncSaveTasks;

        public bool IsTrackersReady {
            get {
                return Volatile.Read(ref _preloadTrackerReady) != 0 &&
                       Volatile.Read(ref _saveTrackerReady) != 0;
            }
        }

        public int ActivePreloadCount {
            get {
                return Volatile.Read(ref _syncPreloadDepth) + Volatile.Read(ref _activeAsyncPreloadSessions);
            }
        }

        public int ActiveSaveCount {
            get {
                return Volatile.Read(ref _syncSaveDepth) + Volatile.Read(ref _activeAsyncSaveTasks);
            }
        }

        public void SetPreloadTrackerReady(bool ready) {
            Volatile.Write(ref _preloadTrackerReady, ready ? 1 : 0);
        }

        public void SetSaveTrackerReady(bool ready) {
            Volatile.Write(ref _saveTrackerReady, ready ? 1 : 0);
        }

        public void EnterSyncPreload() {
            Interlocked.Increment(ref _syncPreloadDepth);
        }

        public void ExitSyncPreload() {
            int val = Interlocked.Decrement(ref _syncPreloadDepth);
            if (val < 0) Interlocked.Exchange(ref _syncPreloadDepth, 0);
        }

        public void TrackPreloadTask(Task task) {
            if (task == null || task.IsCompleted) return;
            Interlocked.Increment(ref _activeAsyncPreloadSessions);
            task.ContinueWith(
                delegate {
                    int val = Interlocked.Decrement(ref _activeAsyncPreloadSessions);
                    if (val < 0) Interlocked.Exchange(ref _activeAsyncPreloadSessions, 0);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }

        public void EnterSyncSave() {
            Interlocked.Increment(ref _syncSaveDepth);
        }

        public void ExitSyncSave() {
            int val = Interlocked.Decrement(ref _syncSaveDepth);
            if (val < 0) Interlocked.Exchange(ref _syncSaveDepth, 0);
        }

        public void TrackSaveTask(Task task) {
            if (task == null || task.IsCompleted) return;
            Interlocked.Increment(ref _activeAsyncSaveTasks);
            task.ContinueWith(
                delegate {
                    int val = Interlocked.Decrement(ref _activeAsyncSaveTasks);
                    if (val < 0) Interlocked.Exchange(ref _activeAsyncSaveTasks, 0);
                },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }

        public bool IsSafeToWarm(bool hasPositiveIdleHostState) {
            if (!IsTrackersReady) return false;
            if (!hasPositiveIdleHostState) return false;
            return ActivePreloadCount == 0 && ActiveSaveCount == 0;
        }
    }
}
