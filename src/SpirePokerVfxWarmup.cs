using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace Sts2PerfCompatFix {
    internal struct WarmGateScope {
        public bool Active;
    }

    internal static class SpirePokerVfxWarmup {
        private sealed class GodotWarmupHost : IWarmupHost {
            private readonly Func<string, Texture2D> _nativeLoadTex;
            private readonly Func<string, Shader> _nativeLoadShader;
            private readonly Dictionary<string, Resource> _nativeCache;

            public GodotWarmupHost(
                Func<string, Texture2D> nativeLoadTex,
                Func<string, Shader> nativeLoadShader,
                Dictionary<string, Resource> nativeCache
            ) {
                _nativeLoadTex = nativeLoadTex;
                _nativeLoadShader = nativeLoadShader;
                _nativeCache = nativeCache;
            }

            public bool TryGetCacheEntry(string path, out object value) {
                Resource res;
                if (_nativeCache.TryGetValue(path, out res)) {
                    value = res;
                    return true;
                }
                value = null;
                return false;
            }

            public void RemoveCacheEntry(string path) {
                _nativeCache.Remove(path);
            }

            public bool FileExists(string path) {
                return ResourceLoader.Exists(path);
            }

            public WarmThreadLoadStatus GetThreadLoadStatus(string path) {
                ResourceLoader.ThreadLoadStatus st = ResourceLoader.LoadThreadedGetStatus(path);
                if (st == ResourceLoader.ThreadLoadStatus.InProgress) return WarmThreadLoadStatus.InProgress;
                if (st == ResourceLoader.ThreadLoadStatus.Failed) return WarmThreadLoadStatus.Failed;
                if (st == ResourceLoader.ThreadLoadStatus.Loaded) return WarmThreadLoadStatus.Loaded;
                return WarmThreadLoadStatus.InvalidResource;
            }

            public bool RequestThreadedLoad(string path) {
                return ResourceLoader.LoadThreadedRequest(path, "", false, ResourceLoader.CacheMode.Reuse) == Error.Ok;
            }

            public object LoadThreadedGet(string path) {
                return ResourceLoader.LoadThreadedGet(path);
            }

            public object InvokeNativeLoad(string path, WarmAssetKind kind) {
                if (kind == WarmAssetKind.Shader) {
                    return _nativeLoadShader(path);
                }
                return _nativeLoadTex(path);
            }

            public bool IsValidInstance(object obj) {
                GodotObject go = obj as GodotObject;
                return go != null && GodotObject.IsInstanceValid(go);
            }

            public bool MatchesExpectedType(object obj, WarmAssetKind kind) {
                if (kind == WarmAssetKind.Shader) {
                    return obj is Shader;
                }
                return obj is Texture2D;
            }

            public long GetTimestamp() {
                return Stopwatch.GetTimestamp();
            }
        }

        // Exact shader + textures loaded synchronously in SpirePoker.Ui.PlayFx.SpawnCarry, Effect.Create, and PlayFx+Tex.Load (43 items)
        internal static readonly string[] VfxAssetPaths = new string[] {
            "res://SpirePoker/shaders/pfx.gdshader",
            "res://SpirePoker/images/enchantments/starrune_prominence.png",
            "res://SpirePoker/images/vfx/pfx_streak.png",
            "res://SpirePoker/images/vfx/pfx_fire_ring.png",
            "res://SpirePoker/images/vfx/pfx_ring.png",
            "res://SpirePoker/images/vfx/pfx_droplet.png",
            "res://SpirePoker/images/vfx/pfx_splash.png",
            "res://SpirePoker/images/vfx/pfx_star4.png",
            "res://SpirePoker/images/vfx/pfx_line.png",
            "res://SpirePoker/images/vfx/pfx_ember.png",
            "res://SpirePoker/images/vfx/aura_bubble.png",
            "res://SpirePoker/images/vfx/pfx_ray.png",
            "res://SpirePoker/images/vfx/pfx_shard.png",
            "res://SpirePoker/images/vfx/pfx_crown_paint.png",
            "res://SpirePoker/images/vfx/pfx_crown_ero.png",
            "res://SpirePoker/images/vfx/pfx_crown_bloom.png",
            "res://SpirePoker/images/vfx/aura_mote.png",
            "res://images/vfx/common/common_glow.png",
            "res://images/vfx/common/common_clean_flare_1.png",
            "res://images/vfx/fire_impact/fire_impact_flipbook.png",
            "res://images/vfx/fire_impact/fire_burst_center_flipbook.png",
            "res://images/vfx/starry_impact/starry_impact_core.png",
            "res://images/vfx/starry_impact/starry_impact_constellation_small.png",
            "res://images/vfx/starry_impact/starry_impact_small_star.png",
            "res://images/vfx/starry_impact/starry_impact_smoke_flipbook.png",
            "res://images/vfx/spore_impact/spore_impact_poof_flipbook.png",
            "res://images/vfx/potion/potion_splash.png",
            "res://images/vfx/potion/potion_droplet.png",
            "res://images/vfx/vfx_heavy_blunt/heavy_blunt_hit_core_flat.png",
            "res://images/vfx/vfx_smith/impact_circle_smith.png",
            "res://images/vfx/missile/missile_impact_streak_a.png",
            "res://images/vfx/vfx_block/vfx_block_00.png",
            "res://images/vfx/vfx_block/vfx_block_01.png",
            "res://images/vfx/vfx_block/vfx_block_02.png",
            "res://images/vfx/vfx_block/vfx_block_03.png",
            "res://images/vfx/vfx_block/vfx_block_04.png",
            "res://images/vfx/vfx_block/vfx_block_05.png",
            "res://images/ui/combat/block_break_left.png",
            "res://images/ui/combat/block_break_right.png",
            // v3 card frame art & shader (loaded on first v3 frame render when v3 assets are present)
            "res://SpirePoker/shaders/frame_v3.gdshader",
            "res://SpirePoker/images/frames/v3/night_attack.png",
            "res://SpirePoker/images/frames/v3/night_skill.png",
            "res://SpirePoker/images/frames/v3/night_power.png"
        };

        private static SpirePokerWarmupEngine _engine = new SpirePokerWarmupEngine(VfxAssetPaths, 2);
        public static readonly WarmupActivityTracker ActivityTracker = WarmupActivityGate.Tracker;
        private static GodotWarmupHost _host;
        private static PropertyInfo _combatRoomInstanceProp;
        private static bool _combatRoomPropChecked;
        private static bool _initialized;
        private static bool _gateAttempted;
        private static volatile bool _trackNewActivities;

        public static int TotalAssets { get { return _engine.TotalAssets; } }
        public static int WarmedCount { get { return _engine.WarmCommittedCount + _engine.AlreadyValidCacheCount; } }
        public static int WarmCommittedCount { get { return _engine.WarmCommittedCount; } }
        public static int AlreadyValidCacheCount { get { return _engine.AlreadyValidCacheCount; } }
        public static int RequestLoadedCount { get { return _engine.RequestLoadedCount; } }
        public static int ExistingInvalidCacheCount { get { return _engine.ExistingInvalidCacheCount; } }
        public static int SkippedMissingCount { get { return _engine.SkippedMissingCount; } }
        public static int SkippedBusyCount { get { return _engine.SkippedBusyCount; } }
        public static int WarmFailedCount { get { return _engine.WarmFailedCount; } }
        public static int MismatchLostCount { get { return _engine.MismatchLostCount; } }
        public static int OwnedPendingCount { get { return _engine.OwnedPendingCount; } }
        public static int UnconfirmedCount { get { return _engine.UnconfirmedCount; } }
        public static bool AbortRequested { get { return _engine.AbortRequested; } }
        public static bool IsHalted { get { return _engine.IsHalted; } }
        public static bool Completed { get { return _engine.Completed; } }
        public static bool IsAbortCleanlyDrained { get { return _engine.IsAbortCleanlyDrained; } }
        public static bool IsTrackersReady { get { return ActivityTracker.IsTrackersReady; } }
        public static double TotalGetMs { get { return _engine.TotalGetTicks * MainThreadFrameClock.TicksToMs; } }
        public static double TotalNativeLoadMs { get { return _engine.TotalNativeLoadTicks * MainThreadFrameClock.TicksToMs; } }
        public static double MaxItemMs { get { return _engine.MaxItemTicks * MainThreadFrameClock.TicksToMs; } }

        public static int SkippedCount {
            get { return _engine.SkippedMissingCount + _engine.SkippedBusyCount + _engine.ExistingInvalidCacheCount; }
        }

        public static int ErrorCount {
            get { return _engine.WarmFailedCount + _engine.MismatchLostCount; }
        }

        private static void TryInstallLifetimeGate(PatchRegistry registry) {
            if (_gateAttempted || registry == null || !CompatConfig.EnableSpirePokerFxWarmup) return;
            _gateAttempted = true;
            WarmupActivityGate.EnsureInstalled(registry);
        }

        private static void BeforeTrackPreload(out WarmGateScope __state) {
            bool active = _trackNewActivities || WarmupActivityGate.TrackRunPortraitActivities;
            __state = new WarmGateScope { Active = active };
            if (__state.Active) ActivityTracker.EnterSyncPreload();
        }

        private static void AfterTrackPreload(AssetLoadingSession __result, ref WarmGateScope __state) {
            if (__state.Active && __result != null) {
                ActivityTracker.TrackPreloadTask(__result.Task);
            }
        }

        private static Exception FinalizerTrackPreload(ref WarmGateScope __state, Exception __exception) {
            if (__state.Active) {
                __state.Active = false;
                ActivityTracker.ExitSyncPreload();
            }
            return __exception;
        }

        private static void BeforeTrackSave(out WarmGateScope __state) {
            bool active = _trackNewActivities || WarmupActivityGate.TrackRunPortraitActivities;
            __state = new WarmGateScope { Active = active };
            if (__state.Active) ActivityTracker.EnterSyncSave();
        }

        private static void AfterTrackSave(Task __result, ref WarmGateScope __state) {
            if (__state.Active && __result != null) {
                ActivityTracker.TrackSaveTask(__result);
            }
        }

        private static Exception FinalizerTrackSave(ref WarmGateScope __state, Exception __exception) {
            if (__state.Active) {
                __state.Active = false;
                ActivityTracker.ExitSyncSave();
            }
            return __exception;
        }

        public static bool TryBindSpirePokerNative(Assembly spAsm, PatchRegistry registry) {
            if (spAsm == null || !CompatConfig.EnableSpirePokerFxWarmup) return false;
            try {
                Type nativeType = spAsm.GetType("SpirePoker.Ui.Native", false);
                if (nativeType == null) return false;

                // SpirePoker.Ui.Native.Load<T>(string) is a generic static method
                MethodInfo mLoadGeneric = null;
                MethodInfo[] methods = nativeType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                for (int i = 0; i < methods.Length; i++) {
                    MethodInfo m = methods[i];
                    if (m.Name == "Load" && m.IsGenericMethodDefinition && m.GetGenericArguments().Length == 1) {
                        ParameterInfo[] ps = m.GetParameters();
                        if (ps.Length == 1 && ps[0].ParameterType == typeof(string)) {
                            if (mLoadGeneric != null) return false;
                            mLoadGeneric = m;
                        }
                    }
                }
                if (mLoadGeneric == null) return false;

                FieldInfo fCache = nativeType.GetField("_cache", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (fCache == null || fCache.FieldType != typeof(Dictionary<string, Resource>)) return false;

                MethodInfo mTex = mLoadGeneric.MakeGenericMethod(typeof(Texture2D));
                MethodInfo mSh = mLoadGeneric.MakeGenericMethod(typeof(Shader));

                Func<string, Texture2D> texDel = (Func<string, Texture2D>)Delegate.CreateDelegate(typeof(Func<string, Texture2D>), mTex);
                Func<string, Shader> shDel = (Func<string, Shader>)Delegate.CreateDelegate(typeof(Func<string, Shader>), mSh);
                Dictionary<string, Resource> cache = fCache.GetValue(null) as Dictionary<string, Resource>;
                if (cache == null) return false;

                TryInstallLifetimeGate(registry);
                if (!ActivityTracker.IsTrackersReady) return false;
                _engine = new SpirePokerWarmupEngine(VfxAssetPaths, 2);
                _host = new GodotWarmupHost(texDel, shDel, cache);
                _trackNewActivities = true;
                WarmupActivityGate.TrackSpirePokerActivities = true;
                _initialized = true;
                return true;
            } catch {
                return false;
            }
        }

        internal static bool UsedLoaderThisFrame { get; private set; }

        public static void PumpFrame(double elapsedSinceInitMs) {
            UsedLoaderThisFrame = false;
            if (!_initialized || !CompatConfig.EnableSpirePokerFxWarmup) return;
            if (_engine.IsHalted && _engine.OwnedPendingCount == 0) return;
            if (elapsedSinceInitMs < 3000.0) return;
            if (!MainThreadFrameClock.IsReadyOnCurrentThread) return;

            bool canWarm = ActivityTracker.IsSafeToWarm(IsIdleHostSafe());
            if (!canWarm && _engine.OwnedPendingCount == 0 && !_engine.AbortRequested) return;
            bool pauseNewWork = !canWarm;
            bool haltedNow = _engine.StepFrame(_host, pauseNewWork);
            UsedLoaderThisFrame = _engine.UsedLoaderThisFrame;
            if (haltedNow) {
                _trackNewActivities = false;
                WarmupActivityGate.TrackSpirePokerActivities = false;
                Diagnostics.EnqueueNote(
                    "SpFxWarm halted: cleanCompleted=" + _engine.Completed +
                    " aborted=" + _engine.AbortRequested +
                    " commit=" + _engine.WarmCommittedCount +
                    " reqLoaded=" + _engine.RequestLoadedCount +
                    " validCache=" + _engine.AlreadyValidCacheCount +
                    " existInvalid=" + _engine.ExistingInvalidCacheCount +
                    " skipMiss=" + _engine.SkippedMissingCount +
                    " skipBusy=" + _engine.SkippedBusyCount +
                    " fail=" + _engine.WarmFailedCount +
                    " lost=" + _engine.MismatchLostCount +
                    " drainAbort=" + _engine.AbortedDrainedCount +
                    " pendOwn=" + _engine.OwnedPendingCount +
                    " unconfirmed=" + _engine.UnconfirmedCount +
                    " getMs=" + TotalGetMs.ToString("F1") +
                    " nativeMs=" + TotalNativeLoadMs.ToString("F1") +
                    " maxItemMs=" + MaxItemMs.ToString("F1") +
                    (string.IsNullOrEmpty(_engine.LastErrorMessage) ? "" : (" errMsg=" + _engine.LastErrorMessage))
                );
            }
        }

        // Instance creates an unparented loader if the singleton is missing.
        // Older builds without this field still use the normal menu checks.
        private static readonly FieldInfo AssetLoaderField =
            typeof(NAssetLoader).GetField("_instance", BindingFlags.NonPublic | BindingFlags.Static);

        internal static bool IsIdleHostSafe() {
            if (WarmupActivityGate.CombatSetupDepth > 0) return false;
            try {
                RunManager run = RunManager.Instance;
                if (run != null && run.IsChangingRooms) return false;
                var combat = CombatManager.Instance;
                if (combat != null && (combat.IsInProgress || combat.IsStarting)) return false;
                if (IsCombatRoomActiveSafe()) return false;
                NGame g = NGame.Instance;
                if (g == null || !GodotObject.IsInstanceValid(g)) return false;
                var startup = g.GameStartupComplete;
                if (startup == null || !startup.IsCompletedSuccessfully) return false;
                if (IsAssetLoaderBusy()) return false;
                if (run != null && run.IsInProgress) {
                    // A quick start can skip the entire menu window. Resume only
                    // in a settled single-player room, never during combat or travel.
                    if (!WarmupActivityGate.IsReady || g.Transition.InTransition) return false;
                    var node = g.CurrentRunNode;
                    if (node == null || !GodotObject.IsInstanceValid(node) || !node.IsInsideTree()) return false;
                    var state = run.DebugOnlyGetState();
                    return state != null && state.Players.Count == 1 && state.CurrentRoom != null &&
                        !(state.CurrentRoom is MegaCrit.Sts2.Core.Rooms.CombatRoom);
                }
                return g.CurrentRunNode == null && g.MainMenu != null &&
                    GodotObject.IsInstanceValid(g.MainMenu) && g.MainMenu.IsInsideTree();
            } catch {
                return false;
            }
        }

        internal static bool IsAssetLoaderBusy() {
            if (AssetLoaderField == null) return false;
            var loader = AssetLoaderField.GetValue(null) as NAssetLoader;
            return loader != null && GodotObject.IsInstanceValid(loader) && loader.IsProcessing();
        }

        internal static bool IsCombatRoomActiveSafe() {
            try {
                if (!_combatRoomPropChecked) {
                    _combatRoomPropChecked = true;
                    _combatRoomInstanceProp = typeof(MegaCrit.Sts2.Core.Nodes.Rooms.NCombatRoom).GetProperty(
                        "Instance",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
                    );
                }
                if (_combatRoomInstanceProp != null) {
                    object inst = _combatRoomInstanceProp.GetValue(null, null);
                    GodotObject go = inst as GodotObject;
                    if (go != null && GodotObject.IsInstanceValid(go)) return true;
                }
            } catch {}
            return false;
        }

        public static void ShutdownDrain() {
            if (!_initialized || _host == null || _engine.IsHalted) return;
            _engine.RequestAbort("Shutdown");
            if (MainThreadFrameClock.IsReadyOnCurrentThread) {
                _engine.StepFrame(_host, true);
            }
            if (_engine.OwnedPendingCount > 0 || _engine.UnconfirmedCount > 0) {
                Diagnostics.EnqueueNote(
                    "SpFxWarm shutdown non-blocking drain: halted=" + _engine.IsHalted +
                    " pendOwn=" + _engine.OwnedPendingCount +
                    " unconfirmed=" + _engine.UnconfirmedCount +
                    " (remaining InProgress/Unconfirmed handles released on host process exit)"
                );
            }
        }
    }
}
