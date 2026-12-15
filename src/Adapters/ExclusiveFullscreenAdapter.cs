using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Godot;
using MegaCrit.Sts2.Core.Nodes;

namespace Sts2PerfCompatFix {
    // The game owns the window, selected screen, vsync, scaling and saved preference.
    // Only refine a fullscreen mode it has already applied. Never poll the render loop.
    internal static class ExclusiveFullscreenAdapter {
        private const string Key = "ExclusiveFullscreen";
        private const string Target = "NGame.ApplyDisplaySettings()";
        private static bool _pending;
        private static bool _failed;

        internal static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableExclusiveFullscreen || !OperatingSystem.IsWindows() || registry == null) return;
            bool ok = registry.InstallAdapter(Key, delegate(List<AppliedHarmonyPatch> applied) {
                string error;
                MethodInfo original = MethodLookup.ResolveNonGenericMethodExact(typeof(NGame), "ApplyDisplaySettings",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(void), Type.EmptyTypes, out error);
                if (original == null) {
                    registry.Record(Key, Target, HookInstallStatus.Unsupported, error ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo after = typeof(ExclusiveFullscreenAdapter).GetMethod("AfterDisplaySettings",
                    BindingFlags.NonPublic | BindingFlags.Static);
                return after != null && registry.TryPatchExact(Key, Target, original, false, typeof(void),
                    Type.EmptyTypes, null, after, null, applied) ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
            // MLM can set up its own fullscreen before the game reapplies the
            // saved preferences. Leave the launcher alone. For late installation,
            // also check the final mode once when startup has settled.
            if (!ok) return;
            try {
                WatchStartup();
            } catch (Exception ex) {
                // A missing startup API must not stop other adapters or the settings hook.
                GD.PushWarning("[Sts2PerfCompatFix] Skipping initial display check. " + ex.Message);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void WatchStartup() {
            var game = NGame.Instance;
            if (game == null) return;
            var startup = game.GameStartupComplete;
            if (startup == null) return;
            if (startup.IsCompleted) Schedule();
            else startup.GetAwaiter().OnCompleted(Schedule);
        }

        private static void AfterDisplaySettings(bool __runOriginal) {
            if (__runOriginal) Schedule();
        }

        private static void Schedule() {
            if (_failed || _pending || Diagnostics.IsShuttingDown ||
                Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) return;
            try {
                _pending = true;
                Callable.From(new Action(Apply)).CallDeferred();
            } catch (Exception ex) {
                _pending = false;
                Fail(ex.Message);
            }
        }

        private static void Apply() {
            bool changing = false;
            try {
                if (_failed || Diagnostics.IsShuttingDown || !CompatConfig.EnableExclusiveFullscreen ||
                    !string.Equals(DisplayServer.GetName(), "Windows", StringComparison.OrdinalIgnoreCase) ||
                    DisplayServer.WindowGetMode() != DisplayServer.WindowMode.Fullscreen ||
                    DisplayServer.GetWindowList().Length != 1) return;
                int screen = DisplayServer.WindowGetCurrentScreen();
                Vector2I size = DisplayServer.WindowGetSize();
                if (screen < 0 || screen >= DisplayServer.GetScreenCount() || size.X <= 0 || size.Y <= 0 ||
                    size != DisplayServer.ScreenGetSize(screen)) return;

                changing = true;
                DisplayServer.WindowSetMode(DisplayServer.WindowMode.ExclusiveFullscreen);
                if (DisplayServer.WindowGetMode() != DisplayServer.WindowMode.ExclusiveFullscreen)
                    throw new InvalidOperationException("Mode unavailable");
                if (DisplayServer.WindowGetCurrentScreen() != screen || DisplayServer.WindowGetSize() != size)
                    throw new InvalidOperationException("Unexpected screen or size change");
                changing = false;
                GD.Print("[Sts2PerfCompatFix] Exclusive fullscreen active on screen " + screen + " at " + size);
            } catch (Exception ex) {
                if (changing) {
                    try {
                        if (DisplayServer.WindowGetMode() != DisplayServer.WindowMode.Fullscreen)
                            DisplayServer.WindowSetMode(DisplayServer.WindowMode.Fullscreen);
                    } catch (Exception restoreError) {
                        Fail(ex.Message + ". Restore failed. " + restoreError.Message);
                        return;
                    }
                }
                Fail(ex.Message);
            } finally {
                _pending = false;
            }
        }

        private static void Fail(string reason) {
            _failed = true;
            GD.PushWarning("[Sts2PerfCompatFix] Exclusive fullscreen disabled for this session. " + reason);
        }
    }
}
