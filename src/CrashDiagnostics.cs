using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using OS = Godot.OS;

namespace Sts2PerfCompatFix {
    internal static class CrashDiagnostics {
        private static readonly object Sync = new object();
        private static bool initialized;
        private static bool desired;
        private static bool running;
        private static ManualResetEvent stop;
        private static int helperPid;
        private static int launches;
        private static string status = "Off";
        private static string assemblyLocation;
        internal static event Action StateChanged;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);

        internal static void Initialize(string location) {
            lock (Sync) {
                assemblyLocation = location;
                initialized = true;
                if (desired) StartLocked();
            }
        }

        internal static void Request(bool enabled) {
            lock (Sync) {
                if (desired == enabled) return;
                desired = enabled;
                if (!initialized) return;
                if (enabled) {
                    if (!running) StartLocked();
                } else if (running) {
                    if (stop != null) stop.Set();
                    MarkStoppingLocked();
                } else {
                    SetStatusLocked("Off");
                }
            }
        }

        private static void StartLocked() {
            if (running) return;
            running = true;
            SetStatusLocked("Starting");
            Task.Run((Action)Run);
        }

        private static void Run() {
            while (true) {
                lock (Sync) {
                    if (!desired) { running = false; SetStatusLocked("Off"); return; }
                    stop = new ManualResetEvent(false);
                    SetStatusLocked("Starting");
                }
                string failure = null;
                string failureState = "Unavailable";
                try { RunHelper(stop); }
                catch (FileNotFoundException error) { failureState = "Missing"; failure = error.Message; }
                catch (CryptographicException error) { failureState = "Untrusted"; failure = error.Message; }
                catch (Exception error) { failure = error.Message; }
                lock (Sync) {
                    bool stopped = stop.WaitOne(0);
                    stop.Dispose();
                    stop = null;
                    helperPid = 0;
                    if (desired && stopped) continue;
                    running = false;
                    SetStatusLocked(desired ? failureState : "Off");
                    if (failure != null) Console.WriteLine("[Sts2PerfCompatFix] Crash diagnostics: " + failure);
                    return;
                }
            }
        }

