using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    [ModInitializer("Initialize")]
    public static class ModEntry {
        private static readonly object InitSync = new object();
        private static Harmony _harmony;
        private static PatchRegistry _registry;
        private static bool _assemblyHookAttached;

        public static void Initialize() {
            bool firstInit = false;
            lock (InitSync) {
                if (_harmony == null) {
                    _harmony = new Harmony("local.sts2.perfcompatfix");
                    _registry = new PatchRegistry(_harmony);
                    firstInit = true;
                }
            }

            if (!firstInit) {
                GD.Print("[Sts2PerfCompatFix] Duplicate Initialize() ignored safely.");
                DrainPendingAssembliesOnMainThread();
                return;
            }

            Diagnostics.MainThreadId = Thread.CurrentThread.ManagedThreadId;
            ModFiles.Initialize();
            PerfModConfig.RegisterAndSync();
            string asmLoc = null;
            try { asmLoc = typeof(ModEntry).Assembly.Location; } catch {}
            CompatConfig.ApplyLocalFileOverrides(asmLoc, false);
            PerfModConfig.InitializeCrashPreference(asmLoc);
            SpinePtrcallPoc.BeginImageHash();
            GD.Print("[Sts2PerfCompatFix] Initializing " + CompatConfig.ModVersion + " (" + CompatConfig.BatchTag + ") " + Diagnostics.GetModBinaryIdentity() + " cfg=" + CompatConfig.ConfigSourceTag + "...");
            if (CompatConfig.ConfigSourceTag != null && CompatConfig.ConfigSourceTag.IndexOf("CfgReadError", StringComparison.Ordinal) >= 0) {
                GD.PushWarning("[Sts2PerfCompatFix] Config read error, using active defaults: " + CompatConfig.ConfigSourceTag);
            }

            string serverGcWarn = BuildServerGcWarningIfNeeded(GCSettings.IsServerGC);
            if (serverGcWarn != null) {
                GD.PushWarning(serverGcWarn);
            }

            Diagnostics.InitSessionWriter();
            if (serverGcWarn != null) {
                Diagnostics.EnqueueNote("[SERVER_GC_WARNING] " + serverGcWarn);
            }
            Diagnostics.InitClrGcMonitor();
            ExclusiveFullscreenAdapter.TryInstall(_registry);
            SpineAutoPlayerAdapter.TryInstall(_registry);
            BackupTextAdapter.TryInstall(_registry);
            CardColorAdapter.TryInstall(_registry);
            CardPoolAdapter.TryInstall(_registry);
            VanillaTelemetryAdapter.TryInstallVanilla(_registry, AttachMonitorAction);
            SharedPreloadAndCombatHooks.TryInstall(_registry);
            HarmonyModuleCacheAdapter.TryInstall(_registry);
            CombatStateHookCapacityAdapter.TryInstall(_registry);
            CombatStatePlayersSnapshotAdapter.TryInstall(_registry);
            CombatModSubscribersAdapter.TryInstallBaseLib(_registry);
            RunExternalPortraitWarmupAdapter.TryInstall(_registry);
            RunAssets.Install(_registry);
            CombatTextureReuse.Install(_registry);
            CombatTextureReuse.InstallConsumption(_registry);
            LabelMetrics.Install(_registry);
            PreloadGcThrottleAdapter.TryInstall(_registry);
            GodotStringNameAsciiAdapter.TryInstall(_registry);
            RichTextSineAdapter.ArmDeferredInstall();

            if (!_assemblyHookAttached) {
                _assemblyHookAttached = true;
                AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoad;
            }

            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < loaded.Length; i++) {
                TryInstallModAdapter(loaded[i], allowSpirePokerWarmup: true);
            }

            SpinePtrcallPoc.TryInitializeOnce(asmLoc);
            Diagnostics.LogHookSummary(_registry);
            AttachMonitorAction();
        }

        internal static string BuildServerGcWarningIfNeeded(bool isServerGc) {
            if (!isServerGc) return null;
            return "[Sts2PerfCompatFix] NOTICE: .NET Server GC is active (gc=Server). " +
                   "Workstation GC is typically the game's default mode; Server GC may show longer GC pauses in some setups. " +
                   "This mod does not modify game runtimeconfig or GC settings.";
        }

        private static void AttachMonitorAction() {
            Diagnostics.AttachFrameMonitor(DrainPendingAssembliesOnMainThread);
        }

        private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args) {
            if (!Diagnostics.IsShuttingDown && args != null && args.LoadedAssembly != null) {
                HarmonyModuleCacheAdapter.OnAssemblyLoadEvent();
                if (_registry != null) {
                    // The existing frame monitor drains this even with diagnostics off.
                    // AssemblyLoad can run on a loader thread or during teardown.
                    _registry.EnqueueAssemblyLoad(args.LoadedAssembly);
                }
            }
        }

        internal static void DetachAssemblyHook() {
            if (!_assemblyHookAttached) return;
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoad;
            _assemblyHookAttached = false;
        }

        private static void DrainPendingAssembliesOnMainThread() {
            if (Diagnostics.IsShuttingDown || _registry == null || Thread.CurrentThread.ManagedThreadId != Diagnostics.MainThreadId) return;
            TemporaryTimers.Pump(_registry);
            GodotStringNameAsciiAdapter.TryRunNativeSelfTestOnceOnMainThread();
            // Must run independently of whether _registry has unexamined mod assemblies pending.
            HarmonyModuleCacheAdapter.TryPumpSafeRebuild();
            bool patchedAny = LegacyTrackInput.InstallWhenReady(_registry);
            if (RichTextSineAdapter.TryCompleteDeferredInstall(_registry)) {
                patchedAny = true;
            }
            if (SpirePokerSilhouetteMaskAdapter.TryCompleteDeferredInstall(_registry)) {
                patchedAny = true;
            }
            if (SpirePokerAsyncLogAdapter.TryCompleteDeferredInstall(_registry)) {
                patchedAny = true;
            }
            if (RegentScopeAdapter.TryCompleteDeferredInstall(_registry)) {
                patchedAny = true;
            }
            if (RegentPortraitAdapter.TryCompleteDeferredInstall(_registry)) {
                patchedAny = true;
            }
            if (CombatModSubscribersAdapter.TryCompleteDeferredInstall(_registry)) {
                patchedAny = true;
            }
            List<Assembly> pending = _registry.DrainPendingAssemblies();
            if (pending != null && pending.Count > 0) {
                for (int i = 0; i < pending.Count; i++) {
                    if (TryInstallModAdapter(pending[i])) {
                        patchedAny = true;
                    }
                }
            }
            if (patchedAny) {
                Diagnostics.LogHookSummary(_registry);
            }
        }

        private static bool TryInstallModAdapter(Assembly asm, bool allowSpirePokerWarmup = false) {
            if (asm == null || _registry == null) return false;
            string name = asm.GetName().Name;
            if (string.IsNullOrEmpty(name)) return false;

            if (string.Equals(name, "QuickRestart", StringComparison.OrdinalIgnoreCase)) {
                QuickRestartAdapter.TryInstall(asm, _registry);
                return true;
            }
            if (string.Equals(name, "SpirePoker", StringComparison.OrdinalIgnoreCase)) {
                SpirePokerAdapter.TryInstall(asm, _registry, allowSpirePokerWarmup);
                SpirePokerLiteralCacheAdapter.TryInstall(asm, _registry);
                SpirePokerAsyncLogAdapter.ArmDeferredInstall(asm);
                SpirePokerRuntimeAdapter.TryInstall(asm, _registry);
                SpirePokerSilhouetteMaskAdapter.ArmDeferredInstall(asm);
                SharedPreloadAndCombatHooks.TryInstallSpirePokerPlayFxTelemetry(asm, _registry);
                return true;
            }
            if (string.Equals(name, "CombatSolver", StringComparison.OrdinalIgnoreCase)) {
                VanillaTelemetryAdapter.TryInstallCombatSolverTelemetry(asm, _registry);
                return true;
            }
            if (string.Equals(name, "RegentCardsAnimeRework", StringComparison.OrdinalIgnoreCase)) {
                RegentFontLookupAdapter.TryInstall(asm, _registry);
                RegentScopeAdapter.TryInstall(asm, _registry);
                RegentPortraitAdapter.TryInstall(asm, _registry);
                RegentFrameMaskSafetyAdapter.TryInstall(asm, _registry);
                RegentTextAndTinyCardAdapter.TryInstall(asm, _registry);
                return true;
            }
            if (string.Equals(name, "Merchant2CuteII", StringComparison.OrdinalIgnoreCase)) {
                if (CompatConfig.EnableHarmonyModuleCache) ModLookupAdapter.TryInstall(asm, _registry, true);
                return true;
            }
            if (string.Equals(name, "ClaudeFool", StringComparison.OrdinalIgnoreCase)) {
                ClaudeFoolAdapter.TryInstall(asm, _registry);
                return true;
            }
            if (string.Equals(name, "RegentFX", StringComparison.OrdinalIgnoreCase)) {
                RegentFxAdapter.TryInstall(asm, _registry);
                return true;
            }
            if (string.Equals(name, "BaseLib", StringComparison.OrdinalIgnoreCase)) {
                CombatModSubscribersAdapter.TryInstallBaseLib(_registry);
                return true;
            }
            if (string.Equals(name, "GensokyoSpire", StringComparison.OrdinalIgnoreCase)) {
                CombatModSubscribersAdapter.ArmGensokyoSpire(asm);
                return true;
            }
            return false;
        }
    }
}
