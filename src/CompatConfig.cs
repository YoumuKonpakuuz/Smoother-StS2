using System;
using System.IO;
using System.Runtime;
using System.Text;

namespace Sts2PerfCompatFix {
    internal static class CompatConfig {
        public const string ModVersion = "1.0.0-beta.8";
        public const string BatchTag = "beta";
        public const bool HotReloadSupported = false;

        private struct ConfigValues {
            public bool SpirePokerMaster;
            public bool SpFxWarmup;
            public bool SpAdapter;
            public bool CombatAllocMaster;
            public bool QuickRestart;
            public bool SpineAutoPlayer;
            public bool BasicDiag;
            public bool DetailedHitch;
            public bool VanillaTel;
            public bool CombatSolverTel;
            public bool ClrGcTel;
            public bool CombatPerfTel;
            public bool SharedVisualPreload;
            public string SharedVisualPreloadMode;
            public bool HarmonyModuleCache;
            public bool CombatHookCapacity;
            public bool SpirePokerAsyncLog;
            public bool CombatPlayersSnapshot;
            public bool RegentFontLookup;
            public string RegentFontLookupMode;
            public bool RegentResourceSafety;
            public bool GodotStringNameAsciiFastPath;
            public bool RichTextSineFastPath;
            public bool SpirePokerSilhouetteMaskFastPath;
            public bool RegentFxDemandGate;
            public bool SpinePtrcallPoc;
            public string SpinePtrcallPocMode;
            public bool CardModelPileFastPath;
            public bool ControllerInputsCache;
            public bool CombatModSubscribersFastPath;
            public bool RunExternalPortraitWarmup;
            public bool PreloadGcThrottle;
            public bool ClaudeFoolOptimization;
            public bool ProgressBackupText;
            public bool CardLabelColors;

            public static ConfigValues CreateDefaults() {
                ConfigValues v = new ConfigValues();
                v.SpirePokerMaster = true;
                v.SpFxWarmup = true;
                v.SpAdapter = true;
                v.CombatAllocMaster = true;
                v.QuickRestart = true;
                v.SpineAutoPlayer = true;
                v.BasicDiag = false;
                v.DetailedHitch = false;
                v.VanillaTel = false;
                v.CombatSolverTel = false;
                v.ClrGcTel = false;
                v.CombatPerfTel = false;
                v.SharedVisualPreload = false;
                v.SharedVisualPreloadMode = "ActiveCombatCards";
                v.HarmonyModuleCache = true;
                v.CombatHookCapacity = true;
                v.SpirePokerAsyncLog = true;
                v.CombatPlayersSnapshot = true;
                v.RegentFontLookup = true;
                v.RegentFontLookupMode = "SlashAndChildIndex";
                v.RegentResourceSafety = true;
                v.GodotStringNameAsciiFastPath = true;
                v.RichTextSineFastPath = true;
                v.SpirePokerSilhouetteMaskFastPath = true;
                v.RegentFxDemandGate = true;
                v.SpinePtrcallPoc = false;
                v.SpinePtrcallPocMode = "passthrough";
                v.CardModelPileFastPath = true;
                v.ControllerInputsCache = true;
                v.CombatModSubscribersFastPath = true;
                v.RunExternalPortraitWarmup = false;
                v.PreloadGcThrottle = false;
                v.ClaudeFoolOptimization = true;
                v.ProgressBackupText = true;
                v.CardLabelColors = true;
                return v;
            }
        }

        private struct LocalOverrides {
            public bool? SpirePokerMaster;
            public bool? SpFxWarmup;
            public bool? SpAdapter;
            public bool? CombatAllocMaster;
            public bool? QuickRestart;
            public bool? SpineAutoPlayer;
            public bool? BasicDiag;
            public bool? DetailedHitch;
            public bool? VanillaTel;
            public bool? CombatSolverTel;
            public bool? ClrGcTel;
            public bool? CombatPerfTel;
            public bool? SharedVisualPreload;
            public string SharedVisualPreloadMode;
            public bool? HarmonyModuleCache;
            public bool? CombatHookCapacity;
            public bool? SpirePokerAsyncLog;
            public bool? CombatPlayersSnapshot;
            public bool? RegentFontLookup;
            public string RegentFontLookupMode;
            public bool? RegentEmptyFontScope;
            public bool? RegentHighlightScope;
            public bool? RegentResourceSafety;
            public bool? RegentPortraitSafety;
            public bool? RegentFrameMaskSafety;
            public bool? RegentTextureCacheSafety;
            public bool? RegentPortraitScope;
            public bool? RegentTextScope;
            public bool? RegentTinyCardScope;
            public bool? GodotStringNameAsciiFastPath;
            public bool? RichTextSineFastPath;
            public bool? SpirePokerSilhouetteMaskFastPath;
            public bool? RegentFxDemandGate;
            public bool? SpinePtrcallPoc;
            public string SpinePtrcallPocMode;
            public bool? CardModelPileFastPath;
            public bool? ControllerInputsCache;
            public bool? CombatModSubscribersFastPath;
            public bool? RunExternalPortraitWarmup;
            public bool? PreloadGcThrottle;
            public bool? ClaudeFoolOptimization;
            public bool? ProgressBackupText;
            public bool? CardLabelColors;
            public bool? CardPoolSignals;
        }

        private struct PreservedUserSubOptIns {
            public bool? SpirePokerSilhouetteMaskFastPath;
            public bool? CardModelPileFastPath;
            public bool? CombatModSubscribersFastPath;
        }

        private static ConfigValues _baseValues;
        private static LocalOverrides _localOverrides;
        private static PreservedUserSubOptIns _preservedSubOptIns;
        private static bool _localFileOverrideActive;

        // Effective master & sub-item runtime configuration (normalized)
        public static bool EnableSpirePokerOptimization { get; private set; }
        public static bool EnableCombatAllocOptimization { get; private set; }
        public static bool EnableSpirePokerFxWarmup { get; private set; }
        public static bool EnableQuickRestartAdapter { get; private set; }
        public static bool EnableSpineAutoPlayerAdapter { get; private set; }
        public static bool EnableSpirePokerAdapter { get; private set; }

        // Consolidated sub-item disable/skip reasons for diagnostics reporting
        internal static string SpirePokerAsyncLogDisabledReason { get; private set; }
        internal static string SpirePokerSilhouetteDisabledReason { get; private set; }
        internal static string CombatHookCapacityDisabledReason { get; private set; }
        internal static string CombatPlayersSnapshotDisabledReason { get; private set; }
        internal static string ControllerInputsCacheDisabledReason { get; private set; }
        internal static string CardModelPileDisabledReason { get; private set; }
        internal static string CombatModSubscribersDisabledReason { get; private set; }

        // Opt-in developer diagnostics & telemetry (default OFF, gated by EnableBasicDiagnostics)
        public static bool EnableBasicDiagnostics { get; private set; }
        public static bool EnableDetailedHitchTrace { get; private set; }
        public static bool EnableVanillaTelemetry { get; private set; }
        public static bool EnableCombatSolverTelemetry { get; private set; }
        public static bool EnableClrGcTelemetry { get; private set; }

