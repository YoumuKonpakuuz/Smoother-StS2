using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Microsoft.Win32.SafeHandles;

namespace Sts2PerfCompatFix {
    /// <summary>
    /// Route 2 Phase 2 PoC: strict identity-gated external GDExtension loader with pass-through
    /// and verified Spine mesh_get_surface readback bypass modes. Never hot-unloads, and stays
    /// strictly inert unless CompatConfig.EnableSpinePtrcallPoc is explicitly enabled.
    /// </summary>
    internal static class SpinePtrcallPoc {
        internal const string ExpectedExeSha256 = "8602C26BFFD2937E3841835FD8360EF8E974624A543E05977229FD3D062BE231";
        internal const string ExpectedSpineSha256 = "854D827B8926B00BA6459093033BF0C0898EFA2B6E1C85EB0ABC78CA153EA58C";
        internal const string TargetSpineModuleName = "libspine_godot.windows.template_release.x86_64.dll";
        internal const string PocDllName = "Sts2SpinePtrcallPoc.dll";
        internal const string PocGdextName = "Sts2SpinePtrcallPoc.gdextension";
        internal const double SlowFrameThresholdMs = 16.7;
        internal const int ExeHashReadBufferBytes = 1048576;

        private static readonly object Sync = new object();
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly JsonSerializerOptions JsonWriteOptions = new JsonSerializerOptions { WriteIndented = true };
        private static readonly double SwTicksToMs = 1000.0 / Stopwatch.Frequency;

        private static bool _initialized;
        private static bool _processExitHooked;
        private static bool _loadExtensionAttempted;
        private static bool _slotScanAttempted;
        private static bool _isPinnedUntilExit;
        private static bool _hasCachedSnapshot;
        private static NativeSnapshot _cachedSnapshot;
        private static string _lastStatus = "NotInitialized";
        private static string _lastReason = string.Empty;
        private static string _loadStatusText = string.Empty;
        private static string _modDir = string.Empty;
        private static string _gdextPath = string.Empty;
        private static string _pocDllPath = string.Empty;
        private static string _deinitReportPath = string.Empty;
        private static string _exePath = string.Empty;
        private static string _exeSha256 = string.Empty;
        private static string _spinePath = string.Empty;
        private static string _spineSha256 = string.Empty;
        private static string _actualPocDllSha256 = string.Empty;
        private static string _actualGdextSha256 = string.Empty;
        private static int _activateReturnCode = int.MinValue;
        private static bool _runFaultInjectSelftest;

        private static IntPtr _nativeModuleHandle = IntPtr.Zero;
        private static GetSnapshotDelegate _getSnapshot;
        private static ActivateLiveDelegate _activateLive;
        private static SetDeinitReportPathDelegate _setDeinitReportPath;
        private static ReadTimingTotalsDelegate _readTimingTotals;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int ReadAttributeCounts(out ulong seen, out ulong eligible, out ulong avoided);
        private static ReadAttributeCounts _attributeCounts;

        private static bool TryReadAttributes(out ulong seen, out ulong eligible, out ulong avoided) {
            seen = eligible = avoided = 0;
            return _isPinnedUntilExit && _attributeCounts != null && _attributeCounts(out seen, out eligible, out avoided) != 0;
        }


        private static volatile bool _activeForSampling;
        private static bool _hasPrevFrameSample;
        private static long _prevFrameTimestamp;
        private static ulong _prevScTicks;
        private static ulong _prevSwTicks;
        private static long _slowFrameCount;
        private static long _slowFrameScTicks;
        private static long _slowFrameSwTicks;
        private static ulong _sampledQpcFreq;

        internal static bool IsVerifiedBypassActive { get; private set; }

