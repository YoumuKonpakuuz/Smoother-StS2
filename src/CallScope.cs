using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace Sts2PerfCompatFix {
    internal struct CallScope {
        public bool Entered;
        public bool IsTopLevel;
        public long StartTicks;
        public long StartAllocBytes;
    }

    internal static class DepthTracker {
        public static CallScope EnterMainThread(ref int depth, int mainThreadId, bool trackAlloc) {
            CallScope s = new CallScope();
            if (Thread.CurrentThread.ManagedThreadId != mainThreadId) {
                return s;
            }
            s.Entered = true;
            s.IsTopLevel = (depth == 0);
            depth++;
            if (s.IsTopLevel) {
                s.StartTicks = Stopwatch.GetTimestamp();
                s.StartAllocBytes = trackAlloc ? GC.GetAllocatedBytesForCurrentThread() : 0L;
            }
            return s;
        }

        public static CallScope EnterSimpleMainThread(int mainThreadId) {
            if (Thread.CurrentThread.ManagedThreadId != mainThreadId) {
                return default(CallScope);
            }
            return new CallScope {
                Entered = true,
                IsTopLevel = true,
                StartTicks = Stopwatch.GetTimestamp()
            };
        }

        public static CallScope EnterSimpleAnyThread() {
            return new CallScope {
                Entered = true,
                IsTopLevel = true,
                StartTicks = Stopwatch.GetTimestamp()
            };
        }

        public static bool ExitInFinalizer(ref CallScope scope, ref int depth, bool trackAlloc, out long elapsedTicks, out long allocDelta) {
            elapsedTicks = 0L;
            allocDelta = 0L;
            if (!scope.Entered) {
                return false;
            }
            scope.Entered = false;
            if (depth > 0) {
                depth--;
            }
            if (scope.IsTopLevel && scope.StartTicks != 0L) {
                long now = Stopwatch.GetTimestamp();
                elapsedTicks = now >= scope.StartTicks ? (now - scope.StartTicks) : 0L;
                if (trackAlloc) {
                    long curAlloc = GC.GetAllocatedBytesForCurrentThread();
                    allocDelta = curAlloc >= scope.StartAllocBytes ? (curAlloc - scope.StartAllocBytes) : 0L;
                }
            }
            return scope.IsTopLevel;
        }

        public static bool ExitSimple(ref CallScope scope, bool requireMainThread, int mainThreadId, out long elapsedTicks) {
            elapsedTicks = 0L;
            if (!scope.Entered) {
                return false;
            }
            scope.Entered = false;
            if (requireMainThread && Thread.CurrentThread.ManagedThreadId != mainThreadId) {
                return false;
            }
            long now = Stopwatch.GetTimestamp();
            elapsedTicks = now >= scope.StartTicks ? (now - scope.StartTicks) : 0L;
            return true;
        }
    }

    internal enum LogWriterState {
        Running = 0,
        Stopping = 1,
        Stopped = 2,
        Faulted = 3
    }

    internal interface ILogLineSink : IDisposable {
        void WriteLine(string line);
        void Flush();
    }

    internal sealed class FileLogLineSink : ILogLineSink {
        private readonly StreamWriter _writer;

        public FileLogLineSink(string filePath) {
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) {
                Directory.CreateDirectory(dir);
            }
            _writer = new StreamWriter(filePath, false, new UTF8Encoding(false), 16384);
        }

        public void WriteLine(string line) {
            _writer.WriteLine(line);
        }

        public void Flush() {
            _writer.Flush();
        }

        public void Dispose() {
            _writer.Dispose();
        }
    }

    internal sealed class BoundedAsyncLogWriter {
        private readonly string _filePath;
        private readonly int _maxQueueLines;
        private readonly object _queueSync = new object();
        private readonly Queue<string> _queue = new Queue<string>();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly Thread _worker;
        private readonly Action<string> _onWarning;
        private readonly Func<ILogLineSink> _sinkFactory;

        private bool _stopRequested;
        private bool _signalDisposed;
        private int _state;
        private string _faultReason;
        private long _acceptedLines;
        private long _droppedLines;
        private long _handedToWriterLines;
        private long _writtenLines; // Committed on batch Flush() success
        private int _inFlightUncommitted;
        private long _failedWrites;
        private long _unflushedAtShutdownTimeout;
        private bool _flushTimedOut;

        public string FilePath { get { return _filePath; } }
        public LogWriterState State { get { return (LogWriterState)Interlocked.CompareExchange(ref _state, 0, 0); } }
        public string FaultReason { get { lock (_queueSync) { return _faultReason; } } }
        public bool IsFaulted { get { return State == LogWriterState.Faulted; } }
        public int QueueLength { get { lock (_queueSync) { return _queue.Count; } } }
        public int InFlightUncommitted { get { lock (_queueSync) { return _inFlightUncommitted; } } }
        public int CurrentUnflushed { get { lock (_queueSync) { return _queue.Count + _inFlightUncommitted; } } }
        public long AcceptedLines { get { return Interlocked.Read(ref _acceptedLines); } }
        public long DroppedLines { get { return Interlocked.Read(ref _droppedLines); } }
        public long HandedToWriterLines { get { return Interlocked.Read(ref _handedToWriterLines); } }
        public long WrittenLines { get { return Interlocked.Read(ref _writtenLines); } }
        public long FailedWriteCount { get { return Interlocked.Read(ref _failedWrites); } }
        public long UnflushedOnShutdown { get { return Interlocked.Read(ref _unflushedAtShutdownTimeout); } }
        public bool FlushTimedOut { get { lock (_queueSync) { return _flushTimedOut; } } }

        public BoundedAsyncLogWriter(string filePath, int maxQueueLines, string headerLine)
            : this(filePath, maxQueueLines, headerLine, null, null) {
        }

        public BoundedAsyncLogWriter(string filePath, int maxQueueLines, string headerLine, Action<string> onWarning)
            : this(filePath, maxQueueLines, headerLine, onWarning, null) {
        }

        public BoundedAsyncLogWriter(string filePath, int maxQueueLines, string headerLine, Action<string> onWarning, Func<ILogLineSink> sinkFactory) {
            _filePath = filePath;
            _maxQueueLines = maxQueueLines > 16 ? maxQueueLines : 16;
            _onWarning = onWarning;
            _sinkFactory = sinkFactory;
            _state = (int)LogWriterState.Running;

            if (!string.IsNullOrEmpty(headerLine)) {
                Enqueue(headerLine);
            }
            _worker = new Thread(RunLoop);
            _worker.Name = "Sts2PerfCompatFix.LogWriter";
            _worker.IsBackground = true;
            _worker.Priority = ThreadPriority.BelowNormal;
            _worker.Start();
        }

        public bool Enqueue(string line) {
            if (string.IsNullOrEmpty(line)) return false;

            bool shouldSignal = false;
            lock (_queueSync) {
                LogWriterState cur = (LogWriterState)_state;
                if (_stopRequested || cur != LogWriterState.Running) {
                    Interlocked.Increment(ref _droppedLines);
                    return false;
                }
                if (_queue.Count >= _maxQueueLines) {
                    Interlocked.Increment(ref _droppedLines);
                    return false;
                }
                _queue.Enqueue(line);
                Interlocked.Increment(ref _acceptedLines);
                if (!_signalDisposed) {
                    shouldSignal = true;
                }
            }
            if (shouldSignal) {
                try { _signal.Set(); } catch {}
            }
            return true;
        }

        public void Shutdown(int timeoutMs) {
            bool needSignal = false;
            lock (_queueSync) {
                if (!_stopRequested) {
                    _stopRequested = true;
                    if (_state == (int)LogWriterState.Running) {
                        _state = (int)LogWriterState.Stopping;
                    }
                }
                needSignal = !_signalDisposed;
            }
            if (needSignal) {
                try { _signal.Set(); } catch {}
            }

            bool joined = true;
            if (_worker != null && _worker.IsAlive) {
                try {
                    joined = _worker.Join(timeoutMs > 0 ? timeoutMs : 300);
                } catch {
                    joined = false;
                }
            }

            lock (_queueSync) {
                long pendingSnapshot = (long)_queue.Count + (long)_inFlightUncommitted;
                if (!joined) {
                    _flushTimedOut = true;
                    Interlocked.Exchange(ref _unflushedAtShutdownTimeout, pendingSnapshot);
                } else if (pendingSnapshot > 0L) {
                    Interlocked.Exchange(ref _unflushedAtShutdownTimeout, pendingSnapshot);
                }
            }
        }

        private void WriteAndCommitBatch(ILogLineSink sink, List<string> batch) {
            for (int i = 0; i < batch.Count; i++) {
                sink.WriteLine(batch[i]);
                Interlocked.Increment(ref _handedToWriterLines);
            }
            sink.Flush();
            int committed = batch.Count;
            lock (_queueSync) {
                _inFlightUncommitted -= committed;
                if (_inFlightUncommitted < 0) _inFlightUncommitted = 0;
            }
            Interlocked.Add(ref _writtenLines, committed);
            batch.Clear();
        }

        private int DiscardUncommittedAndQueuedLocked() {
            int droppedInFlight = _inFlightUncommitted;
            _inFlightUncommitted = 0;
            int droppedQueued = _queue.Count;
            _queue.Clear();
            return droppedInFlight + droppedQueued;
        }

        private void RunLoop() {
            ILogLineSink sink = null;
            List<string> batch = new List<string>(128);
            bool faulted = false;
            try {
                sink = _sinkFactory != null ? _sinkFactory() : new FileLogLineSink(_filePath);

                while (true) {
                    bool moreRemaining;
                    bool stopNow;
                    int drained = TakeBatch(batch, 128, out moreRemaining, out stopNow);
                    if (drained > 0) {
                        WriteAndCommitBatch(sink, batch);
                    }

                    if (moreRemaining) {
                        continue; // Backlog present: drain immediately without sleeping 250ms
                    }
                    if (stopNow) {
                        break;
                    }
                    _signal.WaitOne(250);
                }
            } catch (Exception ex) {
                faulted = true;
                Interlocked.Increment(ref _failedWrites);
                int lost = 0;
                lock (_queueSync) {
                    _faultReason = ex.GetType().Name + ": " + ex.Message;
                    _state = (int)LogWriterState.Faulted;
                    lost = DiscardUncommittedAndQueuedLocked();
                }
                if (lost > 0) {
                    Interlocked.Add(ref _droppedLines, lost);
                }
                if (_onWarning != null) {
                    try { _onWarning("[Sts2PerfCompatFix] Async logger faulted (" + _faultReason + "); uncommittedAndQueued=" + lost + " dropped."); } catch {}
                }
            } finally {
                if (sink != null) {
                    if (!faulted) {
                        try {
                            bool dummyMore, dummyStop;
                            while (TakeBatch(batch, 256, out dummyMore, out dummyStop) > 0) {
                                WriteAndCommitBatch(sink, batch);
                            }
                        } catch (Exception finEx) {
                            faulted = true;
                            Interlocked.Increment(ref _failedWrites);
                            int lostFin = 0;
                            lock (_queueSync) {
                                _faultReason = finEx.GetType().Name + ": " + finEx.Message;
                                _state = (int)LogWriterState.Faulted;
                                lostFin = DiscardUncommittedAndQueuedLocked();
                            }
                            if (lostFin > 0) {
                                Interlocked.Add(ref _droppedLines, lostFin);
                            }
                        }
                    }
                    try { sink.Dispose(); } catch {}
                }

                lock (_queueSync) {
                    if (!faulted && _state != (int)LogWriterState.Faulted) {
                        _state = (int)LogWriterState.Stopped;
                    }
                    _signalDisposed = true;
                }
                try { _signal.Dispose(); } catch {}
            }
        }

        private int TakeBatch(List<string> dest, int maxCount, out bool moreRemaining, out bool stopNow) {
            dest.Clear();
            lock (_queueSync) {
                while (dest.Count < maxCount && _queue.Count > 0) {
                    dest.Add(_queue.Dequeue());
                }
                _inFlightUncommitted += dest.Count;
                moreRemaining = _queue.Count > 0;
                stopNow = _stopRequested && _queue.Count == 0 && _inFlightUncommitted == 0;
                return dest.Count;
            }
        }
    }
}