        // Opt-in P1/P2 combat optimization experiment flags (strictly OFF by default)
        public static bool EnableCombatPerfTelemetry { get; private set; }
        public static bool EnableSharedVisualPreload { get; private set; }
        public static string SharedVisualPreloadMode { get; private set; }
        public static bool EnableHarmonyModuleCache { get; private set; }
        public static bool EnableCombatHookCapacity { get; private set; }
        public static bool EnableSpirePokerAsyncLog { get; private set; }
        public static bool EnableCombatPlayersSnapshot { get; private set; }
        public static bool EnableRegentFontLookup { get; private set; }
        public static string RegentFontLookupMode { get; private set; }
        public static bool EnableRegentEmptyFontScope { get; private set; }
        public static bool EnableRegentHighlightScope { get; private set; }
        public static bool EnableRegentResourceSafety { get; private set; }
        public static bool EnableRegentPortraitSafety { get; private set; }
        public static bool EnableRegentFrameMaskSafety { get; private set; }
        public static bool EnableRegentTextureCacheSafety { get; private set; }
        public static bool EnableRegentPortraitScope { get; private set; }
        public static bool EnableRegentTextScope { get; private set; }
        public static bool EnableRegentTinyCardScope { get; private set; }
        public static bool EnableGodotStringNameAsciiFastPath { get; private set; }
        public static bool EnableRichTextSineFastPath { get; private set; }
        public static bool EnableSpirePokerSilhouetteMaskFastPath { get; private set; }
        public static bool EnableRegentFxDemandGate { get; private set; }
        public static bool EnableSpinePtrcallPoc { get; private set; }
        public static string SpinePtrcallPocMode { get; private set; }
        public static bool EnableCardModelPileFastPath { get; private set; }
        public static bool EnableControllerInputsCache { get; private set; }
        public static bool EnableCombatModSubscribersFastPath { get; private set; }
        public static bool EnableRunExternalPortraitWarmup { get; private set; }
        public static bool EnablePreloadGcThrottle { get; private set; }
        public static bool EnableClaudeFoolOptimization { get; private set; }
        public static bool EnableProgressBackupText { get; private set; }
        public static bool EnableCardLabelColors { get; private set; }
        public static bool EnableCardPoolSignals { get; private set; }

        public const double HitchThresholdMs = 35.0;

        public static string ConfigSourceTag { get; private set; }
        public static string ConfigFilePath { get; private set; }

        static CompatConfig() {
            ResetDefaults();
        }

        public static void ResetDefaults() {
            _baseValues = ConfigValues.CreateDefaults();
            _localOverrides = new LocalOverrides();
            _preservedSubOptIns = new PreservedUserSubOptIns();
            _localFileOverrideActive = false;

            ConfigSourceTag = "StaticDefaults";
            ConfigFilePath = null;
            RecomputeEffective();
        }

        internal static void SetPreservedUserSubOptIns(
            bool? spirePokerSilhouette,
            bool? cardModelPile,
            bool? combatModSubscribers
        ) {
            _preservedSubOptIns.SpirePokerSilhouetteMaskFastPath = spirePokerSilhouette;
            _preservedSubOptIns.CardModelPileFastPath = cardModelPile;
            _preservedSubOptIns.CombatModSubscribersFastPath = combatModSubscribers;
            RecomputeEffective();
        }