        private static void RunHelper(ManualResetEvent cancelled) {
            if (cancelled.WaitOne(0)) return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new PlatformNotSupportedException("Crash capture requires Windows x64.");
            string directory = string.IsNullOrEmpty(assemblyLocation) ? null : Path.GetDirectoryName(assemblyLocation);
            string program = string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, "Sts2CrashCapture.exe");
            if (program == null || !File.Exists(program)) throw new FileNotFoundException("Sts2CrashCapture.exe is missing beside the mod DLL.");
            if (string.IsNullOrEmpty(CrashCaptureIdentity.Sha256))
                throw new CryptographicException("The build does not contain a trusted capture helper identity.");
            string profile = OS.GetUserDataDir();
            using (Process game = Process.GetCurrentProcess()) {
                var start = new ProcessStartInfo(program) {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                    RedirectStandardOutput = true, WorkingDirectory = Environment.SystemDirectory
                };
                start.ArgumentList.Add(game.Id.ToString());
                start.ArgumentList.Add(game.StartTime.ToFileTimeUtc().ToString());
                start.ArgumentList.Add(game.MainModule.FileName);
                start.ArgumentList.Add(profile);
                if (cancelled.WaitOne(0)) return;
                // Deny writes and deletion until Windows has loaded the verified image.
                if ((File.GetAttributes(program) & FileAttributes.ReparsePoint) != 0)
                    throw new CryptographicException("The capture helper is a filesystem link.");
                using (Process helper = new Process { StartInfo = start })
                using (var image = new FileStream(program, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                    if (image.Length != CrashCaptureIdentity.Bytes ||
                        !string.Equals(Convert.ToHexString(SHA256.HashData(image)), CrashCaptureIdentity.Sha256, StringComparison.Ordinal))
                        throw new CryptographicException("The capture helper does not match this mod build.");
                    var pinnedPath = new StringBuilder(32768);
                    uint length = GetFinalPathNameByHandleW(image.SafeFileHandle, pinnedPath, (uint)pinnedPath.Capacity, 0);
                    if (length == 0 || length >= pinnedPath.Capacity)
                        throw new CryptographicException("Unable to resolve the verified capture helper.");
                    start.FileName = pinnedPath.ToString();
                    // A machine can enable .local redirection even with an embedded manifest.
                    if (File.Exists(start.FileName + ".local") || Directory.Exists(start.FileName + ".local"))
                        throw new CryptographicException("Unexpected DLL redirection beside the capture helper.");
                    if (cancelled.WaitOne(0)) return;
                    if (!helper.Start()) throw new InvalidOperationException("Unable to start capture helper.");
                    SuperviseStartedHelper(helper, cancelled, delegate {
                        image.Dispose();
                        lock (Sync) {
                            helperPid = helper.Id;
                            launches++;
                        }
                        bool storageUnavailable = false;
                        helper.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e) {
                            bool failedToSave = e.Data == "storage-unavailable" || e.Data == "report-source-unavailable";
                            if (failedToSave) storageUnavailable = true;
                            if (e.Data == "game-monitor-ready" || failedToSave) {
                                lock (Sync) {
                                    if (ReferenceEquals(cancelled, stop) && !cancelled.WaitOne(0) &&
                                        status != "Stopping" && status != "StopUnconfirmed")
                                        SetStatusLocked(storageUnavailable ? "Storage" : "On");
                                }
                            }
                            if (e.Data != null) Console.WriteLine("[Sts2PerfCompatFix] Crash helper: " + e.Data);
                        };
                        helper.BeginOutputReadLine();
                    }, delegate { lock (Sync) { MarkStoppingLocked(); } },
                       delegate { lock (Sync) { SetStatusLocked("StopUnconfirmed"); } });
                    if (helper.ExitCode != 0) throw new InvalidOperationException("Capture helper exited with " + helper.ExitCode + ".");
                }
            }
        }

        internal static void SuperviseStartedHelper(Process helper, WaitHandle cancelled, Action beginMonitoring, Action stopping, Action stopUnconfirmed) {
            try {
                using (var exited = new ManualResetEvent(false)) {
                    EventHandler onExit = delegate { try { exited.Set(); } catch (ObjectDisposedException) {} };
                    helper.Exited += onExit;
                    try {
                        beginMonitoring();
                        helper.EnableRaisingEvents = true;
                        WaitHandle.WaitAny(new WaitHandle[] { cancelled, exited });
                    } finally { helper.Exited -= onExit; }
                }
            } finally {
                stopping();
                // EOF requests a cooperative stop, even if setting up monitoring failed.
                // This worker keeps ownership until exit is confirmed. A pending enable
                // request cannot start another helper during this loop.
                bool pipeClosed = false;
                while (true) {
                    if (!pipeClosed) {
                        try {
                            helper.StandardInput.BaseStream.Dispose();
                            pipeClosed = true;
                        } catch (Exception) { stopUnconfirmed(); }
                    }
                    try {
                        if (helper.WaitForExit(5000)) break;
                    } catch (Exception) {
                        stopUnconfirmed();
                        Thread.Sleep(1000);
                        continue;
                    }
                    stopUnconfirmed();
                }
            }
        }

        private static void MarkStoppingLocked() {
            if (status != "StopUnconfirmed") SetStatusLocked("Stopping");
        }

        internal static string SnapshotForIsolation() {
            lock (Sync) { return status + ":" + helperPid + ":" + launches; }
        }

        internal static string Status { get { lock (Sync) { return status; } } }

        private static void SetStatusLocked(string next) {
            if (status == next) return;
            status = next;
            Action handler = StateChanged;
            if (handler != null) {
                // A settings UI notification must not interrupt process cleanup.
                try { handler(); } catch (Exception) {}
            }
        }
    }
}
