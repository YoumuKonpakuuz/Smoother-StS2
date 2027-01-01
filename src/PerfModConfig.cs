using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using BaseLib.Config;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Localization;

namespace Sts2PerfCompatFix {
    /// <summary>
    /// BaseLib SimpleModConfig adapter exposing unified per-mod optimization switches
    /// and opt-in troubleshooting diagnostics in the in-game BaseLib Mod Config screen.
    /// </summary>
    public sealed class PerfModConfig : SimpleModConfig {
        public const string ModConfigId = "Sts2PerfCompatFix";
        private static PerfModConfig _instance;
        private static LocTable _lastInjectedSettingsTable;
        private static bool _localeSubscribed;
        private static volatile bool _localizationHooked;
        private static bool _enableCrashDiagnostics;
        private static bool _crashPreferenceInitialized;
        private static bool _crashPreferenceChanged;
        private static bool? _preservedSilOptIn;
        private static bool? _preservedCardPileOptIn;
        private static bool? _preservedCombatModSubsOptIn;
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly JsonSerializerOptions JsonWriteOptions = new JsonSerializerOptions { WriteIndented = true };

        internal static bool NeedsLocalizationHook {
            get { return !_localizationHooked; }
        }

        [ConfigSection("Recommended")]
        [ConfigButton("EnableRecommendedAction", Color = "#287A68")]
        [ConfigHoverTip(true)]
        private void EnableRecommended() {
            if (!NeedsRecommended()) return;
            ApplyDailyOptimizations();
            Save();
        }

        private static bool NeedsRecommended() {
            return !EnableSpineReadbackBypass || !EnableSharedVisualPreload || !EnablePreloadGcThrottle ||
                !EnableHarmonyModuleCache || !EnableGodotStringNameAsciiFastPath || !EnableSpineAutoPlayerAdapter ||
                !EnableCombatHookCapacity || !EnableRichTextSineFastPath || !EnableProgressBackupText ||
                !EnableCardLabelColors || !EnableSpirePokerOptimization || !EnableQuickRestartAdapter ||
                !EnableRegentFontLookup || !EnableRegentFxDemandGate || !EnableClaudeFoolOptimization;
        }

        // Recovery only changes the three original opt-ins, never the whole preset.
        private static void SetCoreDefaults(bool enabled) {
            EnableSpineReadbackBypass = enabled;
            EnableSharedVisualPreload = enabled;
            EnablePreloadGcThrottle = enabled;
        }