        internal static bool IsActiveForFrameSampling {
            get { return _activeForSampling; }
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct NativeSnapshot {
            public int EntryCalled;
            public int GetProcOk;
            public int BypassProcsOk;
            public int MbAddOk;
            public int MbGetOk;
            public int MbExtrasOk;
            public int Installed;
            public int PinnedUntilExit;
            public int Mode;
            public int BypassActive;
            public int SelfTestPassed;
            public int SelfTestFaultInjectTested;
            public int SelfTestFaultInjectPassed;
            public int DeinitSeen;
            public int DeinitSidecarWritten;
            public int StatusCode;
            public uint MatchCount;
            public uint NestedMeshGets;  // The original ABI reserved this 32-bit slot.
            public ulong SlotRva;
            public ulong ModuleBase;
            public ulong ModuleSize;
            public ulong QpcFreq;
            public ulong ResolvedFormat;
            public ulong TotalPtrcalls;
            public ulong MeshAddCalls;
            public ulong MeshGetCalls;
            public ulong PairedMeshGetCalls;
            public ulong BypassHits;
            public ulong BypassFallbackCalls;
            public ulong SurfaceCountRejects;
            public ulong CallsiteRejects;
            public ulong ArgShapeRejects;
            public ulong ReentrancySkips;
            public ulong MeshAddRetRva;
            public ulong MeshAddCallerRva;
            public ulong MeshGetRetRva;
            public ulong MeshGetCallerRva;
            public ulong SurfaceCountCalls;
            public ulong SurfaceCountTotalTicks;
            public ulong SurfaceCountMaxUs;
            public ulong SurfaceCountP95Us;
            public ulong SurfaceCountP99Us;
            public ulong StackWalkCalls;
            public ulong StackWalkTotalTicks;
            public ulong StackWalkMaxUs;
            public ulong StackWalkP95Us;
            public ulong StackWalkP99Us;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void GetSnapshotDelegate(out NativeSnapshot snap);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate int ActivateLiveDelegate([MarshalAs(UnmanagedType.LPWStr)] string targetModuleName, int enableBypass, int runFaultInjectSelftest);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
        private delegate void SetDeinitReportPathDelegate([MarshalAs(UnmanagedType.LPWStr)] string path);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void ReadTimingTotalsDelegate(out ulong outScTicks, out ulong outSwTicks, out ulong outQpcFreq);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern IntPtr GetModuleHandleW([MarshalAs(UnmanagedType.LPWStr)] string lpModuleName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern uint GetModuleFileNameW(IntPtr hModule, StringBuilder lpFilename, uint nSize);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        internal static string EvaluatePreconditions(
            bool enabled,
            bool isWin64,
            string exeSha256,
            string spineSha256,
            string pinnedDllSha256,
            string actualDllSha256,
            string pinnedGdextSha256,
            string actualGdextSha256
        ) {
            if (!enabled) return "Disabled";
            if (!isWin64) return "UnsupportedPlatform";
            if (string.IsNullOrEmpty(exeSha256) || !string.Equals(exeSha256, ExpectedExeSha256, StringComparison.OrdinalIgnoreCase)) {
                return "ExeHashMismatch";
            }
            if (string.IsNullOrEmpty(spineSha256) || !string.Equals(spineSha256, ExpectedSpineSha256, StringComparison.OrdinalIgnoreCase)) {
                return "SpineHashMismatch";
            }
            if (string.IsNullOrEmpty(pinnedDllSha256) || string.IsNullOrEmpty(pinnedGdextSha256)) {
                return "PocNotPinned";
            }
            if (string.IsNullOrEmpty(actualDllSha256) || string.IsNullOrEmpty(actualGdextSha256) ||
                !string.Equals(actualDllSha256, pinnedDllSha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(actualGdextSha256, pinnedGdextSha256, StringComparison.OrdinalIgnoreCase)) {
                return "PocArtifactMismatch";
            }
            return "Ready";
        }

        // Only the immutable process image is read by the worker. The mod DLL,
        // manifest and loaded Spine module are still checked immediately before
        // activation, and extension loading remains on the main thread.
        private static Task<string> _pendingDigest;
        private static long _digestStarted;

        internal static string HashExecutable(string path) {
            string sha, final;
            long bytes;
            return TryHashFileSafe(path, false, out sha, out bytes, out final, ExeHashReadBufferBytes)
                ? sha : string.Empty;
        }

        internal static void BeginImageHash() {
            if (!CompatConfig.EnableSpinePtrcallPoc || !OperatingSystem.IsWindows() ||
                RuntimeInformation.ProcessArchitecture != Architecture.X64) return;
            lock (Sync) {
                if (_initialized || _pendingDigest != null) return;
                try {
                    string image = System.Environment.ProcessPath;
                    if (string.IsNullOrEmpty(image)) return;
                    _exePath = image;
                    _digestStarted = Stopwatch.GetTimestamp();
                    _pendingDigest = Task.Run(delegate { return HashExecutable(image); });
                } catch (Exception) {
                    // A scheduler failure still takes the normal synchronous path.
                }
            }
        }

        private static void CompleteImageHash() {
            long wait = Stopwatch.GetTimestamp();
            try {
                if (_pendingDigest == null) {
                    _exePath = System.Environment.ProcessPath ?? string.Empty;
                    _exeSha256 = HashExecutable(_exePath);
                } else {
                    _exeSha256 = _pendingDigest.GetAwaiter().GetResult();
                }
            } catch (Exception ex) {
                _exeSha256 = string.Empty;
                _lastReason = "Image hash error: " + ex.Message;
            } finally {
                _pendingDigest = null;
            }
            if (_digestStarted != 0 && CompatConfig.EnableBasicDiagnostics) {
                Diagnostics.EnqueueNote(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "SPINE_HASH workBeforeJoinMs={0:F1} waitMs={1:F1}",
                    Stopwatch.GetElapsedTime(_digestStarted, wait).TotalMilliseconds,
                    Stopwatch.GetElapsedTime(wait).TotalMilliseconds));
            }
        }

        internal static void TryInitializeOnce(string modAssemblyLocation) {
            lock (Sync) {
                if (_initialized) return;
                _initialized = true;
                _runFaultInjectSelftest = ReadEnvFlag("STS2_SPINE_PTRCALL_POC_FAULT_INJECT_SELFTEST");

                if (!CompatConfig.EnableSpinePtrcallPoc) {
                    _lastStatus = "Disabled";
                    _lastReason = "EnableSpinePtrcallPoc is false.";
                    WriteReportSafeLocked("Init:Disabled");
                    return;
                }

                bool isWin64 = OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
                if (!isWin64) {
                    _lastStatus = "UnsupportedPlatform";
                    _lastReason = "SpinePtrcallPoc Phase 2 requires Windows x64.";
                    GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc skipped: " + _lastStatus);
                    WriteReportSafeLocked("Init:" + _lastStatus);
                    return;
                }

                _modDir = string.IsNullOrEmpty(modAssemblyLocation) ? string.Empty : (Path.GetDirectoryName(modAssemblyLocation) ?? string.Empty);
                _gdextPath = string.IsNullOrEmpty(_modDir) ? string.Empty : Path.Combine(_modDir, PocGdextName);
                _pocDllPath = string.IsNullOrEmpty(_modDir) ? string.Empty : Path.Combine(_modDir, PocDllName);

                CompleteImageHash();

                _spinePath = TryGetLoadedModulePath(TargetSpineModuleName);
                long spineBytes;
                string spineFinal;
                TryHashFileSafe(_spinePath, false, out _spineSha256, out spineBytes, out spineFinal);

                long actualDllBytes = 0;
                string actualDllFinal = string.Empty;
                if (!string.IsNullOrEmpty(_pocDllPath)) {
                    TryHashFileSafe(_pocDllPath, true, out _actualPocDllSha256, out actualDllBytes, out actualDllFinal);
                }

                long actualGdextBytes = 0;
                string actualGdextFinal = string.Empty;
                if (!string.IsNullOrEmpty(_gdextPath)) {
                    TryHashFileSafe(_gdextPath, true, out _actualGdextSha256, out actualGdextBytes, out actualGdextFinal);
                }

                string gate = EvaluatePreconditions(
                    true,
                    isWin64,
                    _exeSha256,
                    _spineSha256,
                    SpinePtrcallPocIdentity.DllSha256,
                    _actualPocDllSha256,
                    SpinePtrcallPocIdentity.GdextSha256,
                    _actualGdextSha256
                );

                if (gate == "PocArtifactMismatch" ||
                    (gate == "Ready" &&
                     (actualDllBytes != SpinePtrcallPocIdentity.DllBytes ||
                      actualGdextBytes != SpinePtrcallPocIdentity.GdextBytes ||
                      HasDotLocalRedirection(_pocDllPath) ||
                      HasDotLocalRedirection(actualDllFinal)))) {
                    _lastStatus = "PocArtifactMismatch";
                    _lastReason = "Missing, tampered, reparse-pointed, or .local-redirected PoC artifact.";
                    GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc skipped: " + _lastStatus + " (" + _lastReason + ")");
                    WriteReportSafeLocked("Init:" + _lastStatus);
                    return;
                }

                if (gate != "Ready") {
                    _lastStatus = gate;
                    _lastReason = BuildMismatchReason(gate);
                    GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc skipped: " + _lastStatus + " (" + _lastReason + ")");
                    WriteReportSafeLocked("Init:" + _lastStatus);
                    return;
                }

                try {
                    _loadExtensionAttempted = true;
                    string gdextArg = Path.GetFullPath(_gdextPath).Replace('\\', '/');
                    GDExtensionManager.LoadStatus loadStatus = GDExtensionManager.LoadExtension(gdextArg);
                    _loadStatusText = loadStatus.ToString();
                    if (loadStatus != GDExtensionManager.LoadStatus.Ok &&
                        loadStatus != GDExtensionManager.LoadStatus.AlreadyLoaded) {
                        _lastStatus = "LoadExtensionFailed";
                        _lastReason = "GDExtensionManager.LoadExtension returned " + _loadStatusText + " for " + gdextArg;
                        GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc load failed: " + _lastReason);
                        WriteReportSafeLocked("Init:LoadExtensionFailed");
                        return;
                    }

                    IntPtr hPoc = GetModuleHandleW(PocDllName);
                    if (hPoc == IntPtr.Zero) {
                        _lastStatus = "NativeModuleNotLoadedByGodot";
                        _lastReason = "GetModuleHandleW returned Zero after LoadExtension for " + PocDllName;
                        GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc load failed: " + _lastReason);
                        WriteReportSafeLocked("Init:NativeModuleNotLoadedByGodot");
                        return;
                    }

                    string loadedPocPath = TryGetModulePathByHandle(hPoc);
                    string expectedPocPath = NormalizeComparisonPath(_pocDllPath);
                    if (string.IsNullOrEmpty(loadedPocPath) ||
                        !string.Equals(NormalizeComparisonPath(loadedPocPath), expectedPocPath, StringComparison.OrdinalIgnoreCase)) {
                        _lastStatus = "LoadedNativePathMismatch";
                        _lastReason = "expected=" + expectedPocPath + ", loaded=" + (loadedPocPath ?? "<empty>");
                        GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc skipped: " + _lastReason);
                        WriteReportSafeLocked("Init:LoadedNativePathMismatch");
                        return;
                    }

                    IntPtr pSnap = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_get_snapshot");
                    IntPtr pAct = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_activate_live");
                    IntPtr pDeinitPath = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_set_deinit_report_path");
                    IntPtr pTiming = NativeLibrary.GetExport(hPoc, "sts2_spine_poc_read_timing_totals");

                    _getSnapshot = (GetSnapshotDelegate)Marshal.GetDelegateForFunctionPointer(pSnap, typeof(GetSnapshotDelegate));
                    _activateLive = (ActivateLiveDelegate)Marshal.GetDelegateForFunctionPointer(pAct, typeof(ActivateLiveDelegate));
                    _setDeinitReportPath = (SetDeinitReportPathDelegate)Marshal.GetDelegateForFunctionPointer(pDeinitPath, typeof(SetDeinitReportPathDelegate));
                    _readTimingTotals = (ReadTimingTotalsDelegate)Marshal.GetDelegateForFunctionPointer(pTiming, typeof(ReadTimingTotalsDelegate));
                    _nativeModuleHandle = hPoc;

                    NativeSnapshot snapBefore;
                    _getSnapshot(out snapBefore);
                    _cachedSnapshot = snapBefore;
                    _hasCachedSnapshot = true;
                    if (snapBefore.EntryCalled == 0 || snapBefore.GetProcOk == 0) {
                        _lastStatus = "EntryNotReady";
                        _lastReason = "entry_called=" + snapBefore.EntryCalled + ", get_proc_ok=" + snapBefore.GetProcOk + ", status=" + snapBefore.StatusCode;
                        ClearUnpinnedNativeDelegatesLocked();
                        GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc skipped: " + _lastReason);
                        WriteReportSafeLocked("Init:EntryNotReady");
                        return;
                    }

                    string reportPath = ReadReportEnvPath();
                    if (!string.IsNullOrEmpty(reportPath)) {
                        _deinitReportPath = reportPath + ".deinit.json";
                        try {
                            string deinitDir = Path.GetDirectoryName(_deinitReportPath);
                            if (!string.IsNullOrEmpty(deinitDir) && !Directory.Exists(deinitDir)) {
                                Directory.CreateDirectory(deinitDir);
                            }
                            if (File.Exists(_deinitReportPath)) {
                                File.Delete(_deinitReportPath);
                            }
                        } catch {}
                        _setDeinitReportPath(_deinitReportPath);
                    }

                    int enableBypass = string.Equals(CompatConfig.SpinePtrcallPocMode, "bypass", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
                    _slotScanAttempted = true;
                    _activateReturnCode = _activateLive(TargetSpineModuleName, enableBypass, _runFaultInjectSelftest ? 1 : 0);

                    NativeSnapshot snapAfter;
                    _getSnapshot(out snapAfter);
                    _cachedSnapshot = snapAfter;
                    _hasCachedSnapshot = true;

                    bool bypassGateFailed = (enableBypass == 1) &&
                        (snapAfter.SelfTestPassed == 0 ||
                         snapAfter.BypassActive == 0 ||
                         (_runFaultInjectSelftest && snapAfter.SelfTestFaultInjectPassed == 0));

                    if (_activateReturnCode != 0 || snapAfter.Installed == 0 || snapAfter.PinnedUntilExit == 0 || bypassGateFailed) {
                        _lastStatus = (snapAfter.Installed != 0 && snapAfter.PinnedUntilExit == 0)
                            ? "ActivateNotPinned"
                            : ("ActivateSkipped:" + _activateReturnCode);
                        _lastReason = "status=" + snapAfter.StatusCode +
                            ", matches=" + snapAfter.MatchCount +
                            ", pinned=" + snapAfter.PinnedUntilExit +
                            ", selftest=" + snapAfter.SelfTestPassed +
                            ", faultInject=" + snapAfter.SelfTestFaultInjectPassed;
                        ClearUnpinnedNativeDelegatesLocked();
                        GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc activate skipped: " + _lastReason);
                        WriteReportSafeLocked("Init:" + _lastStatus);
                        return;
                    }

                    _isPinnedUntilExit = true;
                    _activeForSampling = (_readTimingTotals != null);
                    IntPtr pAttr;
                    if (NativeLibrary.TryGetExport(hPoc, "sts2_spine_poc_attribute_counts", out pAttr))
                        _attributeCounts = (ReadAttributeCounts)Marshal.GetDelegateForFunctionPointer(pAttr, typeof(ReadAttributeCounts));
                    HookProcessExitOnceLocked();
                    IsVerifiedBypassActive = enableBypass == 1;
                    _lastStatus = (enableBypass == 1) ? "InstalledBypass" : "InstalledPassThrough";
                    _lastReason = string.Empty;
                    GD.Print(
                        "[Sts2PerfCompatFix] SpinePtrcallPoc " + (enableBypass == 1 ? "BYPASS" : "PASS-THROUGH") +
                        " installed: load=" + _loadStatusText +
                        " path=" + gdextArg +
                        " matches=" + snapAfter.MatchCount +
                        " pinned=" + snapAfter.PinnedUntilExit +
                        " slotRva=0x" + snapAfter.SlotRva.ToString("X") +
                        " selfTest=" + snapAfter.SelfTestPassed +
                        " faultInject=" + snapAfter.SelfTestFaultInjectTested + "/" + snapAfter.SelfTestFaultInjectPassed +
                        " fmt=0x" + snapAfter.ResolvedFormat.ToString("X")
                    );
                    WriteReportSafeLocked("Init:Installed");
                } catch (Exception ex) {
                    _lastStatus = "Exception";
                    _lastReason = ex.GetType().Name + ": " + ex.Message;
                    ClearUnpinnedNativeDelegatesLocked();
                    GD.PushWarning("[Sts2PerfCompatFix] SpinePtrcallPoc failed safely: " + _lastReason);
                    WriteReportSafeLocked("Init:Exception");
                }
            }
        }

        internal static void RecordFrameBoundary(long callbackStartTicks) {
            ReadTimingTotalsDelegate reader = _readTimingTotals;
            if (!_activeForSampling || reader == null) return;

            ulong scTicks, swTicks, qpcFreq;
            reader(out scTicks, out swTicks, out qpcFreq);
            if (qpcFreq != 0UL) {
                _sampledQpcFreq = qpcFreq;
            }

            if (!_hasPrevFrameSample) {
                _hasPrevFrameSample = true;
                _prevFrameTimestamp = callbackStartTicks;
                _prevScTicks = scTicks;
                _prevSwTicks = swTicks;
                return;
            }

            long dtTicks = callbackStartTicks - _prevFrameTimestamp;
            double frameMs = dtTicks * SwTicksToMs;
            ulong dSc = scTicks >= _prevScTicks ? (scTicks - _prevScTicks) : 0UL;
            ulong dSw = swTicks >= _prevSwTicks ? (swTicks - _prevSwTicks) : 0UL;

            _prevFrameTimestamp = callbackStartTicks;
            _prevScTicks = scTicks;
            _prevSwTicks = swTicks;

            if (frameMs >= SlowFrameThresholdMs) {
                Interlocked.Increment(ref _slowFrameCount);
                if (dSc > 0UL) Interlocked.Add(ref _slowFrameScTicks, (long)dSc);
                if (dSw > 0UL) Interlocked.Add(ref _slowFrameSwTicks, (long)dSw);
            }
        }

        internal static bool IsNativeModuleLoadedInProcessForTests() {
            return GetModuleHandleW(PocDllName) != IntPtr.Zero;
        }

        internal static void ResetForTests() {
            lock (Sync) {
                IsVerifiedBypassActive = false;
                _initialized = false;
                _pendingDigest = null;
                _digestStarted = 0;
                _loadExtensionAttempted = false;
                _slotScanAttempted = false;
                _isPinnedUntilExit = false;
                _hasCachedSnapshot = false;
                _cachedSnapshot = default(NativeSnapshot);
                _lastStatus = "NotInitialized";
                _lastReason = string.Empty;
                _loadStatusText = string.Empty;
                _modDir = string.Empty;
                _gdextPath = string.Empty;
                _pocDllPath = string.Empty;
                _deinitReportPath = string.Empty;
                _exePath = string.Empty;
                _exeSha256 = string.Empty;
                _spinePath = string.Empty;
                _spineSha256 = string.Empty;
                _actualPocDllSha256 = string.Empty;
                _actualGdextSha256 = string.Empty;
                _activateReturnCode = int.MinValue;
                _runFaultInjectSelftest = false;
                _nativeModuleHandle = IntPtr.Zero;
                _getSnapshot = null;
                _activateLive = null;
                _setDeinitReportPath = null;
                _readTimingTotals = null;
                _attributeCounts = null;
                _activeForSampling = false;
                _hasPrevFrameSample = false;
                _prevFrameTimestamp = 0L;
                _prevScTicks = 0UL;
                _prevSwTicks = 0UL;
                Interlocked.Exchange(ref _slowFrameCount, 0L);
                Interlocked.Exchange(ref _slowFrameScTicks, 0L);
                Interlocked.Exchange(ref _slowFrameSwTicks, 0L);
                _sampledQpcFreq = 0UL;
            }
        }

        private static void ClearUnpinnedNativeDelegatesLocked() {
            _activeForSampling = false;
            _isPinnedUntilExit = false;
            _nativeModuleHandle = IntPtr.Zero;
            _getSnapshot = null;
            _activateLive = null;
            _setDeinitReportPath = null;
            _readTimingTotals = null;
            _attributeCounts = null;
        }

        internal static void WriteReportSafe(string stage) {
            lock (Sync) {
                if (!_initialized) return;
                if (!CompatConfig.EnableSpinePtrcallPoc && string.IsNullOrEmpty(ReadReportEnvPath())) return;
                WriteReportSafeLocked(stage);
            }
        }

        internal static string GetStatusSummaryForLog() {
            lock (Sync) {
                if (!_initialized) return "NotInitialized";
                NativeSnapshot snap;
                bool hasSnap = TryReadCurrentSnapshotLocked(out snap);
                bool liveLoaded = (GetModuleHandleW(PocDllName) != IntPtr.Zero);
                if (!hasSnap) {
                    return _lastStatus + "[mode=" + CompatConfig.SpinePtrcallPocMode + ",loadAttempted=" + _loadExtensionAttempted + ",scanAttempted=" + _slotScanAttempted + ",liveLoaded=" + liveLoaded + "]";
                }
                ulong qpcFreq = snap.QpcFreq != 0UL ? snap.QpcFreq : _sampledQpcFreq;
                ulong seen, eligible, avoided;
                string uploads = TryReadAttributes(out seen, out eligible, out avoided)
                    ? ",attrAvoided=" + avoided + "/" + seen + ",attrEligible=" + eligible : string.Empty;
                return _lastStatus +
                    "[mode=" + CompatConfig.SpinePtrcallPocMode +
                    ",bypassActive=" + snap.BypassActive +
                    ",selfTest=" + snap.SelfTestPassed +
                    ",faultInj=" + snap.SelfTestFaultInjectTested + "/" + snap.SelfTestFaultInjectPassed +
                    ",fmt=0x" + snap.ResolvedFormat.ToString("X") +
                    ",matches=" + snap.MatchCount +
                    ",pinned=" + snap.PinnedUntilExit +
                    ",slotRva=0x" + snap.SlotRva.ToString("X") +
                    ",total=" + snap.TotalPtrcalls +
                    ",add=" + snap.MeshAddCalls +
                    ",get=" + snap.MeshGetCalls +
                    ",paired=" + snap.PairedMeshGetCalls +
                    ",bypassHits=" + snap.BypassHits +
                    ",fb=" + snap.BypassFallbackCalls +
                    ",scRej=" + snap.SurfaceCountRejects +
                    ",csRej=" + snap.CallsiteRejects +
                    ",argRej=" + snap.ArgShapeRejects +
                    ",reent=" + snap.ReentrancySkips +
                    ",nestedGet=" + snap.NestedMeshGets +
                    ",readAvoided=" + snap.BypassHits + "/" + (snap.MeshGetCalls + snap.NestedMeshGets) + uploads +
                    ",scUs(tot=" + TicksToUs(snap.SurfaceCountTotalTicks, qpcFreq) + ",p95=" + snap.SurfaceCountP95Us + ",p99=" + snap.SurfaceCountP99Us + ",max=" + snap.SurfaceCountMaxUs + ")" +
                    ",swUs(tot=" + TicksToUs(snap.StackWalkTotalTicks, qpcFreq) + ",p95=" + snap.StackWalkP95Us + ",p99=" + snap.StackWalkP99Us + ",max=" + snap.StackWalkMaxUs + ")" +
                    ",deinit=" + snap.DeinitSeen +
                    ",liveLoaded=" + liveLoaded + "]";
            }
        }

        private static bool TryReadCurrentSnapshotLocked(out NativeSnapshot snap) {
            if (_getSnapshot != null && _isPinnedUntilExit) {
                try {
                    _getSnapshot(out snap);
                    _cachedSnapshot = snap;
                    _hasCachedSnapshot = true;
                    return true;
                } catch {}
            }
            if (_hasCachedSnapshot) {
                snap = _cachedSnapshot;
                return true;
            }
            snap = default(NativeSnapshot);
            return false;
        }

        private static void HookProcessExitOnceLocked() {
            if (_processExitHooked) return;
            _processExitHooked = true;
            AppDomain.CurrentDomain.ProcessExit += delegate {
                WriteReportSafe("ProcessExit");
            };
        }

        private static string ReadReportEnvPath() {
            try {
                string raw = System.Environment.GetEnvironmentVariable("STS2_SPINE_PTRCALL_POC_REPORT");
                return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
            } catch {
                return null;
            }
        }

        private static bool ReadEnvFlag(string name) {
            try {
                string raw = System.Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(raw)) return false;
                bool b;
                return CompatConfig.TryParseBool(raw.Trim(), out b) && b;
            } catch {
                return false;
            }
        }

        private static ulong TicksToUs(ulong ticks, ulong freq) {
            if (ticks == 0UL || freq == 0UL) return 0UL;
            ulong q = ticks / freq;
            ulong r = ticks % freq;
            return q * 1000000UL + (r * 1000000UL) / freq;
        }

        private static Dictionary<string, object> BuildTimingDict(
            ulong calls,
            ulong totalTicks,
            ulong maxUs,
            ulong p95Us,
            ulong p99Us,
            ulong slowFrameTicks,
            ulong qpcFreq
        ) {
            var d = new Dictionary<string, object>();
            d["calls"] = calls;
            d["total"] = TicksToUs(totalTicks, qpcFreq);
            d["max"] = maxUs;
            d["p95"] = p95Us;
            d["p99"] = p99Us;
            d["inSlowFrames"] = TicksToUs(slowFrameTicks, qpcFreq);
            return d;
        }

        private static void WriteReportSafeLocked(string stage) {
            string reportPath = ReadReportEnvPath();
            if (string.IsNullOrEmpty(reportPath)) return;

            NativeSnapshot snap;
            bool hasSnap = TryReadCurrentSnapshotLocked(out snap);
            IntPtr livePocHandle = GetModuleHandleW(PocDllName);
            bool livePocLoaded = (livePocHandle != IntPtr.Zero);
            string livePocLoadedPath = livePocLoaded ? TryGetModulePathByHandle(livePocHandle) : string.Empty;
            ulong qpcFreq = snap.QpcFreq != 0UL ? snap.QpcFreq : _sampledQpcFreq;
            long slowFrames = Interlocked.Read(ref _slowFrameCount);
            ulong slowScTicks = (ulong)Math.Max(0L, Interlocked.Read(ref _slowFrameScTicks));
            ulong slowSwTicks = (ulong)Math.Max(0L, Interlocked.Read(ref _slowFrameSwTicks));

            try {
                string dir = Path.GetDirectoryName(reportPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) {
                    Directory.CreateDirectory(dir);
                }

                var payload = new Dictionary<string, object>();
                payload["stage"] = stage ?? string.Empty;
                payload["enabled"] = CompatConfig.EnableSpinePtrcallPoc;
                payload["mode"] = CompatConfig.SpinePtrcallPocMode ?? "passthrough";
                payload["status"] = _lastStatus;
                payload["reason"] = _lastReason;
                payload["loadStatus"] = _loadStatusText;
                payload["loadExtensionAttempted"] = _loadExtensionAttempted;
                payload["slotScanAttempted"] = _slotScanAttempted;
                payload["modDir"] = _modDir;
                payload["gdextensionPath"] = _gdextPath;
                payload["pocDllPath"] = _pocDllPath;
                payload["deinitReportPath"] = _deinitReportPath;
                payload["exePath"] = _exePath;
                payload["exeSha256"] = _exeSha256;
                payload["spinePath"] = _spinePath;
                payload["spineSha256"] = _spineSha256;
                payload["pinnedDllSha256"] = SpinePtrcallPocIdentity.DllSha256;
                payload["actualDllSha256"] = _actualPocDllSha256;
                payload["pinnedGdextSha256"] = SpinePtrcallPocIdentity.GdextSha256;
                payload["actualGdextSha256"] = _actualGdextSha256;
                payload["activateReturnCode"] = _activateReturnCode;
                payload["nativeModuleLoaded"] = livePocLoaded;
                payload["nativeModuleLoadedInProcess"] = livePocLoaded;
                payload["nativeModuleLoadedPath"] = livePocLoadedPath;
                payload["pinnedConfirmed"] = _isPinnedUntilExit;
                payload["hasSnapshot"] = hasSnap;
                payload["entryCalled"] = snap.EntryCalled;
                payload["getProcOk"] = snap.GetProcOk;
                payload["bypassProcsOk"] = snap.BypassProcsOk;
                payload["mbAddOk"] = snap.MbAddOk;
                payload["mbGetOk"] = snap.MbGetOk;
                payload["mbExtrasOk"] = snap.MbExtrasOk;
                payload["installed"] = snap.Installed;
                payload["pinnedUntilExit"] = snap.PinnedUntilExit;
                payload["bypassMode"] = snap.Mode;
                payload["bypassActive"] = snap.BypassActive;
                payload["selfTestPassed"] = snap.SelfTestPassed;
                payload["selfTestFaultInjectTested"] = snap.SelfTestFaultInjectTested;
                payload["selfTestFaultInjectPassed"] = snap.SelfTestFaultInjectPassed;
                payload["deinitSeen"] = snap.DeinitSeen;
                payload["deinitSidecarWritten"] = snap.DeinitSidecarWritten;
                payload["nativeStatusCode"] = snap.StatusCode;
                payload["matchCount"] = snap.MatchCount;
                payload["slotRvaHex"] = "0x" + snap.SlotRva.ToString("X");
                payload["moduleBaseHex"] = "0x" + snap.ModuleBase.ToString("X");
                payload["moduleSize"] = snap.ModuleSize;
                payload["qpcFreq"] = qpcFreq;
                payload["resolvedFormatHex"] = "0x" + snap.ResolvedFormat.ToString("X");
                payload["totalPtrcalls"] = snap.TotalPtrcalls;
                payload["meshAddCalls"] = snap.MeshAddCalls;
                payload["meshGetCalls"] = snap.MeshGetCalls;
                payload["pairedMeshGetCalls"] = snap.PairedMeshGetCalls;
                payload["bypassHits"] = snap.BypassHits;
                payload["nestedMeshGets"] = snap.NestedMeshGets;
                payload["meshReadsObserved"] = snap.MeshGetCalls + snap.NestedMeshGets;
                ulong seen, eligible, avoided;
                if (TryReadAttributes(out seen, out eligible, out avoided)) {
                    payload["attributeUpdates"] = seen;
                    payload["attributeEligible"] = eligible;
                    payload["attributeAvoided"] = avoided;
                }
                payload["bypassFallbackCalls"] = snap.BypassFallbackCalls;
                payload["surfaceCountRejects"] = snap.SurfaceCountRejects;
                payload["callsiteRejects"] = snap.CallsiteRejects;
                payload["argShapeRejects"] = snap.ArgShapeRejects;
                payload["reentrancySkips"] = snap.ReentrancySkips;
                payload["meshAddRetRvaHex"] = "0x" + snap.MeshAddRetRva.ToString("X");
                payload["meshAddCallerRvaHex"] = "0x" + snap.MeshAddCallerRva.ToString("X");
                payload["meshGetRetRvaHex"] = "0x" + snap.MeshGetRetRva.ToString("X");
                payload["meshGetCallerRvaHex"] = "0x" + snap.MeshGetCallerRva.ToString("X");
                payload["slowFrameThresholdMs"] = SlowFrameThresholdMs;
                payload["slowFrameCount"] = slowFrames;
                payload["surfaceCountUs"] = BuildTimingDict(
                    snap.SurfaceCountCalls,
                    snap.SurfaceCountTotalTicks,
                    snap.SurfaceCountMaxUs,
                    snap.SurfaceCountP95Us,
                    snap.SurfaceCountP99Us,
                    slowScTicks,
                    qpcFreq
                );
                payload["stackWalkUs"] = BuildTimingDict(
                    snap.StackWalkCalls,
                    snap.StackWalkTotalTicks,
                    snap.StackWalkMaxUs,
                    snap.StackWalkP95Us,
                    snap.StackWalkP99Us,
                    slowSwTicks,
                    qpcFreq
                );

                string json = JsonSerializer.Serialize(payload, JsonWriteOptions);
                File.WriteAllText(reportPath, json, Utf8NoBom);
            } catch {}
        }

        private static string BuildMismatchReason(string gate) {
            if (gate == "ExeHashMismatch") return "actual=" + (_exeSha256 ?? "<missing>");
            if (gate == "SpineHashMismatch") return "actual=" + (_spineSha256 ?? "<missing>");
            if (gate == "PocNotPinned") return "Build lacks pinned PoC identity.";
            return gate;
        }

        private static string TryGetLoadedModulePath(string moduleName) {
            if (string.IsNullOrEmpty(moduleName)) return string.Empty;
            try {
                IntPtr hMod = GetModuleHandleW(moduleName);
                return TryGetModulePathByHandle(hMod);
            } catch {
                return string.Empty;
            }
        }

        private static string TryGetModulePathByHandle(IntPtr hMod) {
            if (hMod == IntPtr.Zero) return string.Empty;
            try {
                var sb = new StringBuilder(4096);
                uint len = GetModuleFileNameW(hMod, sb, (uint)sb.Capacity);
                if (len == 0 || len >= sb.Capacity) return string.Empty;
                return sb.ToString();
            } catch {
                return string.Empty;
            }
        }

        private static string NormalizeComparisonPath(string path) {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            string p = path.Trim();
            if (p.StartsWith("\\\\?\\", StringComparison.Ordinal)) {
                p = p.Substring(4);
            }
            try {
                return Path.GetFullPath(p);
            } catch {
                return p.Replace('/', '\\');
            }
        }

        private static bool HasDotLocalRedirection(string path) {
            if (string.IsNullOrEmpty(path)) return false;
            try {
                return File.Exists(path + ".local") || Directory.Exists(path + ".local");
            } catch {
                return true;
            }
        }

        internal static bool TryHashFileSafe(string path, bool rejectReparsePoint, out string sha256, out long byteLen, out string finalPath, int bufferSize = 4096) {
            sha256 = string.Empty;
            byteLen = 0;
            finalPath = string.Empty;
            if (string.IsNullOrEmpty(path)) return false;
            int effectiveBufferSize = bufferSize > 0 ? bufferSize : 4096;
            try {
                if (!File.Exists(path)) return false;
                if (rejectReparsePoint && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) {
                    return false;
                }
                using (var fs = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read, effectiveBufferSize)) {
                    byteLen = fs.Length;
                    sha256 = Convert.ToHexString(SHA256.HashData(fs));
                    var sb = new StringBuilder(32768);
                    uint len = GetFinalPathNameByHandleW(fs.SafeFileHandle, sb, (uint)sb.Capacity, 0);
                    if (len == 0 || len >= sb.Capacity) return false;
                    finalPath = sb.ToString();
                }
                return true;
            } catch {
                sha256 = string.Empty;
                byteLen = 0;
                finalPath = string.Empty;
                return false;
            }
        }
    }
}