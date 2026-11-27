using System.Diagnostics;
using System.Threading;

namespace Sts2PerfCompatFix {
    internal static class MainThreadFrameClock {
        public static readonly long InitTicks = Stopwatch.GetTimestamp();
        public static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

        private static int _attached;
        private static int _mainThreadId;

        public static bool IsAttached {
            get { return Volatile.Read(ref _attached) != 0; }
        }

        public static int MainThreadId {
            get { return Volatile.Read(ref _mainThreadId); }
            set { Volatile.Write(ref _mainThreadId, value); }
        }

        public static bool IsReadyOnCurrentThread {
            get {
                return Volatile.Read(ref _attached) != 0
                    && Thread.CurrentThread.ManagedThreadId == Volatile.Read(ref _mainThreadId);
            }
        }

        public static void Attach(int mainThreadId) {
            Volatile.Write(ref _mainThreadId, mainThreadId);
            Volatile.Write(ref _attached, 1);
        }

        public static void AdvanceFrame(int currentThreadId) {
            Volatile.Write(ref _mainThreadId, currentThreadId);
            Volatile.Write(ref _attached, 1);
        }

        public static void ResetForTest() {
            Volatile.Write(ref _attached, 0);
            Volatile.Write(ref _mainThreadId, 0);
        }
    }
}