        [ConfigSection("Optional", CollapsedByDefault = true)]
        [ConfigHoverTip(true)]
        public static bool EnableExclusiveFullscreen { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRunExternalPortraitWarmup { get; set; }

        [ConfigSection("General", CollapsedByDefault = true)]
        [ConfigHoverTip(true)]
        public static bool EnableSpineReadbackBypass { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableSharedVisualPreload { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableHarmonyModuleCache { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableGodotStringNameAsciiFastPath { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableSpineAutoPlayerAdapter { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableCombatHookCapacity { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRichTextSineFastPath { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableProgressBackupText { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableCardLabelColors { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnablePreloadGcThrottle { get; set; }

        [ConfigSection("ModSpecific", CollapsedByDefault = true)]
        [ConfigHoverTip(true)]
        public static bool EnableSpirePokerOptimization { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableQuickRestartAdapter { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRegentFontLookup { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRegentFxDemandGate { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableClaudeFoolOptimization { get; set; }

        [ConfigSection("Diagnostics", CollapsedByDefault = true)]
        [ConfigHoverTip(true)]
        public static bool EnableCrashDiagnostics {
            get { return _enableCrashDiagnostics; }
            set {
                if (_enableCrashDiagnostics == value) return;
                _enableCrashDiagnostics = value;
                _crashPreferenceChanged = true;
                CrashDiagnostics.Request(value);
            }
        }

        [ConfigHoverTip(true)]
        public static bool EnableBasicDiagnostics { get; set; }

        [ConfigVisibleIf("EnableBasicDiagnostics")]
        [ConfigHoverTip(true)]
        public static bool EnableDetailedHitchTrace { get; set; }

        [ConfigVisibleIf("EnableBasicDiagnostics")]
        [ConfigHoverTip(true)]
        public static bool EnableVanillaTelemetry { get; set; }

        [ConfigVisibleIf("EnableBasicDiagnostics")]
        [ConfigHoverTip(true)]
        public static bool EnableCombatSolverTelemetry { get; set; }

        [ConfigVisibleIf("EnableBasicDiagnostics")]
        [ConfigHoverTip(true)]
        public static bool EnableClrGcTelemetry { get; set; }

        [ConfigVisibleIf("EnableBasicDiagnostics")]
        [ConfigHoverTip(true)]
        public static bool EnableCombatPerfTelemetry { get; set; }

        static PerfModConfig() {
            ApplyDefaults();
        }

        internal static void ApplyDailyOptimizations() {
            EnableHarmonyModuleCache = true;
            EnableGodotStringNameAsciiFastPath = true;
            EnableSpineAutoPlayerAdapter = true;

            EnableSpirePokerOptimization = true;
            EnableQuickRestartAdapter = true;

            SetCoreDefaults(true);
            EnableCombatHookCapacity = true;
            EnableRichTextSineFastPath = true;
            EnableProgressBackupText = true;
            EnableCardLabelColors = true;
            EnableRegentFontLookup = true;
            EnableRegentFxDemandGate = true;
            EnableClaudeFoolOptimization = true;
        }

        private static void ApplyDefaults() {
            EnableExclusiveFullscreen = false;
            ApplyDailyOptimizations();
            EnableRunExternalPortraitWarmup = false;

            EnableBasicDiagnostics = false;
            EnableDetailedHitchTrace = false;
            EnableVanillaTelemetry = false;
            EnableCombatSolverTelemetry = false;
            EnableClrGcTelemetry = false;
            EnableCombatPerfTelemetry = false;
        }

        internal static void ResetStaticDefaultsForTest() {
            _instance = null;
            _preservedSilOptIn = null;
            _preservedCardPileOptIn = null;
            _preservedCombatModSubsOptIn = null;
            _enableCrashDiagnostics = false;
            _crashPreferenceInitialized = false;
            _crashPreferenceChanged = false;

            ApplyDefaults();
        }

        public PerfModConfig() : base() {
        }

        private static void GodotInfoLog(string msg) {
            try { GD.Print(msg); } catch {}
        }

        private static void GodotWarnLog(string msg) {
            try { GD.PushWarning(msg); } catch {}
        }

        private static void RegisterDefaultBaseLibInstance() {
            _instance = new PerfModConfig();
            _instance.ConfigChanged += OnConfigChanged;
            _instance.OnConfigReloaded += OnConfigReloadedHandler;
            ModConfigRegistry.Register(ModConfigId, _instance);
        }

        public static void RegisterAndSync() {
            if (_instance == null) {
                string cfgPath = null;
                try {
                    string userDir = OS.GetUserDataDir();
                    if (!string.IsNullOrEmpty(userDir)) {
                        cfgPath = Path.Combine(Path.Combine(userDir, "mod_configs"), ModConfigId + ".cfg");
                    }
                } catch {}

                string note;
                RegisterAndSyncCore(
                    cfgPath,
                    null,
                    RegisterDefaultBaseLibInstance,
                    GodotInfoLog,
                    GodotWarnLog,
                    out note
                );
                return;
            }
            CompatConfig.SetPreservedUserSubOptIns(_preservedSilOptIn, _preservedCardPileOptIn, _preservedCombatModSubsOptIn);
            _instance.InjectLocalizedStringsSafe(false);
            SyncToCompatConfig("BaseLibConfig");
        }

        internal static bool IsFatalMigrationFailure(string note) {
            if (string.IsNullOrEmpty(note)) return false;
            return note == "EmptyFile" ||
                   note == "CorruptNullDict" ||
                   note.StartsWith("CorruptJson:", StringComparison.Ordinal) ||
                   note.StartsWith("CorruptSubPrefs:", StringComparison.Ordinal) ||
                   note.StartsWith("BackupFailed:", StringComparison.Ordinal) ||
                   note.StartsWith("SubPrefsWriteFailed:", StringComparison.Ordinal) ||
                   note.StartsWith("ConfigWriteFailed:", StringComparison.Ordinal) ||
                   note.StartsWith("ReadError:", StringComparison.Ordinal);
        }

        internal static bool IsFatalBeta5MigrationFailure(string note) {
            return IsFatalMigrationFailure(note);
        }

        private static string DecodeUtf8StripBom(byte[] rawBytes) {
            if (rawBytes == null || rawBytes.Length == 0) return string.Empty;
            int offset = 0;
            if (rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF) {
                offset = 3;
            }
            string s = Encoding.UTF8.GetString(rawBytes, offset, rawBytes.Length - offset);
            if (s.Length > 0 && s[0] == '\uFEFF') {
                s = s.Substring(1);
            }
            return s;
        }

        internal static bool RegisterAndSyncCore(
            string cfgPath,
            Func<string, string, bool> nonOverwritingBackupCreator,
            Action registerWithBaseLib,
            Action<string> infoLog,
            Action<string> warnLog,
            out string migrationNote
        ) {
            migrationNote = "NoCfgPath";
            _preservedSilOptIn = null;
            _preservedCardPileOptIn = null;
            _preservedCombatModSubsOptIn = null;

            string subPrefsPath = null;
            if (!string.IsNullOrEmpty(cfgPath)) {
                subPrefsPath = GetBeta5SubPrefsPath(cfgPath);

                bool migrated = MigrateUserConfigFile(cfgPath, subPrefsPath, nonOverwritingBackupCreator, ConfigMigrationScope.All, out migrationNote);
                if (migrated) {
                    if (infoLog != null) {
                        try { infoLog("[Sts2PerfCompatFix] Migrated BaseLib config: " + migrationNote); } catch {}
                    }
                } else if (!string.IsNullOrEmpty(migrationNote) &&
                           (migrationNote.IndexOf("Corrupt", StringComparison.Ordinal) >= 0 ||
                            migrationNote.IndexOf("Failed", StringComparison.Ordinal) >= 0 ||
                            migrationNote.IndexOf("ReadError", StringComparison.Ordinal) >= 0)) {
                    if (warnLog != null) {
                        try { warnLog("[Sts2PerfCompatFix] BaseLib config migration note: " + migrationNote); } catch {}
                    }
                }

                if (IsFatalMigrationFailure(migrationNote)) {
                    if (warnLog != null) {
                        try {
                            warnLog("[Sts2PerfCompatFix] Skipping BaseLib config registration/auto-save for this launch to preserve original config untouched (" + migrationNote + ").");
                        } catch {}
                    }
                    // If a damaged file cannot be read, do not infer consent to the new defaults.
                    SetCoreDefaults(false);
                    TryApplyReadOnlyConfigFallback(cfgPath, subPrefsPath);
                    CompatConfig.SetPreservedUserSubOptIns(_preservedSilOptIn, _preservedCardPileOptIn, _preservedCombatModSubsOptIn);
                    SyncToCompatConfig("ReadOnlyFallback(MigrationFailed)");
                    return false;
                }

                bool? silOpt;
                bool? cardOpt;
                bool? subsOpt;
                if (ModFiles.Current != null)
                    ParseSubPrefs(ModFiles.Current.ReadPreferences(subPrefsPath, migrated), out silOpt, out cardOpt, out subsOpt);
                else
                    LoadBeta5SubPrefs(subPrefsPath, out silOpt, out cardOpt, out subsOpt);
                _preservedSilOptIn = silOpt;
                _preservedCardPileOptIn = cardOpt;
                _preservedCombatModSubsOptIn = subsOpt;
            }

            if (registerWithBaseLib != null) {
                registerWithBaseLib();
            }
            CompatConfig.SetPreservedUserSubOptIns(_preservedSilOptIn, _preservedCardPileOptIn, _preservedCombatModSubsOptIn);
            if (_instance != null) {
                _instance.InjectLocalizedStringsSafe(false);
            }
            SyncToCompatConfig("BaseLibConfig");
            return true;
        }

        private static void TryApplyReadOnlyConfigFallback(string cfgPath, string subPrefsPath) {
            try {
                if (!string.IsNullOrEmpty(subPrefsPath) && File.Exists(subPrefsPath)) {
                    bool? silOpt;
                    bool? cardOpt;
                    bool? subsOpt;
                    LoadBeta5SubPrefs(subPrefsPath, out silOpt, out cardOpt, out subsOpt);
                    _preservedSilOptIn = silOpt;
                    _preservedCardPileOptIn = cardOpt;
                    _preservedCombatModSubsOptIn = subsOpt;
                }
            } catch {}

            if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath)) return;
            try {
                string raw = DecodeUtf8StripBom(File.ReadAllBytes(cfgPath));
                if (string.IsNullOrWhiteSpace(raw)) return;
                Dictionary<string, string> dict = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
                if (dict == null) return;

                bool b;
                if (TryReadBoolKey(dict, "EnableHarmonyModuleCache", out b)) EnableHarmonyModuleCache = b;
                if (TryReadBoolKey(dict, "EnableGodotStringNameAsciiFastPath", out b)) EnableGodotStringNameAsciiFastPath = b;
                if (TryReadBoolKey(dict, "EnableSpineAutoPlayerAdapter", out b)) EnableSpineAutoPlayerAdapter = b;
                if (TryReadBoolKey(dict, "EnableCombatHookCapacity", out b)) EnableCombatHookCapacity = b;
                if (TryReadBoolKey(dict, "EnableRichTextSineFastPath", out b)) EnableRichTextSineFastPath = b;
                if (TryReadBoolKey(dict, "EnableProgressBackupText", out b)) EnableProgressBackupText = b;
                if (TryReadBoolKey(dict, "EnableCardLabelColors", out b)) EnableCardLabelColors = b;
                if (TryReadBoolKey(dict, "EnableExclusiveFullscreen", out b)) EnableExclusiveFullscreen = b;
                if (TryReadBoolKey(dict, "EnableSpirePokerOptimization", out b)) {
                    EnableSpirePokerOptimization = b;
                } else {
                    string warmKey, warmVal, adaptKey, adaptVal;
                    bool hasWarm = TryFindKeyIgnoreCase(dict, "EnableSpirePokerFxWarmup", out warmKey, out warmVal);
                    bool hasAdapt = TryFindKeyIgnoreCase(dict, "EnableSpirePokerAdapter", out adaptKey, out adaptVal);
                    bool bWarm, bAdapt;
                    if ((hasWarm && (!CompatConfig.TryParseBool(warmVal, out bWarm) || !bWarm)) ||
                        (hasAdapt && (!CompatConfig.TryParseBool(adaptVal, out bAdapt) || !bAdapt))) {
                        EnableSpirePokerOptimization = false;
                    }
                }
                if (TryReadBoolKey(dict, "EnableQuickRestartAdapter", out b)) EnableQuickRestartAdapter = b;
                if (TryReadBoolKey(dict, "EnableRegentFontLookup", out b)) EnableRegentFontLookup = b;
                if (TryReadBoolKey(dict, "EnableRegentFxDemandGate", out b)) EnableRegentFxDemandGate = b;
                if (TryReadBoolKey(dict, "EnableClaudeFoolOptimization", out b)) EnableClaudeFoolOptimization = b;
                if (TryReadBoolKey(dict, "EnableSharedVisualPreload", out b)) EnableSharedVisualPreload = b;
                if (TryReadBoolKey(dict, "EnableSpineReadbackBypass", out b)) EnableSpineReadbackBypass = b;
                if (TryReadBoolKey(dict, "EnableRunExternalPortraitWarmup", out b)) EnableRunExternalPortraitWarmup = b;
                if (TryReadBoolKey(dict, "EnablePreloadGcThrottle", out b)) EnablePreloadGcThrottle = b;
                if (TryReadBoolKey(dict, "EnableBasicDiagnostics", out b)) EnableBasicDiagnostics = b;
                if (TryReadBoolKey(dict, "EnableDetailedHitchTrace", out b)) EnableDetailedHitchTrace = b;
                if (TryReadBoolKey(dict, "EnableVanillaTelemetry", out b)) EnableVanillaTelemetry = b;
                if (TryReadBoolKey(dict, "EnableCombatSolverTelemetry", out b)) EnableCombatSolverTelemetry = b;
                if (TryReadBoolKey(dict, "EnableClrGcTelemetry", out b)) EnableClrGcTelemetry = b;
                if (TryReadBoolKey(dict, "EnableCombatPerfTelemetry", out b)) EnableCombatPerfTelemetry = b;
            } catch {}
        }

        private static bool TryReadBoolKey(Dictionary<string, string> dict, string key, out bool value) {
            value = false;
            string foundKey;
            string rawVal;
            if (!TryFindKeyIgnoreCase(dict, key, out foundKey, out rawVal)) return false;
            return CompatConfig.TryParseBool(rawVal, out value);
        }

        internal static void EnsureLocalizationReadySafe() {
            EnsureLocalizationReadySafe(false);
        }

        internal static void EnsureLocalizationReadySafe(bool force) {
            PerfModConfig inst = _instance;
            if (inst != null) {
                inst.InjectLocalizedStringsSafe(force);
            }
        }

        private static void OnLocaleChanged() {
            EnsureLocalizationReadySafe(true);
        }

        public override bool VisibleInModList() {
            InjectLocalizedStringsSafe(false);
            return base.VisibleInModList();
        }

        internal static void InitializeCrashPreference(string assemblyLocation) {
            _crashPreferenceChanged = false;
            _crashPreferenceInitialized = true;
            CrashDiagnostics.Initialize(assemblyLocation);
        }

        internal static string GetBeta5SubPrefsPath(string cfgPath) {
            if (string.IsNullOrEmpty(cfgPath)) return null;
            string dir = Path.GetDirectoryName(cfgPath);
            string baseName = Path.GetFileNameWithoutExtension(cfgPath);
            if (string.IsNullOrEmpty(baseName)) baseName = ModConfigId;
            return string.IsNullOrEmpty(dir)
                ? (baseName + ".subprefs.json")
                : Path.Combine(dir, baseName + ".subprefs.json");
        }

        private static readonly string[] Beta5GraduatedRetiredKeys = new string[] {
            "EnableSpirePokerAsyncLog",
            "EnableCombatPlayersSnapshot",
            "EnableControllerInputsCache"
        };

        private static readonly string[] Beta5DeferredRetiredKeys = new string[] {
            "EnableSpirePokerSilhouetteMaskFastPath",
            "EnableCardModelPileFastPath",
            "EnableCombatModSubscribersFastPath"
        };

        private static readonly string[] Beta7RetiredKeys = new string[] {
            "EnableAnimeWaifuSilentAdapter",
            "EnableNecrobinderPortraitsAdapter"
        };

        private enum ConfigMigrationScope {
            LegacyOnly,
            RetiredOnly,
            All
        }

        internal static bool MigrateBeta5UserConfigFile(string cfgPath, string subPrefsPath, out string note) {
            return MigrateBeta5UserConfigFile(cfgPath, subPrefsPath, null, out note);
        }

        internal static bool MigrateBeta5UserConfigFile(
            string cfgPath,
            string subPrefsPath,
            Func<string, string, bool> nonOverwritingBackupCreator,
            out string note
        ) {
            return MigrateUserConfigFile(cfgPath, subPrefsPath, nonOverwritingBackupCreator, ConfigMigrationScope.RetiredOnly, out note);
        }

        private static bool MigrateUserConfigFile(
            string cfgPath,
            string subPrefsPath,
            Func<string, string, bool> nonOverwritingBackupCreator,
            ConfigMigrationScope scope,
            out string note
        ) {
            if (string.IsNullOrEmpty(cfgPath)) {
                note = "MissingFile";
                return false;
            }

            if (string.IsNullOrEmpty(subPrefsPath)) {
                subPrefsPath = GetBeta5SubPrefsPath(cfgPath);
            }

            byte[] rawBytes;
            string rawText;
            try {
                rawBytes = ReadOptionalConfigBytes(cfgPath);
                if (rawBytes == null) {
                    note = "MissingFile";
                    return false;
                }
                rawText = DecodeUtf8StripBom(rawBytes);
            } catch (Exception ex) {
                note = "ReadError:" + ex.GetType().Name;
                return false;
            }

            if (string.IsNullOrWhiteSpace(rawText)) {
                note = "EmptyFile";
                return false;
            }

            string legacyBackup = cfgPath + ".bak";
            string beta5Backup = cfgPath + ".pre-beta5.bak";
            string corruptBackup = scope == ConfigMigrationScope.RetiredOnly ? beta5Backup : legacyBackup;
            Dictionary<string, string> dict;
            try {
                dict = JsonSerializer.Deserialize<Dictionary<string, string>>(rawText);
            } catch (Exception ex) {
                string corruptBakErr;
                if (!TryCreateNonOverwritingBackup(cfgPath, corruptBackup, rawBytes.Length, nonOverwritingBackupCreator, out corruptBakErr)) {
                    note = "BackupFailed:" + (corruptBakErr ?? "Unknown");
                    return false;
                }
                note = "CorruptJson:" + ex.GetType().Name;
                return false;
            }

            if (dict == null) {
                string nullBakErr;
                if (!TryCreateNonOverwritingBackup(cfgPath, corruptBackup, rawBytes.Length, nonOverwritingBackupCreator, out nullBakErr)) {
                    note = "BackupFailed:" + (nullBakErr ?? "Unknown");
                    return false;
                }
                note = "CorruptNullDict";
                return false;
            }

            string legacyNote = null;
            bool hasLegacyKeys = scope != ConfigMigrationScope.RetiredOnly && TryMigrateLegacySplitKeys(dict, out legacyNote);
            List<string> keysToRemove = new List<string>();
            List<string> deferredOptIns = new List<string>();
            bool hasBeta5Keys = false;
            bool hasBeta7Keys = false;
            if (scope != ConfigMigrationScope.LegacyOnly) {
                AddRetiredKeys(dict, Beta5GraduatedRetiredKeys, keysToRemove, null);
                AddRetiredKeys(dict, Beta5DeferredRetiredKeys, keysToRemove, deferredOptIns);
                int beta5Count = keysToRemove.Count;
                AddRetiredKeys(dict, Beta7RetiredKeys, keysToRemove, null);
                hasBeta5Keys = beta5Count > 0;
                hasBeta7Keys = keysToRemove.Count > beta5Count;
            }

            if (!hasLegacyKeys && keysToRemove.Count == 0) {
                note = scope == ConfigMigrationScope.LegacyOnly ? legacyNote : "NoRetiredKeys";
                return false;
            }

            string beta7Backup = null;
            string backupError;
            if (hasBeta7Keys && !TryCreateBeta7Backup(cfgPath, rawBytes, nonOverwritingBackupCreator, out beta7Backup, out backupError)) {
                note = "BackupFailed:" + backupError;
                return false;
            }
            if (hasLegacyKeys && !TryCreateNonOverwritingBackup(cfgPath, legacyBackup, rawBytes.Length, nonOverwritingBackupCreator, out backupError)) {
                note = "BackupFailed:" + backupError;
                return false;
            }
            if (hasBeta5Keys && !TryCreateNonOverwritingBackup(cfgPath, beta5Backup, rawBytes.Length, nonOverwritingBackupCreator, out backupError)) {
                note = "BackupFailed:" + backupError;
                return false;
            }

            for (int i = 0; i < keysToRemove.Count; i++) {
                dict.Remove(keysToRemove[i]);
            }

            if (!TryCommitConfigMigration(cfgPath, rawBytes, dict, subPrefsPath, deferredOptIns, out note)) {
                return false;
            }

            if (keysToRemove.Count == 0) {
                note = legacyNote;
                return true;
            }
            string migration = hasBeta7Keys ? "Beta7Migrated" : "Beta5Migrated";
            string backupNote = beta7Backup == null ? "" : ",Backup=" + Path.GetFileName(beta7Backup);
            note = migration + "(Removed=" + keysToRemove.Count + ",PreservedOptIn=" + deferredOptIns.Count + backupNote + ")";
            return true;
        }

        private static void AddRetiredKeys(
            Dictionary<string, string> config, string[] keys, List<string> removed, List<string> optedIn
        ) {
            for (int i = 0; i < keys.Length; i++) {
                string actualKey;
                string rawValue;
                if (!TryFindKeyIgnoreCase(config, keys[i], out actualKey, out rawValue)) continue;
                removed.Add(actualKey);
                bool value;
                if (optedIn != null && CompatConfig.TryParseBool(rawValue, out value) && value) optedIn.Add(keys[i]);
            }
        }

        private static bool TryCreateBeta7Backup(
            string cfgPath, byte[] original, Func<string, string, bool> overrideCreator,
            out string backupPath, out string error
        ) {
            backupPath = null;
            error = null;
            try {
                for (int i = 0; ; i++) {
                    string suffix = i == 0 ? "" : "." + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    string candidate = cfgPath + ".pre-beta7" + suffix + ".bak";
                    byte[] previous = ReadOptionalConfigBytes(candidate);
                    if (previous != null) {
                        if (!SameBytes(previous, original)) continue;
                    } else {
                        if (overrideCreator == null) {
                            File.Copy(cfgPath, candidate, false);
                        } else if (!overrideCreator(cfgPath, candidate)) {
                            error = "OverrideRejected";
                            return false;
                        }
                        if (!SameBytes(ReadOptionalConfigBytes(candidate), original)) {
                            error = "BackupVerifyMismatch";
                            return false;
                        }
                    }
                    backupPath = candidate;
                    return true;
                }
            } catch (Exception ex) {
                error = ex.GetType().Name;
                return false;
            }
        }

        private static bool TryCommitConfigMigration(
            string cfgPath, byte[] originalConfig, Dictionary<string, string> config,
            string subPrefsPath, List<string> deferredOptIns, out string note
        ) {
            string configTemp = null;
            string subPrefsTemp = null;
            byte[] originalSubPrefs = null;
            byte[] updatedSubPrefs = null;
            try {
                // Prepare the main file before touching the sidecar. A failed prepare leaves both files intact.
                try {
                    configTemp = StageConfigWrite(cfgPath, JsonSerializer.SerializeToUtf8Bytes(config, JsonWriteOptions));
                } catch (Exception ex) {
                    note = "ConfigWriteFailed:" + ex.GetType().Name;
                    return false;
                }

                if (deferredOptIns.Count > 0) {
                    try {
                        originalSubPrefs = ReadOptionalConfigBytes(subPrefsPath);
                        Dictionary<string, string> subPrefs = originalSubPrefs == null
                            ? new Dictionary<string, string>(StringComparer.Ordinal)
                            : JsonSerializer.Deserialize<Dictionary<string, string>>(DecodeUtf8StripBom(originalSubPrefs));
                        if (subPrefs == null) {
                            note = "CorruptSubPrefs:NullDict";
                            return false;
                        }

                        bool changed = false;
                        for (int i = 0; i < deferredOptIns.Count; i++) {
                            string key = deferredOptIns[i];
                            string existing;
                            if (subPrefs.TryGetValue(key, out existing) && existing == "True") continue;
                            subPrefs[key] = "True";
                            changed = true;
                        }
                        if (changed) {
                            updatedSubPrefs = JsonSerializer.SerializeToUtf8Bytes(subPrefs, JsonWriteOptions);
                            subPrefsTemp = StageConfigWrite(subPrefsPath, updatedSubPrefs);
                        }
                    } catch (JsonException ex) {
                        note = "CorruptSubPrefs:" + ex.GetType().Name;
                        return false;
                    } catch (Exception ex) {
                        note = "SubPrefsWriteFailed:" + ex.GetType().Name;
                        return false;
                    }
                }

                bool subPrefsReplaced = false;
                try {
                    if (!SameBytes(ReadOptionalConfigBytes(cfgPath), originalConfig)) {
                        note = "ConfigWriteFailed:SourceChanged";
                        return false;
                    }
                    if (subPrefsTemp != null) {
                        try {
                            if (!SameBytes(ReadOptionalConfigBytes(subPrefsPath), originalSubPrefs)) {
                                note = "SubPrefsWriteFailed:SourceChanged";
                                return false;
                            }
                            File.Move(subPrefsTemp, subPrefsPath, originalSubPrefs != null);
                            subPrefsReplaced = true;
                        } catch (Exception ex) {
                            note = "SubPrefsWriteFailed:" + ex.GetType().Name;
                            return false;
                        }
                    }

                    // Opt-ins must be durable before the old keys disappear from the main file.
                    File.Move(configTemp, cfgPath, true);
                } catch (Exception ex) {
                    note = "ConfigWriteFailed:" + ex.GetType().Name;
                    if (subPrefsReplaced) {
                        string rollbackError = TryRestoreSubPrefs(subPrefsPath, originalSubPrefs, updatedSubPrefs);
                        note += rollbackError == null ? ":SubPrefsRestored" : ":PartialCommit:" + rollbackError;
                    }
                    return false;
                }
            } finally {
                DeleteMigrationTemp(configTemp);
                DeleteMigrationTemp(subPrefsTemp);
            }
            note = null;
            return true;
        }

        private static string TryRestoreSubPrefs(string path, byte[] original, byte[] written) {
            string restoreTemp = null;
            try {
                if (original != null) restoreTemp = StageConfigWrite(path, original);
                if (!SameBytes(ReadOptionalConfigBytes(path), written)) return "SubPrefsChanged";
                if (restoreTemp != null) {
                    File.Move(restoreTemp, path, true);
                } else {
                    File.Delete(path);
                }
                return null;
            } catch (Exception ex) {
                return ex.GetType().Name;
            } finally {
                DeleteMigrationTemp(restoreTemp);
            }
        }

        private static byte[] ReadOptionalConfigBytes(string path) {
            try { return File.ReadAllBytes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static bool SameBytes(byte[] left, byte[] right) {
            if (left == null || right == null) return left == right;
            return new ReadOnlySpan<byte>(left).SequenceEqual(new ReadOnlySpan<byte>(right));
        }

        private static string StageConfigWrite(string path, byte[] bytes) {
            string tempPath = path + ".migration-" + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, System.IO.FileAccess.Write, FileShare.None)) {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                return tempPath;
            } catch {
                DeleteMigrationTemp(tempPath);
                throw;
            }
        }

        private static void DeleteMigrationTemp(string path) {
            if (path == null) return;
            try { File.Delete(path); } catch {}
        }

        private static bool TryCreateNonOverwritingBackup(
            string srcPath,
            string bakPath,
            long expectedBytes,
            Func<string, string, bool> overrideCreator,
            out string errorReason
        ) {
            errorReason = null;
            try {
                if (File.Exists(bakPath)) {
                    FileInfo existingInfo = new FileInfo(bakPath);
                    if (!existingInfo.Exists || existingInfo.Length <= 0L) {
                        errorReason = "ExistingBackupInvalid";
                        return false;
                    }
                    string existingRaw = DecodeUtf8StripBom(File.ReadAllBytes(bakPath));
                    if (string.IsNullOrWhiteSpace(existingRaw)) {
                        errorReason = "ExistingBackupInvalid";
                        return false;
                    }
                    Dictionary<string, string> existingDict = JsonSerializer.Deserialize<Dictionary<string, string>>(existingRaw);
                    if (existingDict == null || existingDict.Count == 0) {
                        errorReason = "ExistingBackupInvalid";
                        return false;
                    }
                    return true;
                }
                if (overrideCreator != null) {
                    if (!overrideCreator(srcPath, bakPath)) {
                        errorReason = "OverrideRejected";
                        return false;
                    }
                } else {
                    File.Copy(srcPath, bakPath, false);
                }
                FileInfo bakInfo = new FileInfo(bakPath);
                if (!bakInfo.Exists || bakInfo.Length != expectedBytes) {
                    errorReason = "BackupVerifyMismatch";
                    return false;
                }
                return true;
            } catch (Exception ex) {
                errorReason = ex.GetType().Name;
                return false;
            }
        }

        internal static void LoadBeta5SubPrefs(
            string subPrefsPath,
            out bool? silOptIn,
            out bool? cardPileOptIn,
            out bool? combatModSubsOptIn
        ) {
            silOptIn = null;
            cardPileOptIn = null;
            combatModSubsOptIn = null;
            if (string.IsNullOrEmpty(subPrefsPath) || !File.Exists(subPrefsPath)) return;
            try {
                ParseSubPrefs(File.ReadAllBytes(subPrefsPath), out silOptIn, out cardPileOptIn, out combatModSubsOptIn);
            } catch (Exception) { }
        }

        internal static bool ValidSubPrefs(byte[] bytes) {
            try { return JsonSerializer.Deserialize<Dictionary<string,string>>(DecodeUtf8StripBom(bytes)) != null; }
            catch (Exception) { return false; }
        }

        private static void ParseSubPrefs(byte[] bytes, out bool? silOptIn, out bool? cardPileOptIn, out bool? combatModSubsOptIn) {
            silOptIn = cardPileOptIn = combatModSubsOptIn = null;
            if (bytes == null) return;
            try {
                Dictionary<string,string> dict = JsonSerializer.Deserialize<Dictionary<string,string>>(DecodeUtf8StripBom(bytes));
                if (dict == null) return;
                silOptIn = TryReadTrueOnlyOptIn(dict, "EnableSpirePokerSilhouetteMaskFastPath");
                cardPileOptIn = TryReadTrueOnlyOptIn(dict, "EnableCardModelPileFastPath");
                combatModSubsOptIn = TryReadTrueOnlyOptIn(dict, "EnableCombatModSubscribersFastPath");
            } catch {
                silOptIn = null;
                cardPileOptIn = null;
                combatModSubsOptIn = null;
            }
        }

        private static bool? TryReadTrueOnlyOptIn(Dictionary<string, string> dict, string key) {
            string actualKey;
            string valStr;
            if (!TryFindKeyIgnoreCase(dict, key, out actualKey, out valStr)) return null;
            bool parsed;
            if (CompatConfig.TryParseBool(valStr, out parsed) && parsed) return true;
            return null;
        }

        /// <summary>Migrates the legacy split SpirePoker keys without retiring the newer UI keys.</summary>
        internal static bool MigrateLegacyUserConfigFile(string cfgPath, out string note) {
            return MigrateLegacyUserConfigFile(cfgPath, null, out note);
        }

        internal static bool MigrateLegacyUserConfigFile(
            string cfgPath,
            Func<string, string, bool> nonOverwritingBackupCreator,
            out string note
        ) {
            return MigrateUserConfigFile(cfgPath, null, nonOverwritingBackupCreator, ConfigMigrationScope.LegacyOnly, out note);
        }

        private static bool TryMigrateLegacySplitKeys(Dictionary<string, string> dict, out string note) {
            string newKeyFound;
            string newValStr;
            bool hasNew = TryFindKeyIgnoreCase(dict, "EnableSpirePokerOptimization", out newKeyFound, out newValStr);
            bool newParsedBool;
            bool hasValidNew = hasNew && CompatConfig.TryParseBool(newValStr, out newParsedBool);
            if (hasValidNew) {
                note = "AlreadyMigrated";
                return false;
            }

            string warmKey;
            string warmValStr;
            bool hasWarm = TryFindKeyIgnoreCase(dict, "EnableSpirePokerFxWarmup", out warmKey, out warmValStr);

            string adaptKey;
            string adaptValStr;
            bool hasAdapt = TryFindKeyIgnoreCase(dict, "EnableSpirePokerAdapter", out adaptKey, out adaptValStr);

            if (!hasWarm && !hasAdapt) {
                note = "NoLegacyKeys";
                return false;
            }

            bool explicitFalse = false;
            bool hasInvalid = hasNew && !hasValidNew;

            if (hasWarm) {
                bool bWarm;
                if (!CompatConfig.TryParseBool(warmValStr, out bWarm)) {
                    hasInvalid = true;
                } else if (!bWarm) {
                    explicitFalse = true;
                }
            }
            if (hasAdapt) {
                bool bAdapt;
                if (!CompatConfig.TryParseBool(adaptValStr, out bAdapt)) {
                    hasInvalid = true;
                } else if (!bAdapt) {
                    explicitFalse = true;
                }
            }

            // Conservative AND rule: any explicit False stays False; any unreadable legacy state
            // fails closed to False with backup preserved rather than silently enabling.
            bool migratedValue = !explicitFalse && !hasInvalid;

            if (hasNew && newKeyFound != null && !string.Equals(newKeyFound, "EnableSpirePokerOptimization", StringComparison.Ordinal)) {
                dict.Remove(newKeyFound);
            }
            if (hasWarm && warmKey != null) {
                dict.Remove(warmKey);
            }
            if (hasAdapt && adaptKey != null) {
                dict.Remove(adaptKey);
            }
            dict["EnableSpirePokerOptimization"] = migratedValue ? "True" : "False";

            note = explicitFalse ? "ExplicitFalsePreserved" : (hasInvalid ? "CorruptLegacyFailClosed" : "MigratedTrue");
            return true;
        }

        private static bool TryFindKeyIgnoreCase(Dictionary<string, string> dict, string targetKey, out string actualKey, out string val) {
            if (dict.TryGetValue(targetKey, out val)) {
                actualKey = targetKey;
                return true;
            }
            foreach (KeyValuePair<string, string> kv in dict) {
                if (string.Equals(kv.Key, targetKey, StringComparison.OrdinalIgnoreCase)) {
                    actualKey = kv.Key;
                    val = kv.Value;
                    return true;
                }
            }
            actualKey = null;
            val = null;
            return false;
        }

        private static void OnConfigChanged(object sender, EventArgs e) {
            if (_crashPreferenceInitialized && _crashPreferenceChanged) {
                try {
                    string path = Path.Combine(OS.GetUserDataDir(), "mod_configs", ModConfigId + ".cfg");
                    if (!CrashPreferenceMatchesFile(path)) {
                        _instance.Save();
                        if (!CrashPreferenceMatchesFile(path)) throw new IOException("Crash diagnostics preference was not confirmed on disk.");
                    }
                    _crashPreferenceChanged = false;
                } catch (Exception error) {
                    GD.PushWarning("[Sts2PerfCompatFix] Crash diagnostics changed for this session. Saved preference could not be confirmed: " + error.Message);
                }
            }
            SyncToCompatConfig("BaseLibConfig(Changed)");
        }

        private static bool CrashPreferenceMatchesFile(string path) {
            if (!File.Exists(path)) return false;
            using (JsonDocument json = JsonDocument.Parse(File.ReadAllText(path))) {
                JsonElement entry;
                bool persisted;
                return json.RootElement.TryGetProperty("EnableCrashDiagnostics", out entry) &&
                    bool.TryParse(entry.ToString(), out persisted) && persisted == EnableCrashDiagnostics;
            }
        }

        private static void OnConfigReloadedHandler() {
            SyncToCompatConfig("BaseLibConfig(Reloaded)");
        }

        private static void SyncToCompatConfig(string sourceTag) {
            CompatConfig.SetPreservedUserSubOptIns(_preservedSilOptIn, _preservedCardPileOptIn, _preservedCombatModSubsOptIn);
            CompatConfig.ApplyBeta7UiValues(
                sourceTag,
                EnableHarmonyModuleCache,
                EnableGodotStringNameAsciiFastPath,
                EnableSpineAutoPlayerAdapter,
                EnableCombatHookCapacity,
                EnableRichTextSineFastPath,
                EnableSpirePokerOptimization,
                EnableQuickRestartAdapter,
                EnableRegentFontLookup,
                EnableRegentFxDemandGate,
                EnableSharedVisualPreload,
                EnableSpineReadbackBypass,
                EnableRunExternalPortraitWarmup,
                EnablePreloadGcThrottle,
                EnableBasicDiagnostics,
                EnableDetailedHitchTrace,
                EnableVanillaTelemetry,
                EnableCombatSolverTelemetry,
                EnableClrGcTelemetry,
                EnableCombatPerfTelemetry,
                EnableClaudeFoolOptimization,
                EnableProgressBackupText,
                EnableCardLabelColors,
                EnableExclusiveFullscreen
            );
        }

        public override void SetupConfigUI(Control optionContainer) {
            InjectLocalizedStringsSafe(true);
            base.SetupConfigUI(optionContainer);
            var status = new Label { Name = "Sts2CrashDiagnosticsStatus", Visible = false };
            string language = ResolveLanguageBucket(LocManager.Instance == null ? null : LocManager.Instance.Language);
            var preset = new Label { Name = "Sts2RecommendedStatus" };
            Action refresh = delegate {
                if (!GodotObject.IsInstanceValid(preset) || preset.IsQueuedForDeletion()) return;
                preset.Text = NeedsRecommended()
                    ? Loc(language, "当前为自定义设置", "目前使用自訂設定", "Custom settings selected")
                    : Loc(language, "已选用推荐设置", "已選用推薦設定", "Recommended settings selected");
            };
            EventHandler onChange = delegate { refresh(); };
            preset.TreeEntered += delegate {
                ConfigChanged += onChange;
                OnConfigReloaded += refresh;
                refresh();
            };
            preset.TreeExiting += delegate {
                ConfigChanged -= onChange;
                OnConfigReloaded -= refresh;
            };
            optionContainer.AddChild(preset);
            optionContainer.MoveChild(preset, 0);
            Action update = delegate {
                if (!GodotObject.IsInstanceValid(status) || !status.IsInsideTree() || status.IsQueuedForDeletion()) return;
                string state = CrashDiagnostics.Status;
                status.Visible = EnableCrashDiagnostics || state != "Off";
                if (status.Visible) status.Text = CrashStatusText(language, state);
            };
            Callable deferredUpdate = Callable.From(update);
            Action changed = delegate {
                if (System.Threading.Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) update();
                else deferredUpdate.CallDeferred();
            };
            status.TreeExiting += delegate { CrashDiagnostics.StateChanged -= changed; };
            status.TreeEntered += update;
            optionContainer.AddChild(status);
            optionContainer.MoveChild(status, 0);
            CrashDiagnostics.StateChanged += changed;
        }

        private static string CrashStatusText(string language, string state) {
            switch (state) {
                case "On": return Loc(language, "崩溃诊断：正在监控", "當機診斷：正在監控", "Crash diagnostics: Monitoring");
                case "Starting": return Loc(language, "崩溃诊断：正在启动", "當機診斷：正在啟動", "Crash diagnostics: Starting");
                case "Stopping": return Loc(language, "崩溃诊断：正在停止", "當機診斷：正在停止", "Crash diagnostics: Stopping");
                case "StopUnconfirmed": return Loc(language, "崩溃诊断：尚未确认已停止", "當機診斷：尚未確認已停止", "Crash diagnostics: Stop not yet confirmed");
                case "Missing": return Loc(language, "崩溃诊断：缺少采集助手", "當機診斷：缺少擷取助手", "Crash diagnostics: Capture helper missing");
                case "Untrusted": return Loc(language, "崩溃诊断：采集助手校验失败", "當機診斷：擷取助手驗證失敗", "Crash diagnostics: Capture helper verification failed");
                case "Storage": return Loc(language, "崩溃诊断：报告读取或保存受限", "當機診斷：報告讀取或儲存受限", "Crash diagnostics: Report access or storage limited");
                case "Unavailable": return Loc(language, "崩溃诊断：采集不可用", "當機診斷：擷取無法使用", "Crash diagnostics: Capture unavailable");
                default: return Loc(language, "崩溃诊断：已关闭", "當機診斷：已關閉", "Crash diagnostics: Off");
            }
        }

        private void InjectLocalizedStringsSafe() {
            InjectLocalizedStringsSafe(false);
        }

        private void InjectLocalizedStringsSafe(bool force) {
            try {
                LocManager lm = LocManager.Instance;
                if (lm == null) return;
                if (!_localeSubscribed) {
                    lm.SubscribeToLocaleChange(OnLocaleChanged);
                    _localeSubscribed = true;
                }

                string lang = lm.Language ?? string.Empty;
                string prefix = this.ModPrefix ?? string.Empty;
                object lastRef = _lastInjectedSettingsTable;
                bool hookedFlag = _localizationHooked;
                TryMergeSettingsTableOnce(
                    force,
                    delegate { return lm.GetTable("settings_ui"); },
                    delegate(object t) {
                        bool spineInactive = force && EnableSpineReadbackBypass && !SpinePtrcallPoc.IsVerifiedBypassActive;
                        Dictionary<string, string> entries = BuildLocalizedEntries(prefix, lang, spineInactive);
                        ((LocTable)t).MergeWith(entries);
                    },
                    ref lastRef,
                    ref hookedFlag
                );
                _lastInjectedSettingsTable = (LocTable)lastRef;
                _localizationHooked = hookedFlag;
            } catch {
            }
        }

        internal static bool TryMergeSettingsTableOnce(
            bool force,
            Func<object> getTable,
            Action<object> mergeTable,
            ref object lastInjectedTable,
            ref bool hookedFlag) {
            if (getTable == null || mergeTable == null) return false;
            object table = getTable();
            if (table == null) return false;
            if (!force && object.ReferenceEquals(table, lastInjectedTable)) {
                hookedFlag = true;
                return false;
            }
            mergeTable(table);
            lastInjectedTable = table;
            hookedFlag = true;
            return true;
        }

        internal static string ResolveLanguageBucket(string lang) {
            if (string.IsNullOrEmpty(lang)) return "eng";
            if (lang.StartsWith("zht", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh-hant", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh_tw", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh-tw", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh_hk", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh-hk", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh_mo", StringComparison.OrdinalIgnoreCase) ||
                lang.StartsWith("zh-mo", StringComparison.OrdinalIgnoreCase)) {
                return "zht";
            }
            if (lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) {
                return "zhs";
            }
            return "eng";
        }

        internal static Dictionary<string, string> BuildLocalizedEntries(string prefix, string lang, bool spineInactive = false) {
            string pfx = prefix ?? string.Empty;
            string bucket = ResolveLanguageBucket(lang);
            Dictionary<string, string> entries = new Dictionary<string, string>(80);

            string trimmed = pfx.TrimEnd('-', '_', '.');
            if (!string.IsNullOrEmpty(trimmed)) {
                entries[trimmed + ".mod_title"] = Loc(bucket, "综合模组优化", "綜合模組優化", "STS2 Perf & Compat Fix");
            }

            AddSection(entries, pfx, "Recommended", Loc(bucket,
                "日常推荐（修改后重启游戏）",
                "日常推薦（變更後重新啟動遊戲）",
                "Recommended (restart after changes)"));

            AddSection(entries, pfx, "Optional", Loc(bucket,
                "可选 · 全屏与外部卡图",
                "選用 · 全螢幕與外部卡圖",
                "Optional display and card art"));

            AddSection(entries, pfx, "General", Loc(bucket,
                "高级 · 性能细节",
                "進階 · 效能細節",
                "Advanced performance"));

            AddSection(entries, pfx, "ModSpecific", Loc(bucket,
                "高级 · 模组兼容",
                "進階 · 模組相容",
                "Mod compatibility"));

            AddSection(entries, pfx, "Diagnostics", Loc(bucket,
                "排查问题与日志",
                "疑難排解與日誌",
                "Troubleshooting"));

            AddOption(entries, pfx, "EnableRecommended",
                Loc(bucket,
                    "日常性能与兼容优化",
                    "日常效能與相容性最佳化",
                    "Everyday performance and compatibility"),
                Loc(bucket,
                    "开启下方两组高级设置中的全部常规优化。保留独占全屏、外部卡图预热和诊断设置。重启游戏后生效。",
                    "開啟下方兩組進階設定中的所有常規最佳化。保留獨佔全螢幕、外部卡圖預載和診斷設定。重新啟動遊戲後生效。",
                    "Enables all general and mod compatibility optimizations. Keeps exclusive fullscreen, external card art and diagnostics unchanged. (Restart required)"));
            AddSection(entries, pfx, "EnableRecommendedAction", Loc(bucket,
                "一键推荐",
                "一鍵推薦",
                "Apply preset"));

            AddOption(entries, pfx, "EnableExclusiveFullscreen",
                Loc(bucket,
                    "独占全屏（可选）",
                    "獨佔全螢幕（選用）",
                    "Exclusive fullscreen (optional)"),
                Loc(bucket,
                    "在 Windows 全屏游玩时尝试减少画面提交卡顿。窗口模式不受影响。切换应用时可能短暂黑屏，录屏异常时请关闭此项。重启游戏后生效。",
                    "在 Windows 全螢幕遊玩時嘗試減少畫面提交卡頓。視窗模式不受影響。切換應用程式時可能短暫黑畫面，錄影異常時請關閉此選項。重新啟動遊戲後生效。",
                    "May reduce stutter in fullscreen on Windows. Leaves windowed mode unchanged. Switching apps may briefly blank the screen. Turn off if screen capture has issues. (Restart required)"));

            AddOption(entries, pfx, "EnableHarmonyModuleCache",
                Loc(bucket,
                    "加快模组查找",
                    "加快模組查找",
                    "Faster mod lookup"),
                Loc(bucket,
                    "记住补丁所属的模组，减少重复查找。也会加快商人皮肤组件的查找。重启游戏后生效。",
                    "記住補丁所屬的模組，減少重複查找。也會加快商人造型元件的查找。重新啟動遊戲後生效。",
                    "Remembers which mod owns each patch and speeds up merchant skin lookups. (Restart required)"));

            AddOption(entries, pfx, "EnableGodotStringNameAsciiFastPath",
                Loc(bucket,
                    "加快界面节点查找",
                    "加快介面節點查找",
                    "Faster UI node lookup"),
                Loc(bucket,
                    "查找界面组件时，减少处理短英文名称所需的临时内存。中文等名称仍由游戏处理。重启游戏后生效。",
                    "查找介面元件時，減少處理短英文名稱所需的暫存記憶體。中文等名稱仍由遊戲處理。重新啟動遊戲後生效。",
                    "Uses less temporary memory for short ASCII names when looking up interface elements. Other names use the original game logic. (Restart required)"));

            AddOption(entries, pfx, "EnableSpineAutoPlayerAdapter",
                Loc(bucket,
                    "动画和皮肤兼容修复",
                    "動畫與造型相容修復",
                    "Animation and skin compatibility"),
                Loc(bucket,
                    "为缺少默认动作的骨骼选择待机动画，并兼容部分使用旧版动画接口的皮肤，避免选角时反复报错。重启游戏后生效。",
                    "為缺少預設動作的骨骼選擇待機動畫，並相容部分使用舊版動畫介面的造型，避免選角時反覆報錯。重新啟動遊戲後生效。",
                    "Selects an idle animation when the default is missing. Also repairs supported input handlers in skins built for an older animation API. (Restart required)"));

            AddOption(entries, pfx, "EnableSpirePokerOptimization",
                Loc(bucket,
                    "星之符文（SpirePoker）卡顿优化",
                    "星之符文（SpirePoker）卡頓優化",
                    "SpirePoker Performance Optimization"),
                Loc(bucket,
                    "提前加载卡框和特效，减少重复刷新。SpirePoker.log 改为后台写入，繁忙或异常退出时可能丢失部分日志。存档不受影响。未启用对应模组时自动跳过。重启游戏后生效。",
                    "提前載入卡框和特效，減少重複更新。SpirePoker.log 改為背景寫入，忙碌或異常結束時可能遺失部分日誌。存檔不受影響。未啟用對應模組時自動略過。重新啟動遊戲後生效。",
                    "Preloads frames and effects, reduces repeated refreshes and writes SpirePoker.log in the background. Some log entries may be dropped under load or on failure. Saves are unaffected. Only applies to SpirePoker. Restart required."));

            AddOption(entries, pfx, "EnableQuickRestartAdapter",
                Loc(bucket,
                    "快速重开（QuickRestart）性能优化",
                    "快速重開（QuickRestart）效能優化",
                    "QuickRestart Performance Optimization"),
                Loc(bucket,
                    "缓存按键期间的存档检测结果，减少重复轮询开销；未安装 QuickRestart 时自动跳过。（修改后需重启游戏生效）",
                    "快取按鍵期間的存檔檢測結果，減少重複輪詢開銷；未安裝 QuickRestart 時自動略過。（修改後需重啟遊戲生效）",
                    "Caches save checks while holding the restart key to reduce repeated polling. Skipped if QuickRestart is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableSharedVisualPreload",
                Loc(bucket,
                    "提前加载战斗资源",
                    "提前載入戰鬥資源",
                    "Preload combat assets"),
                Loc(bucket,
                    "提前加载卡图、字体和演出资源。单人游戏还会参考模组作者的提示和本机实战记录，在下次开局时准备常用贴图。可能增加开局时间和内存占用。重启游戏后生效。",
                    "預先載入卡圖、字型和演出資源。單人遊戲也會參考模組作者的提示與本機實戰紀錄，在下次開局時準備常用貼圖。可能增加開局時間和記憶體用量。重新啟動遊戲後生效。",
                    "Preloads card art, fonts and effects. In single player, mod hints and local combat history help prepare common textures at the next run start. May increase loading time and memory use. Restart required."));

            AddOption(entries, pfx, "EnableCombatHookCapacity",
                Loc(bucket,
                    "减少战斗临时内存分配",
                    "減少戰鬥暫存記憶體配置",
                    "Reduce temporary allocations in combat"),
                Loc(bucket,
                    "减少出牌和回收卡牌时的重复查找与临时内存分配。若遇到战斗事件异常，可关闭此项并重启游戏。",
                    "減少出牌和回收卡牌時的重複查找與暫時記憶體配置。若遇到戰鬥事件異常，可關閉此項並重新啟動遊戲。",
                    "Reduces repeated lookups and temporary allocations when playing and recycling cards. Turn it off if combat events misbehave. Restart required."));

            AddOption(entries, pfx, "EnableRegentFontLookup",
                Loc(bucket,
                    "储君卡面重制（RegentCardsAnimeRework）卡顿优化",
                    "儲君卡面重製（RegentCardsAnimeRework）卡頓優化",
                    "RegentCardsAnimeRework Performance Optimization"),
                Loc(bucket,
                    "只为有重制效果的卡牌刷新字体、插图和动画，减少其他卡牌的重复计算。未启用对应模组时自动跳过。重启游戏后生效。",
                    "只為有重製效果的卡牌更新字型、插圖和動畫，減少其他卡牌的重複計算。未啟用對應模組時自動略過。重新啟動遊戲後生效。",
                    "Skips repeated font, art and animation work for cards without a custom rework. Only applies to RegentCardsAnimeRework. Restart required."));

            AddOption(entries, pfx, "EnableClaudeFoolOptimization",
                Loc(bucket, "愚者皮肤（ClaudeFool）优化", "愚者造型（ClaudeFool）最佳化", "ClaudeFool Skin Optimization"),
                Loc(bucket,
                    "单人使用愚者时随开局加载动作图集，减少每场进战的停顿。图集会更早占用显存。兼容版本中优先准备常用动作，分散后续预计算。王冠提示缺字时使用游戏中文字体，字形可能略有变化。重启后生效。",
                    "單人使用愚者時隨開局載入動作圖集，減少每場進入戰鬥的停頓。圖集會較早占用顯示記憶體。相容版本中優先準備常用動作，分散後續預先計算。王冠提示缺字時使用遊戲中文字型，字形可能略有變化。重啟後生效。",
                    "Loads the solo Fool's action textures at run start to reduce stalls in each battle. Video memory is used earlier. Spaces out idle preparation after priority poses in supported skins. Missing Chinese glyphs in crown tips use the game's font and may look different. Restart required."));

            AddOption(entries, pfx, "EnableRegentFxDemandGate",
                Loc(bucket,
                    "万象辉星（RegentFX）按需特效优化",
                    "萬象輝星（RegentFX）按需特效優化",
                    "RegentFX On-Demand VFX Optimization"),
                Loc(bucket,
                    "单人战斗中仅在牌堆出现「万象辉星」时才创建对应特效控制器，减少无关战斗的卡顿与资源初始化；未安装 RegentFX 时自动跳过。（修改后需重启游戏生效）",
                    "單人戰鬥中僅在牌堆出現「萬象輝星」時才建立對應特效控制器，減少無關戰鬥的卡頓與資源初始化；未安裝 RegentFX 時自動略過。（修改後需重啟遊戲生效）",
                    "Defers creating RegentFX's Supermassive VFX controller in singleplayer until Supermassive is present in combat piles, reducing unrelated combat hitches. Skipped if RegentFX is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableProgressBackupText",
                Loc(bucket, "加快进度备份的文本读取", "加快進度備份的文字讀取", "Read Progress Text Faster During Backup"),
                Loc(bucket,
                    "为较大的纯 ASCII 进度文件加快文本解码。游戏仍按原流程校验、备份和写入。重启后生效。",
                    "為較大的純 ASCII 進度檔加快文字解碼。遊戲仍按原流程驗證、備份和寫入。重啟後生效。",
                    "Speeds up decoding for large ASCII progress files. The game handles validation, backups and writes as usual. Restart required."));

            AddOption(entries, pfx, "EnableCardLabelColors",
                Loc(bucket,
                    "减少重复排版和上色",
                    "減少重複排版和上色",
                    "Reuse text measurements and colors"),
                Loc(bucket,
                    "复用同一帧中相同文字的字号判断，跳过手牌名称和费用的重复上色。若出现字号或颜色异常，可关闭此项并重启游戏。",
                    "重用同一影格中相同文字的字級判斷，略過手牌名稱和費用的重複上色。若出現字級或顏色異常，可關閉此項並重新啟動遊戲。",
                    "Reuses matching font-size checks within a frame and avoids redundant title and cost color updates. Disable if text size or colors look incorrect. (Restart required)"));

            AddOption(entries, pfx, "EnableRichTextSineFastPath",
                Loc(bucket,
                    "优化波浪文字",
                    "最佳化波浪文字",
                    "Smoother wavy text"),
                Loc(bucket,
                    "减少绘制波浪文字时的临时内存占用，保留原有颜色、显隐和动画。重启游戏后生效。",
                    "減少繪製波浪文字時的暫存記憶體用量，保留原有顏色、顯隱和動畫。重新啟動遊戲後生效。",
                    "Uses less temporary memory when drawing wavy text. Preserves colors, visibility and motion. (Restart required)"));

            AddOption(entries, pfx, "EnableSpineReadbackBypass",
                spineInactive ? Loc(bucket,
                    "减少动画卡顿（Spine 本次未生效）",
                    "減少動畫卡頓（Spine 本次未生效）",
                    "Smoother animations (Spine inactive this session)") : Loc(bucket,
                    "减少动画卡顿（Spine）",
                    "減少動畫卡頓（Spine）",
                    "Smoother animations (Spine)"),
                Loc(bucket,
                    "减少骨骼动画和抽牌时的显卡等待，保留原有动画。启动时会核对游戏和 Spine 版本，不匹配就自动跳过。若动画显示异常，可关闭此项并重启游戏。",
                    "減少骨骼動畫和抽牌時的顯示卡等待，保留原有動畫。啟動時會核對遊戲和 Spine 版本，不符就自動略過。若動畫顯示異常，可關閉此項並重新啟動遊戲。",
                    "Reduces GPU readbacks during skeletal animation and card draws. Runs on verified game and Spine builds only. If animations look wrong, disable this option. (Restart required)"));

            AddOption(entries, pfx, "EnableRunExternalPortraitWarmup",
                Loc(bucket,
                    "额外缓存外置立绘包",
                    "額外快取外部立繪包",
                    "Cache external portrait packs"),
                Loc(bucket,
                    "为支持的猎手、亡灵契约师立绘包提前加载更多卡图，整局占用额外内存。未安装匹配的立绘包时自动跳过。重启游戏后生效。",
                    "為支援的獵手、亡靈契約師立繪包提前載入更多卡圖，整局占用額外記憶體。未安裝相符的立繪包時自動略過。重新啟動遊戲後生效。",
                    "Loads more card art from supported Silent and Necrobinder packs. Uses extra memory until the run ends. Skips missing or unsupported packs. (Restart required)"));

            AddOption(entries, pfx, "EnablePreloadGcThrottle",
                Loc(bucket,
                    "合并重复的内存回收",
                    "合併重複的記憶體回收",
                    "Reduce repeated memory cleanup"),
                Loc(bucket,
                    "减少开局、读档和重开时连续清理内存的次数。保留一次完整回收，内存紧张时沿用游戏原有策略。重启游戏后生效。",
                    "減少開局、讀檔和重新開始時連續清理記憶體的次數。保留一次完整回收，記憶體不足時沿用遊戲原有策略。重新啟動遊戲後生效。",
                    "Combines redundant collections at run start, load and restart while keeping a full collection. Keeps normal cleanup under memory pressure. (Restart required)"));

            AddOption(entries, pfx, "EnableCrashDiagnostics",
                Loc(bucket, "崩溃诊断", "當機診斷", "Crash Diagnostics"),
                Loc(bucket,
                    "保存本地崩溃报告并捕获无响应窗口。开启状态保留到手动关闭。（立即生效，无需重启）",
                    "保存本機當機報告並擷取無回應視窗。開啟狀態保留到手動關閉。（立即生效，無需重啟）",
                    "Archives local crash reports and captures unresponsive windows. Stays enabled until turned off. (Takes effect immediately)"));

            AddOption(entries, pfx, "EnableBasicDiagnostics",
                Loc(bucket,
                    "启用故障排查日志",
                    "啟用故障排查日誌",
                    "Enable Troubleshooting Logs"),
                Loc(bucket,
                    "仅排查问题时开启。支持 ModStorage 时，诊断日志保存在本账号的模组数据目录 data/logs 下。重启游戏后生效。",
                    "僅排查問題時開啟。支援 ModStorage 時，診斷日誌會儲存在此帳號模組資料夾的 data/logs 下。重新啟動遊戲後生效。",
                    "Enable only for troubleshooting. On builds with ModStorage, find logs in this account’s mod data/logs folder. Restart required."));

            AddOption(entries, pfx, "EnableDetailedHitchTrace",
                Loc(bucket,
                    "记录卡顿详情",
                    "記錄卡頓詳情",
                    "Log Hitch Details"),
                Loc(bucket,
                    "需先开启故障排查日志；记录较长帧的耗时详情，排查卡顿时按需开启。（修改后需重启游戏生效）",
                    "需先開啟故障排查日誌；記錄較長影格的耗時詳情，排查卡頓時按需開啟。（修改後需重啟遊戲生效）",
                    "Requires troubleshooting logs. Records slow-frame timing details when diagnosing hitches. (Restart required)"));

            AddOption(entries, pfx, "EnableVanillaTelemetry",
                Loc(bucket,
                    "记录存档与资源加载耗时",
                    "記錄存檔與資源載入耗時",
                    "Log Save and Resource Load Timing"),
                Loc(bucket,
                    "需先开启故障排查日志；记录存档与资源加载耗时，仅用于排障。（修改后需重启游戏生效）",
                    "需先開啟故障排查日誌；記錄存檔與資源載入耗時，僅用於排障。（修改後需重啟遊戲生效）",
                    "Requires troubleshooting logs. Records save and resource loading times for diagnosis. (Restart required)"));

            AddOption(entries, pfx, "EnableCombatSolverTelemetry",
                Loc(bucket,
                    "记录 CombatSolver 相关信息",
                    "記錄 CombatSolver 相關資訊",
                    "Log CombatSolver Diagnostics"),
                Loc(bucket,
                    "需先开启故障排查日志；仅在使用 CombatSolver 并排查相关卡顿时开启。（修改后需重启游戏生效）",
                    "需先開啟故障排查日誌；僅在使用 CombatSolver 並排查相關卡頓時開啟。（修改後需重啟遊戲生效）",
                    "Requires troubleshooting logs. Enable only when diagnosing hitches involving CombatSolver. (Restart required)"));

            AddOption(entries, pfx, "EnableClrGcTelemetry",
                Loc(bucket,
                    "记录垃圾回收暂停",
                    "記錄垃圾回收暫停",
                    "Log Garbage Collection Pauses"),
                Loc(bucket,
                    "需先开启故障排查日志；记录 .NET 垃圾回收暂停，仅用于排查卡顿。（修改后需重启游戏生效）",
                    "需先開啟故障排查日誌；記錄 .NET 垃圾回收暫停，僅用於排查卡頓。（修改後需重啟遊戲生效）",
                    "Requires troubleshooting logs. Records .NET garbage collection pauses when diagnosing hitches. (Restart required)"));

            AddOption(entries, pfx, "EnableCombatPerfTelemetry",
                Loc(bucket,
                    "记录战斗帧率与卡面加载",
                    "記錄戰鬥幀率與卡面載入",
                    "Log Combat Frame Pacing and Card Art"),
                Loc(bucket,
                    "需先开启故障排查日志。记录每战首次出牌后的 1% low、0.1% low、连续慢帧和卡面加载情况。重启后生效。",
                    "需先開啟故障排查日誌。記錄每場戰鬥首次出牌後的 1% low、0.1% low、連續慢幀和卡面載入情況。重啟後生效。",
                    "Requires troubleshooting logs. Records 1% and 0.1% lows from the first card played in each combat, slow frame streaks and card art loading. Restart required."));

            return entries;
        }

        private static string Loc(string bucket, string zhs, string zht, string eng) {
            if (bucket == "zhs") return zhs;
            if (bucket == "zht") return zht;
            return eng;
        }

        private static void AddSection(Dictionary<string, string> entries, string prefix, string key, string title) {
            entries[prefix + StringHelper.Slugify(key) + ".title"] = title;
        }

        private static void AddOption(Dictionary<string, string> entries, string prefix, string propName, string title, string desc) {
            string slug = prefix + StringHelper.Slugify(propName);
            entries[slug + ".title"] = title;
            entries[slug + ".hover.title"] = title;
            entries[slug + ".hover.desc"] = desc;
        }
    }
}
