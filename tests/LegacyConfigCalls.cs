// These historical signatures are used only by regression fixtures.
using System;

namespace Sts2PerfCompatFix {
    internal static partial class CompatConfig {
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
    }
}
