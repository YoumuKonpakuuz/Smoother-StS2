using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    internal enum AsyncLogSubmitResult {
        FallbackToVanilla = 0,
        Enqueued = 1,
        DroppedQueueFull = 2,
        DroppedOversized = 3,
        DroppedShutdownOrTimeout = 4
    }

    internal enum AsyncLogWriterState {
        Running = 0,
        Stopping = 1,
        Stopped = 2,
        Faulted = 3
    }

    internal interface ISpirePokerLogSink : IDisposable {
        void WriteRaw(string text);
        void Flush();
    }

    internal interface ISpirePokerLogFs {
        void EnsureDirectory(string dirPath);
        long TryGetFileLength(string filePath);
        void TryRotateMoveOverwrite(string srcPath, string dstPath);
        ISpirePokerLogSink OpenAppendUtf8NoBom(string filePath);
    }

    internal struct SpirePokerAsyncLogStats {
        public bool Installed;
        public string StatusTag;
        public string TargetFilePath;
        public long EnqueuedCount;
        public long WrittenCount;
        public long DroppedQueueFullCount;
        public long DroppedOversizedCount;
        public long DroppedFaultOrTimeoutCount;
        public long TruncatedCount;
        public long FallbackCalls;
        public long RotationsPerformed;
        public long BatchesFlushed;
        public long PeakQueueEntries;
        public long PeakQueueBytes;
        public long UnflushedOnShutdownCount;
        public bool FlushTimedOut;
        public string FaultReason;
    }

    internal sealed class DefaultSpirePokerLogSink : ISpirePokerLogSink {
        private readonly FileStream _stream;
        private readonly StreamWriter _writer;

        public DefaultSpirePokerLogSink(string filePath) {
            _stream = new FileStream(filePath, FileMode.Append, System.IO.FileAccess.Write, FileShare.Read, 16384);
            _writer = new StreamWriter(_stream, new UTF8Encoding(false), 16384);
        }

        public void WriteRaw(string text) {
            _writer.Write(text);
        }

        public void Flush() {
            _writer.Flush();
        }

        public void Dispose() {
            try { _writer.Dispose(); } catch {}
            try { _stream.Dispose(); } catch {}
        }
    }

    internal sealed class DefaultSpirePokerLogFs : ISpirePokerLogFs {
        public static readonly DefaultSpirePokerLogFs Instance = new DefaultSpirePokerLogFs();

        public void EnsureDirectory(string dirPath) {
            Directory.CreateDirectory(dirPath);
        }

        public long TryGetFileLength(string filePath) {
            try {
                FileInfo fi = new FileInfo(filePath);
                if (fi != null && fi.Exists) return fi.Length;
            } catch {}
            return -1L;
        }

        public void TryRotateMoveOverwrite(string srcPath, string dstPath) {
            try {
                File.Move(srcPath, dstPath, true);
            } catch {}
        }

        public ISpirePokerLogSink OpenAppendUtf8NoBom(string filePath) {
            return new DefaultSpirePokerLogSink(filePath);
        }
    }

    /// <summary>
    /// Single-writer bounded async batch engine for SpirePoker.Game.Log.Write.
    /// Captures exact caller-thread HH:mm:ss timestamps at enqueue time, preserves
    /// UTF-8 without BOM and '\n' line endings, respects the vanilla one-time >8MB
    /// rotation to .log.1, and hands back safely only after the worker thread has
    /// closed its file handle so two writers never contend on the same file.
    /// </summary>
    internal sealed class SpirePokerBoundedAsyncWriter {
        public const long VanillaRotateBytes = 8388608L;
        public const int DefaultMaxQueueBytes = 256 * 1024;
        public const int DefaultMaxQueueEntries = 2048;
        public const int DefaultMaxSingleEntryBytes = 16 * 1024;
        public const int DefaultMaxBatchEntries = 64;
        public const int DefaultMaxBatchBytes = 64 * 1024;
        public const int DefaultShutdownTimeoutMs = 400;
        public const int DefaultFaultHandoffWaitMs = 15;

        private struct QueuedEntry {
            public readonly string FormattedText;
            public readonly int Utf8Bytes;

            public QueuedEntry(string formattedText, int utf8Bytes) {
                FormattedText = formattedText;
                Utf8Bytes = utf8Bytes;
            }
        }

        private readonly string _filePath;
        private readonly string _dirPath;
        private readonly long _rotateBytes;
        private readonly int _maxQueueBytes;
        private readonly int _maxQueueEntries;
        private readonly int _maxSingleEntryBytes;
        private readonly int _maxBatchEntries;
        private readonly int _maxBatchBytes;
        private readonly int _faultWaitMs;
        private readonly ISpirePokerLogFs _fs;
        private readonly Func<DateTime> _nowProvider;
        private readonly Func<bool> _getExternalRotated;
        private readonly Action<bool> _setExternalRotated;
        private readonly Action<string> _onWarning;

        private readonly object _queueSync = new object();
        private readonly Queue<QueuedEntry> _queue = new Queue<QueuedEntry>();
        private readonly AutoResetEvent _signal = new AutoResetEvent(false);
        private readonly ManualResetEventSlim _workerExited = new ManualResetEventSlim(false);
        private readonly Thread _worker;

        private int _queuedBytes;
        private int _inFlightBatchEntries;
        private bool _stopRequested;
        private bool _signalDisposed;
        private int _state;
        private string _faultReason;
        private bool _localRotatedChecked;

        private long _enqueuedCount;
        private long _writtenCount;
        private long _droppedQueueFullCount;
        private long _droppedOversizedCount;
        private long _droppedFaultOrTimeoutCount;
        private long _truncatedCount;
        private long _rotationsPerformed;
        private long _batchesFlushed;
        private long _peakQueueEntries;
        private long _peakQueueBytes;
        private long _unflushedOnShutdownCount;
        private bool _flushTimedOut;

        public string FilePath { get { return _filePath; } }
        public AsyncLogWriterState State { get { return (AsyncLogWriterState)Interlocked.CompareExchange(ref _state, 0, 0); } }
        public string FaultReason { get { lock (_queueSync) { return _faultReason; } } }
        public bool HasWorkerExited { get { return _workerExited.IsSet; } }

        public SpirePokerBoundedAsyncWriter(
            string filePath,
            long rotateBytes,
            int maxQueueBytes,
            int maxQueueEntries,
            int maxSingleEntryBytes,
            int maxBatchEntries,
            int maxBatchBytes,
            int faultWaitMs,
            ISpirePokerLogFs fs,
            Func<DateTime> nowProvider,
            Func<bool> getExternalRotated,
            Action<bool> setExternalRotated,
            Action<string> onWarning
        ) {
            if (string.IsNullOrEmpty(filePath)) throw new ArgumentException("filePath required");
            _filePath = filePath;
            _dirPath = Path.GetDirectoryName(filePath) ?? string.Empty;
            _rotateBytes = rotateBytes > 0L ? rotateBytes : VanillaRotateBytes;
            _maxQueueBytes = maxQueueBytes >= 256 ? maxQueueBytes : 256;
            _maxQueueEntries = maxQueueEntries >= 4 ? maxQueueEntries : 4;
            _maxSingleEntryBytes = maxSingleEntryBytes >= 64 ? maxSingleEntryBytes : 64;
            _maxBatchEntries = maxBatchEntries >= 1 ? maxBatchEntries : 1;
            _maxBatchBytes = maxBatchBytes >= _maxSingleEntryBytes ? maxBatchBytes : _maxSingleEntryBytes;
            _faultWaitMs = faultWaitMs >= 0 ? faultWaitMs : 0;
            _fs = fs ?? DefaultSpirePokerLogFs.Instance;
            _nowProvider = nowProvider ?? DefaultNow;
            _getExternalRotated = getExternalRotated;
            _setExternalRotated = setExternalRotated;
            _onWarning = onWarning;
            _state = (int)AsyncLogWriterState.Running;

            _worker = new Thread(RunLoop);
            _worker.Name = "Sts2PerfCompatFix.SpirePokerLog";
            _worker.IsBackground = true;
            _worker.Priority = ThreadPriority.BelowNormal;
            _worker.Start();
        }

        private static DateTime DefaultNow() {
            return DateTime.Now;
        }

        public AsyncLogSubmitResult Submit(string line) {
            AsyncLogWriterState stateSnapshot = State;
            if (stateSnapshot != AsyncLogWriterState.Running) {
                return ResolveInactiveSubmit(stateSnapshot);
            }

            string ts = _nowProvider().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
            string body = line ?? string.Empty;
            string formatted = ts + " " + body + "\n";
            int utf8Bytes = Encoding.UTF8.GetByteCount(formatted);

            if (utf8Bytes > _maxSingleEntryBytes) {
                bool wasTruncated;
                string clamped = ClampFormattedEntryToBytes(ts, body, _maxSingleEntryBytes, out wasTruncated, out utf8Bytes);
                if (clamped == null || utf8Bytes > _maxSingleEntryBytes) {
                    Interlocked.Increment(ref _droppedOversizedCount);
                    return AsyncLogSubmitResult.DroppedOversized;
                }
                formatted = clamped;
                if (wasTruncated) {
                    Interlocked.Increment(ref _truncatedCount);
                }
            }

            bool shouldSignal = false;
            lock (_queueSync) {
                AsyncLogWriterState lockedState = (AsyncLogWriterState)_state;
                if (_stopRequested || lockedState != AsyncLogWriterState.Running) {
                    // Release lock before waiting on worker exit if faulted/stopped.
                    stateSnapshot = lockedState;
                    goto HandleInactive;
                }

                if (_queue.Count >= _maxQueueEntries || _queuedBytes + utf8Bytes > _maxQueueBytes) {
                    Interlocked.Increment(ref _droppedQueueFullCount);
                    return AsyncLogSubmitResult.DroppedQueueFull;
                }

                _queue.Enqueue(new QueuedEntry(formatted, utf8Bytes));
                _queuedBytes += utf8Bytes;
                Interlocked.Increment(ref _enqueuedCount);
                if (_queue.Count > _peakQueueEntries) _peakQueueEntries = _queue.Count;
                if (_queuedBytes > _peakQueueBytes) _peakQueueBytes = _queuedBytes;
                if (!_signalDisposed) {
                    shouldSignal = true;
                }
            }

            if (shouldSignal) {
                try { _signal.Set(); } catch {}
            }
            return AsyncLogSubmitResult.Enqueued;

        HandleInactive:
            return ResolveInactiveSubmit(stateSnapshot);
        }

        private AsyncLogSubmitResult ResolveInactiveSubmit(AsyncLogWriterState state) {
            if (state == AsyncLogWriterState.Faulted || state == AsyncLogWriterState.Stopped) {
                // Only return true (fallback to vanilla synchronous File.AppendAllText)
                // after confirming the worker thread has closed its sink and exited.
                if (WaitForWorkerExitBounded(_faultWaitMs)) {
                    return AsyncLogSubmitResult.FallbackToVanilla;
                }
                Interlocked.Increment(ref _droppedFaultOrTimeoutCount);
                return AsyncLogSubmitResult.DroppedShutdownOrTimeout;
            }

            // State == Stopping: active worker is draining tail queue; do not open a second concurrent writer.
            Interlocked.Increment(ref _droppedFaultOrTimeoutCount);
            return AsyncLogSubmitResult.DroppedShutdownOrTimeout;
        }

        public bool WaitForWorkerExitBounded(int waitMs) {
            if (_workerExited.IsSet) return true;
            if (waitMs <= 0) return _workerExited.IsSet;
            try {
                return _workerExited.Wait(waitMs);
            } catch {
                return _workerExited.IsSet;
            }
        }

        public void Shutdown(int timeoutMs) {
            bool needSignal = false;
            lock (_queueSync) {
                if (!_stopRequested) {
                    _stopRequested = true;
                    if (_state == (int)AsyncLogWriterState.Running) {
                        _state = (int)AsyncLogWriterState.Stopping;
                    }
                }
                needSignal = !_signalDisposed;
            }
            if (needSignal) {
                try { _signal.Set(); } catch {}
            }

            int wait = timeoutMs >= 0 ? timeoutMs : DefaultShutdownTimeoutMs;
            bool joined = WaitForWorkerExitBounded(wait);
            lock (_queueSync) {
                if (!joined) {
                    _flushTimedOut = true;
                }
                _unflushedOnShutdownCount = _queue.Count + _inFlightBatchEntries;
            }
        }

        public void FillStats(ref SpirePokerAsyncLogStats stats) {
            stats.TargetFilePath = _filePath;
            stats.EnqueuedCount = Interlocked.Read(ref _enqueuedCount);
            stats.WrittenCount = Interlocked.Read(ref _writtenCount);
            stats.DroppedQueueFullCount = Interlocked.Read(ref _droppedQueueFullCount);
            stats.DroppedOversizedCount = Interlocked.Read(ref _droppedOversizedCount);
            stats.DroppedFaultOrTimeoutCount = Interlocked.Read(ref _droppedFaultOrTimeoutCount);
            stats.TruncatedCount = Interlocked.Read(ref _truncatedCount);
            stats.RotationsPerformed = Interlocked.Read(ref _rotationsPerformed);
            stats.BatchesFlushed = Interlocked.Read(ref _batchesFlushed);
            lock (_queueSync) {
                stats.PeakQueueEntries = _peakQueueEntries;
                stats.PeakQueueBytes = _peakQueueBytes;
                stats.UnflushedOnShutdownCount = _unflushedOnShutdownCount;
                stats.FlushTimedOut = _flushTimedOut;
                stats.FaultReason = _faultReason;
            }
        }

        private static string ClampFormattedEntryToBytes(
            string ts,
            string body,
            int maxBytes,
            out bool truncated,
            out int resultBytes
        ) {
            truncated = false;
            string prefix = ts + " ";
            string suffix = "...[truncated]\n";
            int overhead = Encoding.UTF8.GetByteCount(prefix) + Encoding.UTF8.GetByteCount(suffix);
            int budget = maxBytes - overhead;
            if (budget < 0) {
                resultBytes = 0;
                return null;
            }

            int takenChars = 0;
            int usedBytes = 0;
            while (takenChars < body.Length) {
                int step = 1;
                if (char.IsHighSurrogate(body[takenChars]) && takenChars + 1 < body.Length && char.IsLowSurrogate(body[takenChars + 1])) {
                    step = 2;
                }
                int charBytes = Encoding.UTF8.GetByteCount(body, takenChars, step);
                if (usedBytes + charBytes > budget) {
                    break;
                }
                usedBytes += charBytes;
                takenChars += step;
            }

            truncated = takenChars < body.Length;
            string res = prefix + body.Substring(0, takenChars) + suffix;
            resultBytes = Encoding.UTF8.GetByteCount(res);
            return res;
        }

        private void RunLoop() {
            ISpirePokerLogSink sink = null;
            List<QueuedEntry> batch = new List<QueuedEntry>(64);
            StringBuilder sb = new StringBuilder(4096);
            bool faulted = false;

            try {
                while (true) {
                    bool moreRemaining;
                    bool stopNow;
                    int drained = TakeBatch(batch, out moreRemaining, out stopNow);
                    if (drained > 0) {
                        if (sink == null) {
                            sink = EnsureRotatedAndOpenSink();
                        }
                        FlushBatch(sink, batch, sb);
                    }

                    if (moreRemaining) {
                        continue;
                    }
                    if (stopNow) {
                        break;
                    }
                    _signal.WaitOne(200);
                }
            } catch (Exception ex) {
                faulted = true;
                int dropped = batch.Count;
                batch.Clear();
                lock (_queueSync) {
                    _faultReason = ex.GetType().Name + ": " + ex.Message;
                    _state = (int)AsyncLogWriterState.Faulted;
                    dropped += _queue.Count;
                    _queue.Clear();
                    _queuedBytes = 0;
                    _inFlightBatchEntries = 0;
                }
                if (dropped > 0) {
                    Interlocked.Add(ref _droppedFaultOrTimeoutCount, dropped);
                }
                if (_onWarning != null) {
                    try { _onWarning("[Sts2PerfCompatFix] SpirePoker async log writer faulted (" + _faultReason + "); fell back cleanly with " + dropped + " queued entries dropped."); } catch {}
                }
            } finally {
                if (sink != null && !faulted) {
                    try {
                        bool dummyMore, dummyStop;
                        while (TakeBatch(batch, out dummyMore, out dummyStop) > 0) {
                            FlushBatch(sink, batch, sb);
                        }
                    } catch (Exception finEx) {
                        faulted = true;
                        int droppedFin = batch.Count;
                        batch.Clear();
                        lock (_queueSync) {
                            _faultReason = finEx.GetType().Name + ": " + finEx.Message;
                            _state = (int)AsyncLogWriterState.Faulted;
                            droppedFin += _queue.Count;
                            _queue.Clear();
                            _queuedBytes = 0;
                            _inFlightBatchEntries = 0;
                        }
                        if (droppedFin > 0) {
                            Interlocked.Add(ref _droppedFaultOrTimeoutCount, droppedFin);
                        }
                    }
                }
                if (sink != null) {
                    try { sink.Dispose(); } catch {}
                    sink = null;
                }

                lock (_queueSync) {
                    if (!faulted && _state != (int)AsyncLogWriterState.Faulted) {
                        _state = (int)AsyncLogWriterState.Stopped;
                    }
                    _signalDisposed = true;
                }
                try { _signal.Dispose(); } catch {}
                // Set exited AFTER sink disposal and state update so callers returning true to
                // vanilla Log.Write never overlap with our handle or see stale queue writes.
                _workerExited.Set();
            }
        }

        private ISpirePokerLogSink EnsureRotatedAndOpenSink() {
            if (!string.IsNullOrEmpty(_dirPath)) {
                _fs.EnsureDirectory(_dirPath);
            }
            if (!_localRotatedChecked) {
                _localRotatedChecked = true;
                bool alreadyRotated = false;
                if (_getExternalRotated != null) {
                    try { alreadyRotated = _getExternalRotated(); } catch { alreadyRotated = false; }
                }
                if (!alreadyRotated) {
                    if (_setExternalRotated != null) {
                        try { _setExternalRotated(true); } catch {}
                    }
                    long len = _fs.TryGetFileLength(_filePath);
                    if (len > _rotateBytes) {
                        _fs.TryRotateMoveOverwrite(_filePath, _filePath + ".1");
                        Interlocked.Increment(ref _rotationsPerformed);
                    }
                }
            }
            return _fs.OpenAppendUtf8NoBom(_filePath);
        }

        private void FlushBatch(ISpirePokerLogSink sink, List<QueuedEntry> batch, StringBuilder sb) {
            sb.Length = 0;
            for (int i = 0; i < batch.Count; i++) {
                sb.Append(batch[i].FormattedText);
            }
            sink.WriteRaw(sb.ToString());
            sink.Flush();
            int committed = batch.Count;
            lock (_queueSync) {
                _inFlightBatchEntries -= committed;
                if (_inFlightBatchEntries < 0) _inFlightBatchEntries = 0;
            }
            Interlocked.Add(ref _writtenCount, committed);
            Interlocked.Increment(ref _batchesFlushed);
            batch.Clear();
            sb.Length = 0;
        }

        private int TakeBatch(List<QueuedEntry> dest, out bool moreRemaining, out bool stopNow) {
            dest.Clear();
            int batchBytes = 0;
            lock (_queueSync) {
                while (dest.Count < _maxBatchEntries && _queue.Count > 0) {
                    QueuedEntry head = _queue.Peek();
                    if (dest.Count > 0 && batchBytes + head.Utf8Bytes > _maxBatchBytes) {
                        break;
                    }
                    _queue.Dequeue();
                    _queuedBytes -= head.Utf8Bytes;
                    if (_queuedBytes < 0) _queuedBytes = 0;
                    batchBytes += head.Utf8Bytes;
                    dest.Add(head);
                }
                _inFlightBatchEntries += dest.Count;
                moreRemaining = _queue.Count > 0;
                stopNow = _stopRequested && _queue.Count == 0 && _inFlightBatchEntries == 0;
                return dest.Count;
            }
        }
    }

    /// <summary>
    /// Isolated G4 async batch writer adapter for SpirePoker.Game.Log.Write(string).
    /// Default OFF; does not intercept File.AppendAllText or any other mod/game APIs.
    /// </summary>
    internal static class SpirePokerAsyncLogAdapter {
        private static readonly object LifecycleSync = new object();

        [ThreadStatic]
        private static bool _inWriteHook;

        private static Assembly _armedAssembly;
        private static bool _armed;
        private static bool _deferCompleted;
        private static bool _installAttempted;
        private static bool _installed;
        private static string _statusTag = "NotInstalled";
        private static SpirePokerBoundedAsyncWriter _writer;
        private static long _fallbackCalls;

        private static Action<string> _infoLog = GodotInfoLog;
        private static Action<string> _warnLog = GodotWarnLog;

        private static void GodotInfoLog(string msg) {
            try { GD.Print(msg); } catch {}
        }

        private static void GodotWarnLog(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        private static void EmitInfo(string msg) {
            Action<string> logger = Volatile.Read(ref _infoLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        private static void EmitWarn(string msg) {
            Action<string> logger = Volatile.Read(ref _warnLog);
            if (logger != null) {
                try { logger(msg); } catch {}
            }
        }

        public static void ArmDeferredInstall(Assembly spirePokerAsm) {
            if (spirePokerAsm == null) return;
            lock (LifecycleSync) {
                if (_armed || _deferCompleted || _installAttempted || _installed) return;
                _armedAssembly = spirePokerAsm;
                _armed = true;
                if (CompatConfig.EnableSpirePokerAsyncLog) {
                    _statusTag = "Pending(PostModInit)";
                }
            }
        }

        public static bool TryCompleteDeferredInstall(PatchRegistry registry) {
            return TryCompleteDeferredInstall(registry, null, null, null, null, GodotInfoLog, GodotWarnLog);
        }

        internal static bool TryCompleteDeferredInstall(
            PatchRegistry registry,
            Func<bool> readyCheck,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            ISpirePokerLogFs fsOverride,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            if (!CompatConfig.EnableSpirePokerAsyncLog || registry == null) return false;
            Assembly armedAsm;
            lock (LifecycleSync) {
                if (!_armed || _deferCompleted || _installAttempted) return false;
                armedAsm = _armedAssembly;
            }
            if (armedAsm == null) return false;

            Func<bool> ready = readyCheck ?? DefaultPostModInitReadyCheck;
            bool isReady;
            try {
                isReady = ready();
            } catch {
                isReady = false;
            }
            if (!isReady) {
                return false;
            }

            lock (LifecycleSync) {
                if (_deferCompleted || _installAttempted) return false;
                _deferCompleted = true;
            }

            TryInstall(armedAsm, registry, fsOverride, infoLog, warnLog, externalPatchChecker, instructionReader, false);
            return _installed;
        }

        private static bool DefaultPostModInitReadyCheck() {
            try {
                return ModManager.State == ModManagerState.Initialized;
            } catch {
                return false;
            }
        }

        public static void TryInstall(Assembly spirePokerAsm, PatchRegistry registry) {
            TryInstall(spirePokerAsm, registry, null, GodotInfoLog, GodotWarnLog, null, null, false);
        }

        internal static void TryInstall(
            Assembly spirePokerAsm,
            PatchRegistry registry,
            ISpirePokerLogFs fsOverride,
            Action<string> infoLog,
            Action<string> warnLog
        ) {
            TryInstall(spirePokerAsm, registry, fsOverride, infoLog, warnLog, null, null, false);
        }

        internal static void TryInstall(
            Assembly spirePokerAsm,
            PatchRegistry registry,
            ISpirePokerLogFs fsOverride,
            Action<string> infoLog,
            Action<string> warnLog,
            Func<MethodBase, bool> externalPatchChecker,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            bool skipBodyMorphologyGuardForTest
        ) {
            if (!CompatConfig.EnableSpirePokerAsyncLog || spirePokerAsm == null || registry == null) return;

            string adapterKey = "SpirePokerAsyncLog:" + PatchRegistry.BuildModuleKey("SpirePoker", spirePokerAsm);
            if (registry.IsAdapterCompleted(adapterKey) || _installAttempted) return;
            _installAttempted = true;
            Volatile.Write(ref _infoLog, infoLog);
            Volatile.Write(ref _warnLog, warnLog);

            Type logType = spirePokerAsm.GetType("SpirePoker.Game.Log", false);
            if (logType == null) {
                _statusTag = "Unsupported(LogTypeMissing)";
                registry.Record(adapterKey, "SpirePoker.Game.Log.Write", HookInstallStatus.Unsupported, "SpirePoker.Game.Log missing");
                return;
            }

            string lookupFailure;
            MethodInfo writeMethod = MethodLookup.ResolveNonGenericMethodExact(
                logType,
                "Write",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                true,
                typeof(void),
                new Type[] { typeof(string) },
                out lookupFailure
            );
            if (writeMethod == null) {
                _statusTag = "Unsupported(WriteMethodMissing)";
                registry.Record(adapterKey, "SpirePoker.Game.Log.Write", HookInstallStatus.Unsupported, lookupFailure ?? "Write(string) missing");
                return;
            }

            Func<MethodBase, bool> checker = externalPatchChecker != null
                ? externalPatchChecker
                : CombatStateHookCapacityAdapter.HasAnyHarmonyPatch;
            bool hasExternalPatch;
            try {
                hasExternalPatch = checker(writeMethod);
            } catch {
                hasExternalPatch = true;
            }
            if (hasExternalPatch) {
                _statusTag = "Unsupported(ExternalPatchPresent)";
                registry.Record(adapterKey, "SpirePoker.Game.Log.Write", HookInstallStatus.Unsupported, "ExternalPatchPresent");
                EmitWarn("[Sts2PerfCompatFix] SpirePoker async log adapter skipped (ExternalPatchPresent); original sync Write preserved.");
                return;
            }

            if (!skipBodyMorphologyGuardForTest) {
                string bodyReason;
                if (!VerifyVanillaWriteBodyMorphology(writeMethod, logType, instructionReader, out bodyReason)) {
                    string tag = string.IsNullOrEmpty(bodyReason) ? "BodyMismatch" : bodyReason;
                    _statusTag = "Unsupported(" + tag + ")";
                    registry.Record(adapterKey, "SpirePoker.Game.Log.Write", HookInstallStatus.Unsupported, tag);
                    EmitWarn("[Sts2PerfCompatFix] SpirePoker async log adapter skipped (" + tag + "); original sync Write preserved.");
                    return;
                }
            }

            string targetPath;
            long rotateBytes;
            Func<bool> getRotated;
            Action<bool> setRotated;
            if (!TryBindVanillaTargetMetadata(logType, out targetPath, out rotateBytes, out getRotated, out setRotated)) {
                _statusTag = "Unsupported(MetadataMismatch)";
                registry.Record(adapterKey, "SpirePoker.Game.Log.Write", HookInstallStatus.Unsupported, "Dir/FileName resolution failed");
                return;
            }

            MethodInfo prefix = typeof(SpirePokerAsyncLogAdapter).GetMethod("WritePrefix", BindingFlags.NonPublic | BindingFlags.Static);
            if (prefix == null) {
                _statusTag = "Failed(PrefixMissing)";
                registry.Record(adapterKey, "SpirePoker.Game.Log.Write", HookInstallStatus.Failed, "WritePrefix missing");
                return;
            }

            SpirePokerBoundedAsyncWriter createdWriter = null;
            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                createdWriter = new SpirePokerBoundedAsyncWriter(
                    targetPath,
                    rotateBytes,
                    SpirePokerBoundedAsyncWriter.DefaultMaxQueueBytes,
                    SpirePokerBoundedAsyncWriter.DefaultMaxQueueEntries,
                    SpirePokerBoundedAsyncWriter.DefaultMaxSingleEntryBytes,
                    SpirePokerBoundedAsyncWriter.DefaultMaxBatchEntries,
                    SpirePokerBoundedAsyncWriter.DefaultMaxBatchBytes,
                    SpirePokerBoundedAsyncWriter.DefaultFaultHandoffWaitMs,
                    fsOverride ?? DefaultSpirePokerLogFs.Instance,
                    null,
                    getRotated,
                    setRotated,
                    EmitWarn
                );
                Volatile.Write(ref _writer, createdWriter);

                if (!registry.TryPatch(adapterKey, "SpirePoker.Game.Log.Write(string)", writeMethod, prefix, null, null, applied)) {
                    Volatile.Write(ref _writer, null);
                    try { createdWriter.Shutdown(200); } catch {}
                    return AdapterInstallResult.Failed;
                }

                _installed = true;
                _statusTag = "Active(Async)";
                return AdapterInstallResult.Completed;
            });

            if (!ok) {
                _installed = false;
                _statusTag = "Skipped(PatchFailed)";
                EmitWarn("[Sts2PerfCompatFix] SpirePoker async log adapter skipped (patch rollback); original sync Write preserved.");
                return;
            }

            EmitInfo("[Sts2PerfCompatFix] SpirePoker async log writer installed (path=" + targetPath + ", rotateBytes=" + rotateBytes + ").");
        }

        private static readonly string[] VerifiedVanillaWriteBodyFingerprints = new string[] {
            // Verified SpirePoker v1.18.5 (Workshop 3820170031) SpirePoker.Game.Log.Write(string)
            "25433A3051207112D9CC3001CA11E7A0C069A98E2BE0392298F78FD80D0D2360"
        };

        private static bool IsVerifiedVanillaWriteBodyFingerprint(string fp) {
            if (string.IsNullOrEmpty(fp)) return false;
            for (int i = 0; i < VerifiedVanillaWriteBodyFingerprints.Length; i++) {
                if (string.Equals(fp, VerifiedVanillaWriteBodyFingerprints[i], StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }
            return false;
        }

        private static string FormatCanonicalTypeName(Type t, Type logType) {
            if (t == null) return "<null>";
            if (logType != null && (t == logType || string.Equals(t.FullName, logType.FullName, StringComparison.Ordinal))) {
                return "<LogType>";
            }
            if (t.IsByRef) return FormatCanonicalTypeName(t.GetElementType(), logType) + "&";
            if (t.IsArray) return FormatCanonicalTypeName(t.GetElementType(), logType) + "[]";
            if (t.IsGenericType) {
                Type def = t.GetGenericTypeDefinition();
                Type[] args = t.GetGenericArguments();
                string[] parts = new string[args.Length];
                for (int i = 0; i < args.Length; i++) {
                    parts[i] = FormatCanonicalTypeName(args[i], logType);
                }
                return (def.FullName ?? def.Name) + "<" + string.Join(",", parts) + ">";
            }
            return t.FullName ?? t.Name;
        }

        internal static string ComputeCanonicalIlFingerprint(List<CodeInstruction> insns, Type logType) {
            if (insns == null) return string.Empty;
            Dictionary<System.Reflection.Emit.Label, int> labelTargets = new Dictionary<System.Reflection.Emit.Label, int>();
            for (int i = 0; i < insns.Count; i++) {
                CodeInstruction ci = insns[i];
                if (ci != null && ci.labels != null) {
                    for (int j = 0; j < ci.labels.Count; j++) {
                        System.Reflection.Emit.Label lbl = ci.labels[j];
                        if (!labelTargets.ContainsKey(lbl)) {
                            labelTargets[lbl] = i;
                        }
                    }
                }
            }

            StringBuilder sb = new StringBuilder();
            sb.Append("V1|count=").Append(insns.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
            for (int i = 0; i < insns.Count; i++) {
                CodeInstruction ci = insns[i];
                if (ci == null) {
                    sb.Append(i.ToString(CultureInfo.InvariantCulture)).Append("|<null>\n");
                    continue;
                }
                sb.Append(i.ToString(CultureInfo.InvariantCulture))
                  .Append('|').Append(ci.opcode.Value.ToString(CultureInfo.InvariantCulture))
                  .Append(':').Append(ci.opcode.Name)
                  .Append('|');

                object op = ci.operand;
                if (op == null) {
                    sb.Append("<null>");
                } else if (op is System.Reflection.Emit.Label) {
                    int tgt;
                    sb.Append("Lbl@").Append(labelTargets.TryGetValue((System.Reflection.Emit.Label)op, out tgt) ? tgt.ToString(CultureInfo.InvariantCulture) : "?");
                } else if (op is System.Reflection.Emit.Label[]) {
                    System.Reflection.Emit.Label[] arr = (System.Reflection.Emit.Label[])op;
                    sb.Append("Lbls[");
                    for (int k = 0; k < arr.Length; k++) {
                        if (k > 0) sb.Append(',');
                        int tgt;
                        sb.Append(labelTargets.TryGetValue(arr[k], out tgt) ? tgt.ToString(CultureInfo.InvariantCulture) : "?");
                    }
                    sb.Append(']');
                } else if (op is LocalVariableInfo) {
                    LocalVariableInfo lvi = (LocalVariableInfo)op;
                    sb.Append("Loc#").Append(lvi.LocalIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(':').Append(FormatCanonicalTypeName(lvi.LocalType, logType));
                    if (lvi.IsPinned) sb.Append(":pin");
                } else if (op is FieldInfo) {
                    FieldInfo fi = (FieldInfo)op;
                    sb.Append("Fld:").Append(FormatCanonicalTypeName(fi.DeclaringType, logType))
                      .Append("::").Append(fi.Name)
                      .Append(':').Append(FormatCanonicalTypeName(fi.FieldType, logType));
                } else if (op is MethodBase) {
                    MethodBase mb = (MethodBase)op;
                    sb.Append("Mtd:").Append(FormatCanonicalTypeName(mb.DeclaringType, logType)).Append("::").Append(mb.Name);
                    if (mb.IsGenericMethod) {
                        Type[] ga = mb.GetGenericArguments();
                        sb.Append('[');
                        for (int g = 0; g < ga.Length; g++) {
                            if (g > 0) sb.Append(',');
                            sb.Append(FormatCanonicalTypeName(ga[g], logType));
                        }
                        sb.Append(']');
                    }
                    ParameterInfo[] ps = mb.GetParameters();
                    sb.Append('(');
                    for (int k = 0; k < ps.Length; k++) {
                        if (k > 0) sb.Append(',');
                        sb.Append(FormatCanonicalTypeName(ps[k].ParameterType, logType));
                    }
                    sb.Append(")->");
                    MethodInfo mi = mb as MethodInfo;
                    sb.Append(mi != null ? FormatCanonicalTypeName(mi.ReturnType, logType) : "void");
                } else if (op is Type) {
                    sb.Append("Typ:").Append(FormatCanonicalTypeName((Type)op, logType));
                } else if (op is string) {
                    string s = (string)op;
                    sb.Append("Str(").Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append("):").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes(s)));
                } else if (op is sbyte) {
                    sb.Append("I1:").Append(((sbyte)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is byte) {
                    sb.Append("U1:").Append(((byte)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is short) {
                    sb.Append("I2:").Append(((short)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is ushort) {
                    sb.Append("U2:").Append(((ushort)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is int) {
                    sb.Append("I4:").Append(((int)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is uint) {
                    sb.Append("U4:").Append(((uint)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is long) {
                    sb.Append("I8:").Append(((long)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is ulong) {
                    sb.Append("U8:").Append(((ulong)op).ToString(CultureInfo.InvariantCulture));
                } else if (op is float) {
                    sb.Append("R4:").Append(BitConverter.ToInt32(BitConverter.GetBytes((float)op), 0).ToString("X8", CultureInfo.InvariantCulture));
                } else if (op is double) {
                    sb.Append("R8:").Append(BitConverter.DoubleToInt64Bits((double)op).ToString("X16", CultureInfo.InvariantCulture));
                } else {
                    sb.Append("Oth:").Append(op.GetType().FullName).Append(':').Append(op.ToString());
                }

                if (ci.blocks != null && ci.blocks.Count > 0) {
                    sb.Append("|Blk[");
                    for (int b = 0; b < ci.blocks.Count; b++) {
                        if (b > 0) sb.Append(',');
                        ExceptionBlock eb = ci.blocks[b];
                        sb.Append(eb.blockType.ToString());
                        if (eb.catchType != null) sb.Append(':').Append(FormatCanonicalTypeName(eb.catchType, logType));
                    }
                    sb.Append(']');
                }
                sb.Append('\n');
            }

            using (SHA256 sha = SHA256.Create()) {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                StringBuilder hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) {
                    hex.Append(hash[i].ToString("X2", CultureInfo.InvariantCulture));
                }
                return hex.ToString();
            }
        }

        internal static bool VerifyVanillaWriteBodyMorphology(
            MethodInfo writeMethod,
            Type logType,
            Func<MethodBase, List<CodeInstruction>> instructionReader,
            out string reason
        ) {
            reason = null;
            if (writeMethod == null || logType == null) {
                reason = "TargetMissing";
                return false;
            }
            ParameterInfo[] sigPs = writeMethod.GetParameters();
            if (!writeMethod.IsStatic || writeMethod.ReturnType != typeof(void) || sigPs == null || sigPs.Length != 1 || sigPs[0].ParameterType != typeof(string)) {
                reason = "SignatureMismatch";
                return false;
            }

            List<CodeInstruction> insns;
            try {
                insns = instructionReader != null
                    ? instructionReader(writeMethod)
                    : PatchProcessor.GetOriginalInstructions(writeMethod);
            } catch (Exception ex) {
                reason = "IlReadError:" + ex.GetType().Name;
                return false;
            }

            if (insns == null || insns.Count < 16) {
                reason = "EmptyOrTinyBody";
                return false;
            }

            FieldInfo rotatedField = logType.GetField("_rotated", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            if (rotatedField == null || rotatedField.FieldType != typeof(bool)) {
                reason = "RotatedFieldMissing";
                return false;
            }

            FieldInfo lockField = logType.GetField("_lock", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            if (lockField == null || lockField.FieldType != typeof(object)) {
                reason = "LockFieldMissing";
                return false;
            }

            int getDirCount = 0;
            int getFileNameCount = 0;
            int createDirCount = 0;
            int pathCombineCount = 0;
            int fileInfoCtorCount = 0;
            int fileMoveCount = 0;
            int dateTimeNowCount = 0;
            int appendAllTextCount = 0;
            int monitorEnterCount = 0;
            int monitorExitCount = 0;
            int rotatedWriteCount = 0;
            bool sawRotateThreshold = false;
            bool sawLitDot1 = false;
            bool sawLitTimeFmt = false;
            bool sawLitSpace = false;
            bool sawLitNewline = false;

            for (int i = 0; i < insns.Count; i++) {
                CodeInstruction ci = insns[i];
                if (ci == null) continue;
                OpCode op = ci.opcode;

                if (op == OpCodes.Ldstr) {
                    string s = ci.operand as string;
                    if (s == ".1") sawLitDot1 = true;
                    else if (s == "HH:mm:ss") sawLitTimeFmt = true;
                    else if (s == " ") sawLitSpace = true;
                    else if (s == "\n") sawLitNewline = true;
                    else {
                        reason = "UnexpectedStringLiteral:" + (s ?? "null");
                        return false;
                    }
                    continue;
                }

                if ((op == OpCodes.Ldc_I4 && ci.operand is int && ((int)ci.operand) == 8388608) ||
                    (op == OpCodes.Ldc_I8 && ci.operand is long && ((long)ci.operand) == 8388608L)) {
                    sawRotateThreshold = true;
                    continue;
                }

                if (op == OpCodes.Stfld) {
                    FieldInfo fInst = ci.operand as FieldInfo;
                    reason = "UnexpectedInstanceFieldWrite:" + (fInst != null ? fInst.Name : "unknown");
                    return false;
                }

                if (op == OpCodes.Ldfld) {
                    FieldInfo fInstRead = ci.operand as FieldInfo;
                    reason = "UnexpectedInstanceFieldRead:" + (fInstRead != null ? fInstRead.Name : "unknown");
                    return false;
                }

                if (op == OpCodes.Ldsfld) {
                    FieldInfo fStatRead = ci.operand as FieldInfo;
                    if (fStatRead == null || (!IsSameField(fStatRead, lockField, logType) && !IsSameField(fStatRead, rotatedField, logType))) {
                        reason = "UnexpectedStaticFieldRead:" + (fStatRead != null ? fStatRead.Name : "unknown");
                        return false;
                    }
                    continue;
                }

                if (op == OpCodes.Stsfld) {
                    FieldInfo fStat = ci.operand as FieldInfo;
                    if (fStat == null || !IsSameField(fStat, rotatedField, logType)) {
                        reason = "UnexpectedStaticFieldWrite:" + (fStat != null ? fStat.Name : "unknown");
                        return false;
                    }
                    rotatedWriteCount++;
                    continue;
                }

                if (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj ||
                    op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn) {
                    MethodBase target = ci.operand as MethodBase;
                    if (target == null) {
                        reason = "NullCallTarget";
                        return false;
                    }
                    Type decl = target.DeclaringType;
                    if (decl == null) {
                        reason = "NullCallDeclaringType";
                        return false;
                    }

                    string mName = target.Name ?? string.Empty;
                    string declFull = decl.FullName ?? decl.Name ?? string.Empty;

                    if (op == OpCodes.Ldftn || op == OpCodes.Ldvirtftn) {
                        reason = "UnexpectedDelegateTarget:" + decl.Name + "." + mName;
                        return false;
                    }

                    if (decl == logType || string.Equals(declFull, logType.FullName, StringComparison.Ordinal)) {
                        if (mName == "get_Dir" && target.GetParameters().Length == 0) {
                            getDirCount++;
                            continue;
                        }
                        if (mName == "get_FileName" && target.GetParameters().Length == 0) {
                            getFileNameCount++;
                            continue;
                        }
                        reason = "UnexpectedLogMemberCall:" + mName;
                        return false;
                    }

                    if (decl == typeof(Monitor)) {
                        if (mName == "Enter") { monitorEnterCount++; continue; }
                        if (mName == "Exit") { monitorExitCount++; continue; }
                        reason = "UnexpectedCall:Monitor." + mName;
                        return false;
                    }

                    if (decl == typeof(Directory)) {
                        if (mName == "CreateDirectory") {
                            createDirCount++;
                            continue;
                        }
                        reason = "UnexpectedCall:Directory." + mName;
                        return false;
                    }

                    if (decl == typeof(Path)) {
                        if (mName == "Combine" && target.GetParameters().Length == 2) {
                            pathCombineCount++;
                            continue;
                        }
                        reason = "UnexpectedCall:Path." + mName;
                        return false;
                    }

                    if (decl == typeof(FileInfo) || decl == typeof(FileSystemInfo)) {
                        if (mName == ".ctor") { fileInfoCtorCount++; continue; }
                        if (mName == "get_Exists" || mName == "get_Length") continue;
                        reason = "UnexpectedCall:FileInfo." + mName;
                        return false;
                    }

                    if (decl == typeof(File)) {
                        if (mName == "Move") {
                            ParameterInfo[] movePs = target.GetParameters();
                            if (movePs.Length == 3 && movePs[0].ParameterType == typeof(string) &&
                                movePs[1].ParameterType == typeof(string) && movePs[2].ParameterType == typeof(bool)) {
                                fileMoveCount++;
                                continue;
                            }
                            reason = "UnexpectedFileMoveSignature";
                            return false;
                        }
                        if (mName == "AppendAllText") {
                            ParameterInfo[] appPs = target.GetParameters();
                            if (appPs.Length == 2 && appPs[0].ParameterType == typeof(string) && appPs[1].ParameterType == typeof(string)) {
                                appendAllTextCount++;
                                continue;
                            }
                            reason = "UnexpectedAppendAllTextSignature(arity=" + appPs.Length + ")";
                            return false;
                        }
                        reason = "UnexpectedCall:File." + mName;
                        return false;
                    }

                    if (decl == typeof(DateTime)) {
                        if (mName == "get_Now") {
                            dateTimeNowCount++;
                            continue;
                        }
                        if (mName == "ToString") continue;
                        reason = "UnexpectedCall:DateTime." + mName;
                        return false;
                    }

                    if (decl == typeof(string)) {
                        if (mName == "Concat" || mName == "Format") continue;
                        reason = "UnexpectedCall:String." + mName;
                        return false;
                    }

                    if (string.Equals(declFull, "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler", StringComparison.Ordinal)) {
                        if (mName == ".ctor" || mName == "AppendFormatted" || mName == "AppendLiteral" || mName == "ToStringAndClear") {
                            continue;
                        }
                        reason = "UnexpectedCall:InterpolatedHandler." + mName;
                        return false;
                    }

                    reason = "UnexpectedCall:" + decl.Name + "." + mName;
                    return false;
                }
            }

            if (getDirCount < 1 || getDirCount > 2) { reason = "UnexpectedCallCount:get_Dir(" + getDirCount + ")"; return false; }
            if (getFileNameCount != 1) { reason = "UnexpectedCallCount:get_FileName(" + getFileNameCount + ")"; return false; }
            if (createDirCount != 1) { reason = "UnexpectedCallCount:Directory.CreateDirectory(" + createDirCount + ")"; return false; }
            if (pathCombineCount != 1) { reason = "UnexpectedCallCount:Path.Combine(" + pathCombineCount + ")"; return false; }
            if (fileInfoCtorCount != 1) { reason = "UnexpectedCallCount:FileInfo.ctor(" + fileInfoCtorCount + ")"; return false; }
            if (fileMoveCount != 1) { reason = "UnexpectedCallCount:File.Move(" + fileMoveCount + ")"; return false; }
            if (dateTimeNowCount != 1) { reason = "UnexpectedCallCount:DateTime.Now(" + dateTimeNowCount + ")"; return false; }
            if (appendAllTextCount != 1) { reason = "UnexpectedCallCount:File.AppendAllText(" + appendAllTextCount + ")"; return false; }
            if (monitorEnterCount != 1 || monitorExitCount != 1) { reason = "UnexpectedCallCount:Monitor(" + monitorEnterCount + "/" + monitorExitCount + ")"; return false; }
            if (rotatedWriteCount != 1) { reason = "UnexpectedCallCount:RotatedWrite(" + rotatedWriteCount + ")"; return false; }
            if (!sawRotateThreshold) { reason = "MissingRotateThreshold"; return false; }
            if (!sawLitDot1 || !sawLitTimeFmt || !sawLitSpace || !sawLitNewline) {
                reason = "MissingFormatLiteral";
                return false;
            }

            string fp = ComputeCanonicalIlFingerprint(insns, logType);
            if (!IsVerifiedVanillaWriteBodyFingerprint(fp)) {
                reason = "IlFingerprintMismatch:" + (fp.Length > 12 ? fp.Substring(0, 12) : fp);
                return false;
            }

            return true;
        }

        private static bool IsSameField(FieldInfo candidate, FieldInfo expected, Type logType) {
            if (object.Equals(candidate, expected)) return true;
            if (candidate.DeclaringType == null) return false;
            return (candidate.DeclaringType == logType || string.Equals(candidate.DeclaringType.FullName, logType.FullName, StringComparison.Ordinal)) &&
                   string.Equals(candidate.Name, expected.Name, StringComparison.Ordinal);
        }

        internal static bool TryBindVanillaTargetMetadata(
            Type logType,
            out string targetPath,
            out long rotateBytes,
            out Func<bool> getRotated,
            out Action<bool> setRotated
        ) {
            targetPath = null;
            rotateBytes = 0L;
            getRotated = null;
            setRotated = null;

            if (logType == null) return false;
            try {
                PropertyInfo dirProp = logType.GetProperty("Dir", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                PropertyInfo fileProp = logType.GetProperty("FileName", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (dirProp == null || !dirProp.CanRead || fileProp == null || !fileProp.CanRead) return false;

                string dir = dirProp.GetValue(null, null) as string;
                string fileName = fileProp.GetValue(null, null) as string;
                if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(fileName)) return false;

                FieldInfo fRotateConst = logType.GetField("RotateBytes", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (fRotateConst == null || fRotateConst.FieldType != typeof(long)) return false;
                object rotateVal = fRotateConst.GetValue(null);
                if (!(rotateVal is long) || ((long)rotateVal) <= 0L) return false;

                FieldInfo fRotated = logType.GetField("_rotated", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                if (fRotated == null || fRotated.FieldType != typeof(bool) || fRotated.IsInitOnly || fRotated.IsLiteral) return false;

                targetPath = Path.Combine(dir, fileName);
                rotateBytes = (long)rotateVal;
                getRotated = delegate {
                    object v = fRotated.GetValue(null);
                    return v is bool && (bool)v;
                };
                setRotated = delegate(bool b) {
                    fRotated.SetValue(null, b);
                };
                return true;
            } catch {
                targetPath = null;
                rotateBytes = 0L;
                getRotated = null;
                setRotated = null;
                return false;
            }
        }

        private static bool WritePrefix(string line) {
            if (_inWriteHook) {
                return true;
            }

            // Ownership stays with the installed single-writer engine for the entire session
            // (RestartRequired) so toggling the setting OFF mid-run cannot spawn a second
            // concurrent writer against the active FileStream.
            SpirePokerBoundedAsyncWriter writer = Volatile.Read(ref _writer);
            if (writer == null) {
                return true;
            }

            _inWriteHook = true;
            try {
                AsyncLogSubmitResult res = writer.Submit(line);
                if (res == AsyncLogSubmitResult.FallbackToVanilla) {
                    Interlocked.Increment(ref _fallbackCalls);
                    if (writer.State == AsyncLogWriterState.Faulted) {
                        _statusTag = "Fallback(Faulted)";
                    }
                    return true;
                }
                // Enqueued cleanly or intentionally dropped (queue full / stopping drain / timed-out worker)
                // without risking concurrent file access or blocking the main thread.
                return false;
            } finally {
                _inWriteHook = false;
            }
        }

        public static bool HasActiveSessionWriter {
            get { return Volatile.Read(ref _writer) != null; }
        }

        public static void Shutdown(string reason) {
            SpirePokerBoundedAsyncWriter writer = Volatile.Read(ref _writer);
            if (writer == null) return;
            writer.Shutdown(SpirePokerBoundedAsyncWriter.DefaultShutdownTimeoutMs);
            _statusTag = writer.State == AsyncLogWriterState.Faulted
                ? "Fallback(Faulted)"
                : "Stopped(" + (string.IsNullOrEmpty(reason) ? "Shutdown" : reason) + ")";
        }

        public static SpirePokerAsyncLogStats GetStatsSnapshot() {
            SpirePokerAsyncLogStats stats = new SpirePokerAsyncLogStats();
            stats.Installed = _installed;
            stats.FallbackCalls = Interlocked.Read(ref _fallbackCalls);
            SpirePokerBoundedAsyncWriter writer = Volatile.Read(ref _writer);
            if (writer == null) {
                if (_installAttempted && !_installed) {
                    stats.StatusTag = _statusTag;
                } else if (!CompatConfig.EnableSpirePokerAsyncLog) {
                    stats.StatusTag = CompatConfig.SpirePokerAsyncLogDisabledReason;
                } else {
                    stats.StatusTag = _armed ? "Pending(PostModInit)" : _statusTag;
                }
                return stats;
            }
            stats.StatusTag = CompatConfig.EnableSpirePokerAsyncLog
                ? _statusTag
                : (_statusTag + "(OffPendingRestart)");
            writer.FillStats(ref stats);
            return stats;
        }

        internal static void ResetForTest() {
            SpirePokerBoundedAsyncWriter old;
            lock (LifecycleSync) {
                old = Interlocked.Exchange(ref _writer, null);
                _armedAssembly = null;
                _armed = false;
                _deferCompleted = false;
                _installAttempted = false;
                _installed = false;
                _statusTag = "NotInstalled";
                Interlocked.Exchange(ref _fallbackCalls, 0L);
                Volatile.Write(ref _infoLog, GodotInfoLog);
                Volatile.Write(ref _warnLog, GodotWarnLog);
            }
            if (old != null) {
                try { old.Shutdown(300); } catch {}
            }
        }
    }
}