        public static void ApplyBeta5UiValues(
            string sourceTag,
            bool enableHarmonyModuleCache,
            bool enableGodotStringNameAsciiFastPath,
            bool enableSpineAutoPlayerAdapter,
            bool enableCombatAllocOptimization,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableRegentFontLookup,
            bool enableRegentFxDemandGate,
            bool enableSharedVisualPreload,
            bool enableSpineReadbackBypass,
            bool enableRunExternalPortraitWarmup,
            bool enablePreloadGcThrottle,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyBeta7UiValues(
                sourceTag,
                enableHarmonyModuleCache,
                enableGodotStringNameAsciiFastPath,
                enableSpineAutoPlayerAdapter,
                enableCombatAllocOptimization,
                enableRichTextSineFastPath,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableRegentFontLookup,
                enableRegentFxDemandGate,
                enableSharedVisualPreload,
                enableSpineReadbackBypass,
                enableRunExternalPortraitWarmup,
                enablePreloadGcThrottle,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyBeta7UiValues(
            string sourceTag,
            bool enableHarmonyModuleCache,
            bool enableGodotStringNameAsciiFastPath,
            bool enableSpineAutoPlayerAdapter,
            bool enableCombatAllocOptimization,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableRegentFontLookup,
            bool enableRegentFxDemandGate,
            bool enableSharedVisualPreload,
            bool enableSpineReadbackBypass,
            bool enableRunExternalPortraitWarmup,
            bool enablePreloadGcThrottle,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry,
            bool enableClaudeFoolOptimization = true,
            bool enableProgressBackupText = true,
            bool enableCardLabelColors = true
        ) {
            ConfigValues defaults = ConfigValues.CreateDefaults();
            _baseValues.ClaudeFoolOptimization = enableClaudeFoolOptimization;
            _baseValues.ProgressBackupText = enableProgressBackupText;
            _baseValues.CardLabelColors = enableCardLabelColors;
            _baseValues.SpirePokerMaster = enableSpirePokerOptimization;
            _baseValues.SpFxWarmup = defaults.SpFxWarmup;
            _baseValues.SpAdapter = defaults.SpAdapter;
            _baseValues.SpirePokerAsyncLog = defaults.SpirePokerAsyncLog;
            _baseValues.SpirePokerSilhouetteMaskFastPath = defaults.SpirePokerSilhouetteMaskFastPath;

            _baseValues.CombatAllocMaster = enableCombatAllocOptimization;
            _baseValues.CombatHookCapacity = defaults.CombatHookCapacity;
            _baseValues.CombatPlayersSnapshot = defaults.CombatPlayersSnapshot;
            _baseValues.ControllerInputsCache = defaults.ControllerInputsCache;
            _baseValues.CardModelPileFastPath = defaults.CardModelPileFastPath;
            _baseValues.CombatModSubscribersFastPath = defaults.CombatModSubscribersFastPath;

            _baseValues.QuickRestart = enableQuickRestartAdapter;
            _baseValues.SpineAutoPlayer = enableSpineAutoPlayerAdapter;
            _baseValues.SharedVisualPreload = enableSharedVisualPreload;
            _baseValues.HarmonyModuleCache = enableHarmonyModuleCache;
            _baseValues.RegentFontLookup = enableRegentFontLookup;
            _baseValues.GodotStringNameAsciiFastPath = enableGodotStringNameAsciiFastPath;
            _baseValues.RichTextSineFastPath = enableRichTextSineFastPath;
            _baseValues.RegentFxDemandGate = enableRegentFxDemandGate;
            _baseValues.SpinePtrcallPoc = enableSpineReadbackBypass;
            _baseValues.SpinePtrcallPocMode = enableSpineReadbackBypass ? "bypass" : "passthrough";
            _baseValues.RunExternalPortraitWarmup = enableRunExternalPortraitWarmup;
            _baseValues.PreloadGcThrottle = enablePreloadGcThrottle;

            _baseValues.BasicDiag = enableBasicDiagnostics;
            _baseValues.DetailedHitch = enableDetailedHitchTrace;
            _baseValues.VanillaTel = enableVanillaTelemetry;
            _baseValues.CombatSolverTel = enableCombatSolverTelemetry;
            _baseValues.ClrGcTel = enableClrGcTelemetry;
            _baseValues.CombatPerfTel = enableCombatPerfTelemetry;

            if (!_localFileOverrideActive) {
                _localOverrides = new LocalOverrides();
                ConfigSourceTag = string.IsNullOrEmpty(sourceTag) ? "ExternalConfig" : sourceTag;
            }
            RecomputeEffective();
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                false
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                true,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                true,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                enableGodotStringNameAsciiFastPath,
                true,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableRichTextSineFastPath,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                enableGodotStringNameAsciiFastPath,
                enableRichTextSineFastPath,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerSilhouetteMaskFastPath,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                enableGodotStringNameAsciiFastPath,
                enableRichTextSineFastPath,
                enableSpirePokerSilhouetteMaskFastPath,
                true,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerSilhouetteMaskFastPath,
            bool enableRegentFxDemandGate,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                enableGodotStringNameAsciiFastPath,
                enableRichTextSineFastPath,
                enableSpirePokerSilhouetteMaskFastPath,
                enableRegentFxDemandGate,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerSilhouetteMaskFastPath,
            bool enableRegentFxDemandGate,
            bool enableSpineReadbackBypass,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                enableGodotStringNameAsciiFastPath,
                enableRichTextSineFastPath,
                enableSpirePokerSilhouetteMaskFastPath,
                enableRegentFxDemandGate,
                enableSpineReadbackBypass,
                false,
                false,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerSilhouetteMaskFastPath,
            bool enableRegentFxDemandGate,
            bool enableSpineReadbackBypass,
            bool enableCardModelPileFastPath,
            bool enableControllerInputsCache,
            bool enableCombatModSubscribersFastPath,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            ApplyExternalValues(
                sourceTag,
                enableSpirePokerOptimization,
                enableQuickRestartAdapter,
                enableAnimeWaifuSilentAdapter,
                enableNecrobinderPortraitsAdapter,
                enableSpineAutoPlayerAdapter,
                enableSharedVisualPreload,
                enableHarmonyModuleCache,
                enableCombatHookCapacity,
                enableSpirePokerAsyncLog,
                enableCombatPlayersSnapshot,
                enableRegentFontLookup,
                enableGodotStringNameAsciiFastPath,
                enableRichTextSineFastPath,
                enableSpirePokerSilhouetteMaskFastPath,
                enableRegentFxDemandGate,
                enableSpineReadbackBypass,
                enableCardModelPileFastPath,
                enableControllerInputsCache,
                enableCombatModSubscribersFastPath,
                false,
                false,
                enableBasicDiagnostics,
                enableDetailedHitchTrace,
                enableVanillaTelemetry,
                enableCombatSolverTelemetry,
                enableClrGcTelemetry,
                enableCombatPerfTelemetry
            );
        }

        public static void ApplyExternalValues(
            string sourceTag,
            bool enableSpirePokerOptimization,
            bool enableQuickRestartAdapter,
            bool enableAnimeWaifuSilentAdapter,
            bool enableNecrobinderPortraitsAdapter,
            bool enableSpineAutoPlayerAdapter,
            bool enableSharedVisualPreload,
            bool enableHarmonyModuleCache,
            bool enableCombatHookCapacity,
            bool enableSpirePokerAsyncLog,
            bool enableCombatPlayersSnapshot,
            bool enableRegentFontLookup,
            bool enableGodotStringNameAsciiFastPath,
            bool enableRichTextSineFastPath,
            bool enableSpirePokerSilhouetteMaskFastPath,
            bool enableRegentFxDemandGate,
            bool enableSpineReadbackBypass,
            bool enableCardModelPileFastPath,
            bool enableControllerInputsCache,
            bool enableCombatModSubscribersFastPath,
            bool enableRunExternalPortraitWarmup,
            bool enablePreloadGcThrottle,
            bool enableBasicDiagnostics,
            bool enableDetailedHitchTrace,
            bool enableVanillaTelemetry,
            bool enableCombatSolverTelemetry,
            bool enableClrGcTelemetry,
            bool enableCombatPerfTelemetry
        ) {
            _baseValues.SpirePokerMaster = enableSpirePokerOptimization;
            _baseValues.SpFxWarmup = enableSpirePokerOptimization;
            _baseValues.SpAdapter = enableSpirePokerOptimization;
            _baseValues.QuickRestart = enableQuickRestartAdapter;
            _baseValues.SpineAutoPlayer = enableSpineAutoPlayerAdapter;
            _baseValues.SharedVisualPreload = enableSharedVisualPreload;
            _baseValues.HarmonyModuleCache = enableHarmonyModuleCache;
            _baseValues.CombatAllocMaster = enableCombatHookCapacity || enableCombatPlayersSnapshot || enableCardModelPileFastPath || enableControllerInputsCache || enableCombatModSubscribersFastPath;
            _baseValues.CombatHookCapacity = enableCombatHookCapacity;
            _baseValues.SpirePokerAsyncLog = enableSpirePokerAsyncLog;
            _baseValues.CombatPlayersSnapshot = enableCombatPlayersSnapshot;
            _baseValues.RegentFontLookup = enableRegentFontLookup;
            _baseValues.GodotStringNameAsciiFastPath = enableGodotStringNameAsciiFastPath;
            _baseValues.RichTextSineFastPath = enableRichTextSineFastPath;
            _baseValues.SpirePokerSilhouetteMaskFastPath = enableSpirePokerSilhouetteMaskFastPath;
            _baseValues.RegentFxDemandGate = enableRegentFxDemandGate;
            _baseValues.SpinePtrcallPoc = enableSpineReadbackBypass;
            _baseValues.SpinePtrcallPocMode = enableSpineReadbackBypass ? "bypass" : "passthrough";
            _baseValues.CardModelPileFastPath = enableCardModelPileFastPath;
            _baseValues.ControllerInputsCache = enableControllerInputsCache;
            _baseValues.CombatModSubscribersFastPath = enableCombatModSubscribersFastPath;
            _baseValues.RunExternalPortraitWarmup = enableRunExternalPortraitWarmup;
            _baseValues.PreloadGcThrottle = enablePreloadGcThrottle;

            _baseValues.BasicDiag = enableBasicDiagnostics;
            _baseValues.DetailedHitch = enableDetailedHitchTrace;
            _baseValues.VanillaTel = enableVanillaTelemetry;
            _baseValues.CombatSolverTel = enableCombatSolverTelemetry;
            _baseValues.ClrGcTel = enableClrGcTelemetry;
            _baseValues.CombatPerfTel = enableCombatPerfTelemetry;

            if (!_localFileOverrideActive) {
                _localOverrides = new LocalOverrides();
                ConfigSourceTag = string.IsNullOrEmpty(sourceTag) ? "ExternalConfig" : sourceTag;
            }
            RecomputeEffective();
        }

        public static void LoadStartupOverrides(string assemblyLocation) {
            ResetDefaults();
            ApplyLocalFileOverrides(assemblyLocation, true);
        }

        public static void ApplyLocalFileOverrides(string assemblyLocation, bool updateMissingTag) {
            if (string.IsNullOrEmpty(assemblyLocation)) return;
            try {
                string dir = Path.GetDirectoryName(assemblyLocation);
                if (string.IsNullOrEmpty(dir)) return;
                string cfgPath = Path.Combine(dir, "Sts2PerfCompatFix.cfg");
                if (!File.Exists(cfgPath)) {
                    if (updateMissingTag) {
                        ConfigFilePath = cfgPath;
                        ConfigSourceTag = "StaticDefaults(NoCfgFile)";
                    }
                    return;
                }
                ConfigFilePath = cfgPath;
                string[] lines = File.ReadAllLines(cfgPath);
                int applied;
                int ignored;
                ApplyConfigLines(lines, out applied, out ignored);
                _localFileOverrideActive = true;
                ConfigSourceTag = "LocalCfgOverride(Applied=" + applied + ",Ignored=" + ignored + ")";
            } catch (Exception ex) {
                ConfigSourceTag = "CfgReadError:" + ex.GetType().Name;
            }
        }

        public static void ApplyConfigLines(string[] lines, out int appliedCount, out int ignoredCount) {
            appliedCount = 0;
            ignoredCount = 0;
            LocalOverrides parsed = new LocalOverrides();
            bool? spireMerged = null;
            bool? spireWarmLegacy = null;
            bool? spireAdaptLegacy = null;

            if (lines != null) {
                for (int i = 0; i < lines.Length; i++) {
                    string raw = lines[i];
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    string trimmed = raw.Trim();
                    if (trimmed.StartsWith("#", StringComparison.Ordinal) || trimmed.StartsWith(";", StringComparison.Ordinal)) continue;

                    int eq = trimmed.IndexOf('=');
                    if (eq <= 0 || eq >= trimmed.Length - 1) {
                        ignoredCount++;
                        continue;
                    }

                    string key = trimmed.Substring(0, eq).Trim();
                    string val = trimmed.Substring(eq + 1).Trim();
                    if (TryParseSettingLine(key, val, ref parsed, ref spireMerged, ref spireWarmLegacy, ref spireAdaptLegacy)) {
                        appliedCount++;
                    } else {
                        ignoredCount++;
                    }
                }
            }

            // Order-independent SpirePoker conflict resolution:
            // Unified master key sets SpirePokerMaster cleanly so it overrides legacy
            // split keys regardless of line order without clobbering sub-item toggles.
            if (spireMerged.HasValue) {
                parsed.SpirePokerMaster = spireMerged.Value;
            } else {
                if (spireWarmLegacy.HasValue) parsed.SpFxWarmup = spireWarmLegacy.Value;
                if (spireAdaptLegacy.HasValue) parsed.SpAdapter = spireAdaptLegacy.Value;
            }

            _localOverrides = parsed;
            RecomputeEffective();
        }

        private static bool TryParseSettingLine(
            string key,
            string val,
            ref LocalOverrides target,
            ref bool? spireMerged,
            ref bool? spireWarmLegacy,
            ref bool? spireAdaptLegacy
        ) {
            bool b;

            if (string.Equals(key, "EnableSpirePokerOptimization", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                spireMerged = b;
                return true;
            }
            if (string.Equals(key, "EnableCombatAllocOptimization", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "EnableCombatAllocOptimizations", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                target.CombatAllocMaster = b;
                return true;
            }
            if (string.Equals(key, "EnableSpirePokerFxWarmup", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "EnableExperimentalSpirePokerFxWarmup", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                spireWarmLegacy = b;
                target.SpFxWarmup = b;
                return true;
            }
            if (string.Equals(key, "EnableSpirePokerAdapter", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                spireAdaptLegacy = b;
                target.SpAdapter = b;
                return true;
            }
            if (string.Equals(key, "EnableQuickRestartAdapter", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.QuickRestart = b; return true;
            }
            if (string.Equals(key, "EnableSpineAutoPlayerAdapter", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.SpineAutoPlayer = b; return true;
            }
            if (string.Equals(key, "EnableVanillaTelemetry", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.VanillaTel = b; return true;
            }
            if (string.Equals(key, "EnableCombatSolverTelemetry", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CombatSolverTel = b; return true;
            }
            if (string.Equals(key, "EnableClrGcTelemetry", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.ClrGcTel = b; return true;
            }
            if (string.Equals(key, "EnableBasicDiagnostics", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.BasicDiag = b; return true;
            }
            if (string.Equals(key, "EnableDetailedHitchTrace", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.DetailedHitch = b; return true;
            }
            if (string.Equals(key, "EnableCombatPerfTelemetry", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CombatPerfTel = b; return true;
            }
            if (string.Equals(key, "EnableSharedVisualPreload", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.SharedVisualPreload = b; return true;
            }
            if (string.Equals(key, "EnableHarmonyModuleCache", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.HarmonyModuleCache = b; return true;
            }
            if (string.Equals(key, "EnableCombatHookCapacity", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(key, "EnableCombatHookCapacitySub", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CombatHookCapacity = b; return true;
            }
            if (string.Equals(key, "EnableSpirePokerAsyncLog", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.SpirePokerAsyncLog = b; return true;
            }
            if (string.Equals(key, "EnableCombatPlayersSnapshot", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CombatPlayersSnapshot = b; return true;
            }
            if (string.Equals(key, "EnableRegentFontLookup", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentFontLookup = b; return true;
            }
            if (string.Equals(key, "EnableRegentEmptyFontScope", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentEmptyFontScope = b; return true;
            }
            if (string.Equals(key, "EnableRegentHighlightScope", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentHighlightScope = b; return true;
            }
            if (string.Equals(key, "EnableRegentResourceSafety", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentResourceSafety = b; return true;
            }
            if (string.Equals(key, "EnableRegentPortraitSafety", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentPortraitSafety = b; return true;
            }
            if (string.Equals(key, "EnableRegentFrameMaskSafety", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentFrameMaskSafety = b; return true;
            }
            if (string.Equals(key, "EnableRegentTextureCacheSafety", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentTextureCacheSafety = b; return true;
            }
            if (string.Equals(key, "EnableRegentPortraitScope", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentPortraitScope = b; return true;
            }
            if (string.Equals(key, "EnableRegentTextScope", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentTextScope = b; return true;
            }
            if (string.Equals(key, "EnableRegentTinyCardScope", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentTinyCardScope = b; return true;
            }
            if (string.Equals(key, "EnableGodotStringNameAsciiFastPath", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.GodotStringNameAsciiFastPath = b; return true;
            }
            if (string.Equals(key, "EnableRichTextSineFastPath", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RichTextSineFastPath = b; return true;
            }
            if (string.Equals(key, "EnableSpirePokerSilhouetteMaskFastPath", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.SpirePokerSilhouetteMaskFastPath = b; return true;
            }
            if (string.Equals(key, "EnableRegentFxDemandGate", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RegentFxDemandGate = b; return true;
            }
            if (string.Equals(key, "EnableSpinePtrcallPoc", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.SpinePtrcallPoc = b; return true;
            }
            if (string.Equals(key, "EnableCardModelPileFastPath", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CardModelPileFastPath = b; return true;
            }
            if (string.Equals(key, "EnableControllerInputsCache", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.ControllerInputsCache = b; return true;
            }
            if (string.Equals(key, "EnableCombatModSubscribersFastPath", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CombatModSubscribersFastPath = b; return true;
            }
            if (string.Equals(key, "EnableRunExternalPortraitWarmup", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.RunExternalPortraitWarmup = b; return true;
            }
            if (string.Equals(key, "EnableCardPoolSignals", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.CardPoolSignals = b; return true;
            }
            if (string.Equals(key, "EnableCardLabelColors", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                target.CardLabelColors = b;
                return true;
            }
            if (string.Equals(key, "EnableProgressBackupText", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                target.ProgressBackupText = b;
                return true;
            }
            if (string.Equals(key, "EnableClaudeFoolOptimization", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false;
                target.ClaudeFoolOptimization = b;
                return true;
            }
            if (string.Equals(key, "EnablePreloadGcThrottle", StringComparison.OrdinalIgnoreCase)) {
                if (!TryParseBool(val, out b)) return false; target.PreloadGcThrottle = b; return true;
            }
            if (string.Equals(key, "SpinePtrcallPocMode", StringComparison.OrdinalIgnoreCase)) {
                string normPocMode = NormalizeSpinePocMode(val);
                if (normPocMode == null) return false;
                target.SpinePtrcallPocMode = normPocMode;
                return true;
            }
            if (string.Equals(key, "RegentFontLookupMode", StringComparison.OrdinalIgnoreCase)) {
                string normRegent = NormalizeRegentLookupMode(val);
                if (normRegent == null) return false;
                target.RegentFontLookupMode = normRegent;
                return true;
            }
            if (string.Equals(key, "SharedVisualPreloadMode", StringComparison.OrdinalIgnoreCase)) {
                string norm = NormalizePreloadMode(val);
                if (norm == null) return false;
                target.SharedVisualPreloadMode = norm;
                return true;
            }
            return false;
        }

        internal static string NormalizeSpinePocMode(string val) {
            if (string.IsNullOrEmpty(val)) return null;
            if (string.Equals(val, "passthrough", StringComparison.OrdinalIgnoreCase)) return "passthrough";
            if (string.Equals(val, "bypass", StringComparison.OrdinalIgnoreCase)) return "bypass";
            return null;
        }

        private static string ReadEnvSpinePocMode(string envName) {
            try {
                string raw = Environment.GetEnvironmentVariable(envName);
                if (string.IsNullOrEmpty(raw)) return null;
                return NormalizeSpinePocMode(raw.Trim());
            } catch {}
            return null;
        }

        internal static string NormalizePreloadMode(string val) {
            if (string.IsNullOrEmpty(val)) return null;
            if (string.Equals(val, "Pilot3Png", StringComparison.OrdinalIgnoreCase)) return "Pilot3Png";
            if (string.Equals(val, "ActiveCombatCards", StringComparison.OrdinalIgnoreCase)) return "ActiveCombatCards";
            return null;
        }

        internal static string NormalizeRegentLookupMode(string val) {
            if (string.IsNullOrEmpty(val)) return null;
            if (string.Equals(val, "SlashOnly", StringComparison.OrdinalIgnoreCase)) return "SlashOnly";
            if (string.Equals(val, "SlashAndChildIndex", StringComparison.OrdinalIgnoreCase)) return "SlashAndChildIndex";
            return null;
        }

        private static string ReadEnvRegentLookupMode(string envName) {
            try {
                string raw = Environment.GetEnvironmentVariable(envName);
                if (string.IsNullOrEmpty(raw)) return null;
                return NormalizeRegentLookupMode(raw.Trim());
            } catch {}
            return null;
        }

        private static bool? ReadEnvBool(string envName) {
            try {
                string raw = Environment.GetEnvironmentVariable(envName);
                if (string.IsNullOrEmpty(raw)) return null;
                bool b;
                if (TryParseBool(raw.Trim(), out b)) return b;
            } catch {}
            return null;
        }

        private static string ReadEnvMode(string envName) {
            try {
                string raw = Environment.GetEnvironmentVariable(envName);
                if (string.IsNullOrEmpty(raw)) return null;
                return NormalizePreloadMode(raw.Trim());
            } catch {}
            return null;
        }

        private static bool ResolveBool(
            bool? localOverride,
            bool? envOverride,
            bool? preservedOptIn,
            bool baseVal
        ) {
            if (localOverride.HasValue) return localOverride.Value;
            if (envOverride.HasValue) return envOverride.Value;
            if (preservedOptIn.HasValue) return preservedOptIn.Value;
            return baseVal;
        }

        private static string FormatDisabledReason(
            bool masterOn,
            bool? localSub,
            bool? envSub,
            bool? preservedOptIn,
            bool baseSub
        ) {
            if (!masterOn) return "Disabled(MasterOff)";
            if (localSub.HasValue) {
                return localSub.Value ? "Disabled(Config)" : "Disabled(LocalOverrideOff)";
            }
            if (envSub.HasValue) {
                return envSub.Value ? "Disabled(Config)" : "Disabled(EnvOverrideOff)";
            }
            if (preservedOptIn.HasValue) {
                return preservedOptIn.Value ? "Disabled(Config)" : "Disabled(SubOptOut)";
            }
            if (!baseSub) return "Disabled(SubDefaultOff)";
            return "Disabled(Config)";
        }

        private static void RecomputeEffective() {
            bool? envSpireMaster = ReadEnvBool("STS2_SPIRE_POKER_OPTIMIZATION");
            bool reqSpireMaster = ResolveBool(_localOverrides.SpirePokerMaster, envSpireMaster, null, _baseValues.SpirePokerMaster);

            bool? envSpFxWarmup = ReadEnvBool("STS2_SPIRE_POKER_FX_WARMUP");
            bool reqSpFxWarmup = ResolveBool(_localOverrides.SpFxWarmup, envSpFxWarmup, null, _baseValues.SpFxWarmup);

            bool? envSpAdapter = ReadEnvBool("STS2_SPIRE_POKER_ADAPTER");
            bool reqSpAdapter = ResolveBool(_localOverrides.SpAdapter, envSpAdapter, null, _baseValues.SpAdapter);

            bool? envCombatMaster = ReadEnvBool("STS2_COMBAT_ALLOC_OPTIMIZATION");
            bool reqCombatMaster = ResolveBool(_localOverrides.CombatAllocMaster, envCombatMaster, null, _baseValues.CombatAllocMaster);

            EnableQuickRestartAdapter = _localOverrides.QuickRestart.HasValue ? _localOverrides.QuickRestart.Value : _baseValues.QuickRestart;
            EnableSpineAutoPlayerAdapter = _localOverrides.SpineAutoPlayer.HasValue ? _localOverrides.SpineAutoPlayer.Value : _baseValues.SpineAutoPlayer;

            bool reqBasic = _localOverrides.BasicDiag.HasValue ? _localOverrides.BasicDiag.Value : _baseValues.BasicDiag;
            bool reqDetailed = _localOverrides.DetailedHitch.HasValue ? _localOverrides.DetailedHitch.Value : _baseValues.DetailedHitch;
            bool reqVanilla = _localOverrides.VanillaTel.HasValue ? _localOverrides.VanillaTel.Value : _baseValues.VanillaTel;
            bool reqSolver = _localOverrides.CombatSolverTel.HasValue ? _localOverrides.CombatSolverTel.Value : _baseValues.CombatSolverTel;
            bool reqClrGc = _localOverrides.ClrGcTel.HasValue ? _localOverrides.ClrGcTel.Value : _baseValues.ClrGcTel;
            bool? envCombatTel = ReadEnvBool("STS2_COMBAT_PERF_TEL");
            bool reqCombatTel = _localOverrides.CombatPerfTel.HasValue
                ? _localOverrides.CombatPerfTel.Value
                : (envCombatTel.HasValue ? envCombatTel.Value : _baseValues.CombatPerfTel);

            bool? envSharedPreload = ReadEnvBool("STS2_SHARED_VISUAL_PRELOAD");
            bool reqSharedPreload = _localOverrides.SharedVisualPreload.HasValue
                ? _localOverrides.SharedVisualPreload.Value
                : (envSharedPreload.HasValue ? envSharedPreload.Value : _baseValues.SharedVisualPreload);

            string envMode = ReadEnvMode("STS2_SHARED_PRELOAD_MODE");
            string mode = !string.IsNullOrEmpty(_localOverrides.SharedVisualPreloadMode)
                ? _localOverrides.SharedVisualPreloadMode
                : (!string.IsNullOrEmpty(envMode) ? envMode : _baseValues.SharedVisualPreloadMode);
            SharedVisualPreloadMode = string.IsNullOrEmpty(mode) ? "ActiveCombatCards" : mode;

            bool? envHarmonyCache = ReadEnvBool("STS2_HARMONY_MODULE_CACHE");
            bool reqHarmonyCache = _localOverrides.HarmonyModuleCache.HasValue
                ? _localOverrides.HarmonyModuleCache.Value
                : (envHarmonyCache.HasValue ? envHarmonyCache.Value : _baseValues.HarmonyModuleCache);

            bool? envCombatHookCap = ReadEnvBool("STS2_COMBAT_HOOK_CAPACITY");
            bool reqCombatHookCap = ResolveBool(_localOverrides.CombatHookCapacity, envCombatHookCap, null, _baseValues.CombatHookCapacity);

            bool? envSpireAsyncLog = ReadEnvBool("STS2_SPIRE_POKER_ASYNC_LOG");
            bool reqSpireAsyncLog = ResolveBool(_localOverrides.SpirePokerAsyncLog, envSpireAsyncLog, null, _baseValues.SpirePokerAsyncLog);

            bool? envPlayersSnapshot = ReadEnvBool("STS2_COMBAT_PLAYERS_SNAPSHOT");
            bool reqPlayersSnapshot = ResolveBool(_localOverrides.CombatPlayersSnapshot, envPlayersSnapshot, null, _baseValues.CombatPlayersSnapshot);

            bool? envRegentLookup = ReadEnvBool("STS2_REGENT_FONT_LOOKUP");
            bool reqRegentLookup = _localOverrides.RegentFontLookup.HasValue
                ? _localOverrides.RegentFontLookup.Value
                : (envRegentLookup.HasValue ? envRegentLookup.Value : _baseValues.RegentFontLookup);

            string envRegentMode = ReadEnvRegentLookupMode("STS2_REGENT_FONT_LOOKUP_MODE");
            string regentMode = !string.IsNullOrEmpty(_localOverrides.RegentFontLookupMode)
                ? _localOverrides.RegentFontLookupMode
                : (!string.IsNullOrEmpty(envRegentMode) ? envRegentMode : _baseValues.RegentFontLookupMode);
            RegentFontLookupMode = string.IsNullOrEmpty(regentMode) ? "SlashAndChildIndex" : regentMode;

            bool? envRegentEmptyFont = ReadEnvBool("STS2_REGENT_EMPTY_FONT_SCOPE");
            bool reqRegentEmptyFont = _localOverrides.RegentEmptyFontScope.HasValue
                ? _localOverrides.RegentEmptyFontScope.Value
                : (envRegentEmptyFont.HasValue ? envRegentEmptyFont.Value : true);

            bool? envRegentHighlight = ReadEnvBool("STS2_REGENT_HIGHLIGHT_SCOPE");
            bool reqRegentHighlight = _localOverrides.RegentHighlightScope.HasValue
                ? _localOverrides.RegentHighlightScope.Value
                : (envRegentHighlight.HasValue ? envRegentHighlight.Value : true);

            bool? envRegentResSafety = ReadEnvBool("STS2_REGENT_RESOURCE_SAFETY");
            bool reqRegentResSafety = _localOverrides.RegentResourceSafety.HasValue
                ? _localOverrides.RegentResourceSafety.Value
                : (envRegentResSafety.HasValue ? envRegentResSafety.Value : _baseValues.RegentResourceSafety);

            bool? envRegentPortSafety = ReadEnvBool("STS2_REGENT_PORTRAIT_SAFETY");
            bool reqRegentPortSafety = _localOverrides.RegentPortraitSafety.HasValue
                ? _localOverrides.RegentPortraitSafety.Value
                : (envRegentPortSafety.HasValue ? envRegentPortSafety.Value : true);

            bool? envRegentFrameSafety = ReadEnvBool("STS2_REGENT_FRAME_MASK_SAFETY");
            bool reqRegentFrameSafety = _localOverrides.RegentFrameMaskSafety.HasValue
                ? _localOverrides.RegentFrameMaskSafety.Value
                : (envRegentFrameSafety.HasValue ? envRegentFrameSafety.Value : true);

            bool? envRegentCacheSafety = ReadEnvBool("STS2_REGENT_TEXTURE_CACHE_SAFETY");
            bool reqRegentCacheSafety = _localOverrides.RegentTextureCacheSafety.HasValue
                ? _localOverrides.RegentTextureCacheSafety.Value
                : (envRegentCacheSafety.HasValue ? envRegentCacheSafety.Value : true);

            bool? envRegentPortScope = ReadEnvBool("STS2_REGENT_PORTRAIT_SCOPE");
            bool reqRegentPortScope = _localOverrides.RegentPortraitScope.HasValue
                ? _localOverrides.RegentPortraitScope.Value
                : (envRegentPortScope.HasValue ? envRegentPortScope.Value : true);

            bool? envRegentTextScope = ReadEnvBool("STS2_REGENT_TEXT_SCOPE");
            bool reqRegentTextScope = _localOverrides.RegentTextScope.HasValue
                ? _localOverrides.RegentTextScope.Value
                : (envRegentTextScope.HasValue ? envRegentTextScope.Value : true);

            bool? envRegentTinyScope = ReadEnvBool("STS2_REGENT_TINY_CARD_SCOPE");
            bool reqRegentTinyScope = _localOverrides.RegentTinyCardScope.HasValue
                ? _localOverrides.RegentTinyCardScope.Value
                : (envRegentTinyScope.HasValue ? envRegentTinyScope.Value : true);

            bool? envStringNameAscii = ReadEnvBool("STS2_GODOT_STRINGNAME_ASCII");
            bool reqStringNameAscii = _localOverrides.GodotStringNameAsciiFastPath.HasValue
                ? _localOverrides.GodotStringNameAsciiFastPath.Value
                : (envStringNameAscii.HasValue ? envStringNameAscii.Value : _baseValues.GodotStringNameAsciiFastPath);

            bool? envRichTextSine = ReadEnvBool("STS2_RICHTEXT_SINE_FAST_PATH");
            bool reqRichTextSine = _localOverrides.RichTextSineFastPath.HasValue
                ? _localOverrides.RichTextSineFastPath.Value
                : (envRichTextSine.HasValue ? envRichTextSine.Value : _baseValues.RichTextSineFastPath);

            bool? envSpireSilhouette = ReadEnvBool("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH");
            bool reqSpireSilhouette = ResolveBool(
                _localOverrides.SpirePokerSilhouetteMaskFastPath,
                envSpireSilhouette,
                _preservedSubOptIns.SpirePokerSilhouetteMaskFastPath,
                _baseValues.SpirePokerSilhouetteMaskFastPath
            );

            bool? envRegentFxGate = ReadEnvBool("STS2_REGENT_FX_DEMAND_GATE");
            bool reqRegentFxGate = _localOverrides.RegentFxDemandGate.HasValue
                ? _localOverrides.RegentFxDemandGate.Value
                : (envRegentFxGate.HasValue ? envRegentFxGate.Value : _baseValues.RegentFxDemandGate);

            bool? envSpinePoc = ReadEnvBool("STS2_SPINE_PTRCALL_POC");
            bool reqSpinePoc = _localOverrides.SpinePtrcallPoc.HasValue
                ? _localOverrides.SpinePtrcallPoc.Value
                : (envSpinePoc.HasValue ? envSpinePoc.Value : _baseValues.SpinePtrcallPoc);

            string envSpinePocMode = ReadEnvSpinePocMode("STS2_SPINE_PTRCALL_POC_MODE");
            string pocMode = !string.IsNullOrEmpty(_localOverrides.SpinePtrcallPocMode)
                ? _localOverrides.SpinePtrcallPocMode
                : (!string.IsNullOrEmpty(envSpinePocMode) ? envSpinePocMode : _baseValues.SpinePtrcallPocMode);
            SpinePtrcallPocMode = string.IsNullOrEmpty(pocMode) ? "passthrough" : pocMode;

            bool? envCardPileFast = ReadEnvBool("STS2_CARD_MODEL_PILE_FAST_PATH");
            bool reqCardPileFast = ResolveBool(
                _localOverrides.CardModelPileFastPath,
                envCardPileFast,
                _preservedSubOptIns.CardModelPileFastPath,
                _baseValues.CardModelPileFastPath
            );

            bool? envCtrlCache = ReadEnvBool("STS2_CONTROLLER_INPUTS_CACHE");
            bool reqCtrlCache = ResolveBool(
                _localOverrides.ControllerInputsCache,
                envCtrlCache,
                null,
                _baseValues.ControllerInputsCache
            );

            bool? envCombatModSubs = ReadEnvBool("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH");
            bool reqCombatModSubs = ResolveBool(
                _localOverrides.CombatModSubscribersFastPath,
                envCombatModSubs,
                _preservedSubOptIns.CombatModSubscribersFastPath,
                _baseValues.CombatModSubscribersFastPath
            );

            bool? envRunPortWarm = ReadEnvBool("STS2_RUN_EXTERNAL_PORTRAIT_WARMUP");
            bool reqRunPortWarm = _localOverrides.RunExternalPortraitWarmup.HasValue
                ? _localOverrides.RunExternalPortraitWarmup.Value
                : (envRunPortWarm.HasValue ? envRunPortWarm.Value : _baseValues.RunExternalPortraitWarmup);

            bool? envPreloadGc = ReadEnvBool("STS2_PRELOAD_GC_THROTTLE");
            bool reqPreloadGc = _localOverrides.PreloadGcThrottle.HasValue
                ? _localOverrides.PreloadGcThrottle.Value
                : (envPreloadGc.HasValue ? envPreloadGc.Value : _baseValues.PreloadGcThrottle);

            // Final master gate normalization across all config sources:
            // sub-diagnostic probes are strictly disabled whenever BasicDiagnostics is OFF,
            // and consolidated SpirePoker / Combat & Input sub-items strictly obey their master toggle.
            EnableBasicDiagnostics = reqBasic;
            EnableDetailedHitchTrace = reqBasic && reqDetailed;
            EnableVanillaTelemetry = reqBasic && reqVanilla;
            EnableCombatSolverTelemetry = reqBasic && reqSolver;
            EnableClrGcTelemetry = reqBasic && reqClrGc;
            EnableCombatPerfTelemetry = reqBasic && reqCombatTel;
            EnableSharedVisualPreload = reqSharedPreload;
            EnableHarmonyModuleCache = reqHarmonyCache;

            EnableSpirePokerOptimization = reqSpireMaster;
            EnableSpirePokerFxWarmup = reqSpireMaster && reqSpFxWarmup;
            EnableSpirePokerAdapter = reqSpireMaster && reqSpAdapter;
            EnableSpirePokerAsyncLog = reqSpireMaster && reqSpireAsyncLog;
            EnableSpirePokerSilhouetteMaskFastPath = reqSpireMaster && reqSpireSilhouette;

            SpirePokerAsyncLogDisabledReason = EnableSpirePokerAsyncLog
                ? "Active"
                : FormatDisabledReason(reqSpireMaster, _localOverrides.SpirePokerAsyncLog, envSpireAsyncLog, null, _baseValues.SpirePokerAsyncLog);
            SpirePokerSilhouetteDisabledReason = EnableSpirePokerSilhouetteMaskFastPath
                ? "Active"
                : FormatDisabledReason(reqSpireMaster, _localOverrides.SpirePokerSilhouetteMaskFastPath, envSpireSilhouette, _preservedSubOptIns.SpirePokerSilhouetteMaskFastPath, _baseValues.SpirePokerSilhouetteMaskFastPath);

            EnableCombatAllocOptimization = reqCombatMaster;
            EnableCombatHookCapacity = reqCombatMaster && reqCombatHookCap;
            EnableCombatPlayersSnapshot = reqCombatMaster && reqPlayersSnapshot;
            EnableCardPoolSignals = reqCombatMaster && ResolveBool(_localOverrides.CardPoolSignals,
                ReadEnvBool("STS2_CARD_POOL_SIGNALS"), null, true);
            EnableControllerInputsCache = reqCombatMaster && reqCtrlCache;
            EnableCardModelPileFastPath = reqCombatMaster && reqCardPileFast;
            EnableCombatModSubscribersFastPath = reqCombatMaster && reqCombatModSubs;

            CombatHookCapacityDisabledReason = EnableCombatHookCapacity
                ? "Active"
                : FormatDisabledReason(reqCombatMaster, _localOverrides.CombatHookCapacity, envCombatHookCap, null, _baseValues.CombatHookCapacity);
            CombatPlayersSnapshotDisabledReason = EnableCombatPlayersSnapshot
                ? "Active"
                : FormatDisabledReason(reqCombatMaster, _localOverrides.CombatPlayersSnapshot, envPlayersSnapshot, null, _baseValues.CombatPlayersSnapshot);
            ControllerInputsCacheDisabledReason = EnableControllerInputsCache
                ? "Active"
                : FormatDisabledReason(reqCombatMaster, _localOverrides.ControllerInputsCache, envCtrlCache, null, _baseValues.ControllerInputsCache);
            CardModelPileDisabledReason = EnableCardModelPileFastPath
                ? "Active"
                : FormatDisabledReason(reqCombatMaster, _localOverrides.CardModelPileFastPath, envCardPileFast, _preservedSubOptIns.CardModelPileFastPath, _baseValues.CardModelPileFastPath);
            CombatModSubscribersDisabledReason = EnableCombatModSubscribersFastPath
                ? "Active"
                : FormatDisabledReason(reqCombatMaster, _localOverrides.CombatModSubscribersFastPath, envCombatModSubs, _preservedSubOptIns.CombatModSubscribersFastPath, _baseValues.CombatModSubscribersFastPath);

            EnableRegentFontLookup = reqRegentLookup;
            EnableRegentEmptyFontScope = reqRegentLookup && reqRegentEmptyFont;
            EnableRegentHighlightScope = reqRegentLookup && reqRegentHighlight;
            EnableRegentResourceSafety = reqRegentResSafety;
            EnableRegentPortraitSafety = reqRegentResSafety && reqRegentPortSafety;
            EnableRegentFrameMaskSafety = reqRegentResSafety && reqRegentFrameSafety;
            EnableRegentTextureCacheSafety = reqRegentResSafety && reqRegentCacheSafety;
            EnableRegentPortraitScope = reqRegentLookup && reqRegentPortScope;
            EnableRegentTextScope = reqRegentLookup && reqRegentTextScope;
            EnableRegentTinyCardScope = reqRegentLookup && reqRegentTinyScope;
            EnableGodotStringNameAsciiFastPath = reqStringNameAscii;
            EnableRichTextSineFastPath = reqRichTextSine;
            EnableRegentFxDemandGate = reqRegentFxGate;
            EnableSpinePtrcallPoc = reqSpinePoc;
            EnableRunExternalPortraitWarmup = reqRunPortWarm;
            EnablePreloadGcThrottle = reqPreloadGc;
            EnableCardLabelColors = ResolveBool(_localOverrides.CardLabelColors,
                ReadEnvBool("STS2_CARD_LABEL_COLORS"), null, _baseValues.CardLabelColors);
            EnableProgressBackupText = ResolveBool(_localOverrides.ProgressBackupText,
                ReadEnvBool("STS2_PROGRESS_BACKUP_TEXT"), null, _baseValues.ProgressBackupText);
            EnableClaudeFoolOptimization = ResolveBool(_localOverrides.ClaudeFoolOptimization,
                ReadEnvBool("STS2_CLAUDE_FOOL_OPTIMIZATION"), null, _baseValues.ClaudeFoolOptimization);
        }

        internal static bool TryParseBool(string val, out bool result) {
            if (string.Equals(val, "true", StringComparison.OrdinalIgnoreCase) || val == "1") {
                result = true;
                return true;
            }
            if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) || val == "0") {
                result = false;
                return true;
            }
            result = false;
            return false;
        }

        public static string BuildEffectiveSummary(string renderBackend) {
            StringBuilder sb = new StringBuilder(320);
            sb.Append("ver=").Append(ModVersion).Append("(").Append(BatchTag).Append(")");
            sb.Append(" cfg=").Append(ConfigSourceTag ?? "StaticDefaults");
            sb.Append(" hotReload=").Append(HotReloadSupported ? "True" : "False(RestartRequired)");
            sb.Append(" gc=").Append(GCSettings.IsServerGC ? "Server" : "Workstation").Append("/").Append(GCSettings.LatencyMode);
            sb.Append(" backend=").Append(string.IsNullOrEmpty(renderBackend) ? "unknown" : renderBackend);
            sb.Append(" opt[SpOpt=").Append(EnableSpirePokerOptimization);
            sb.Append(",SpFxWarm=").Append(EnableSpirePokerFxWarmup);
            sb.Append(",SP=").Append(EnableSpirePokerAdapter);
            sb.Append(",CombatAlloc=").Append(EnableCombatAllocOptimization);
            sb.Append(",QR=").Append(EnableQuickRestartAdapter);
            sb.Append(",Spine=").Append(EnableSpineAutoPlayerAdapter).Append("]");
            sb.Append(" diag[Basic=").Append(EnableBasicDiagnostics);
            sb.Append(",Hitch=").Append(EnableDetailedHitchTrace);
            sb.Append(",VanillaTel=").Append(EnableVanillaTelemetry);
            sb.Append(",SolverTel=").Append(EnableCombatSolverTelemetry);
            sb.Append(",ClrGc=").Append(EnableClrGcTelemetry);
            sb.Append(",CombatTel=").Append(EnableCombatPerfTelemetry).Append("]");
            sb.Append(" exp[SharedPreload=").Append(EnableSharedVisualPreload).Append("(").Append(SharedVisualPreloadMode).Append("),HarModCache=").Append(EnableHarmonyModuleCache).Append(",CombatHookCap=").Append(EnableCombatHookCapacity).Append(",SpirePokerAsyncLog=").Append(EnableSpirePokerAsyncLog).Append(",CombatPlayersSnap=").Append(EnableCombatPlayersSnapshot).Append(",RegentFontLookup=").Append(EnableRegentFontLookup).Append("(").Append(RegentFontLookupMode).Append(",EmptyFont=").Append(EnableRegentEmptyFontScope).Append(",HlScope=").Append(EnableRegentHighlightScope).Append(",PortScope=").Append(EnableRegentPortraitScope).Append(",TextScope=").Append(EnableRegentTextScope).Append("),RegentSafe=").Append(EnableRegentResourceSafety).Append("(Port=").Append(EnableRegentPortraitSafety).Append(",Frame=").Append(EnableRegentFrameMaskSafety).Append(",Cache=").Append(EnableRegentTextureCacheSafety).Append("),StringNameAscii=").Append(EnableGodotStringNameAsciiFastPath).Append(",RichTextSineFastPath=").Append(EnableRichTextSineFastPath).Append(",SpirePokerSilhouetteFastPath=").Append(EnableSpirePokerSilhouetteMaskFastPath).Append(",RegentFxGate=").Append(EnableRegentFxDemandGate).Append(",CombatModSubs=").Append(EnableCombatModSubscribersFastPath).Append(",RunPortWarm=").Append(EnableRunExternalPortraitWarmup).Append(",CardPool=").Append(EnableCardPoolSignals).Append(",CardLabelColors=").Append(EnableCardLabelColors).Append(",ProgressText=").Append(EnableProgressBackupText).Append(",ClaudeFool=").Append(EnableClaudeFoolOptimization).Append(",PreloadGc=").Append(EnablePreloadGcThrottle).Append("]");
            return sb.ToString();
        }
    }
}
