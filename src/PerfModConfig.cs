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

        [ConfigSection("General")]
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

        [ConfigSection("ModSpecific")]
        [ConfigHoverTip(true)]
        public static bool EnableSpirePokerOptimization { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableQuickRestartAdapter { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableAnimeWaifuSilentAdapter { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableNecrobinderPortraitsAdapter { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRegentFontLookup { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRegentFxDemandGate { get; set; }

        [ConfigSection("Experimental", CollapsedByDefault = true)]
        [ConfigHoverTip(true)]
        public static bool EnableSharedVisualPreload { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableSpineReadbackBypass { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnableRunExternalPortraitWarmup { get; set; }

        [ConfigHoverTip(true)]
        public static bool EnablePreloadGcThrottle { get; set; }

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
            EnableHarmonyModuleCache = true;
            EnableGodotStringNameAsciiFastPath = true;
            EnableSpineAutoPlayerAdapter = true;

            EnableSpirePokerOptimization = true;
            EnableQuickRestartAdapter = true;
            EnableAnimeWaifuSilentAdapter = true;
            EnableNecrobinderPortraitsAdapter = true;

            EnableSharedVisualPreload = false;
            EnableCombatHookCapacity = true;
            EnableRichTextSineFastPath = true;
            EnableSpineReadbackBypass = false;
            EnableRegentFontLookup = true;
            EnableRegentFxDemandGate = true;
            EnableRunExternalPortraitWarmup = false;
            EnablePreloadGcThrottle = false;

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

            EnableHarmonyModuleCache = true;
            EnableGodotStringNameAsciiFastPath = true;
            EnableSpineAutoPlayerAdapter = true;

            EnableSpirePokerOptimization = true;
            EnableQuickRestartAdapter = true;
            EnableAnimeWaifuSilentAdapter = true;
            EnableNecrobinderPortraitsAdapter = true;

            EnableSharedVisualPreload = false;
            EnableCombatHookCapacity = true;
            EnableRichTextSineFastPath = true;
            EnableSpineReadbackBypass = false;
            EnableRegentFontLookup = true;
            EnableRegentFxDemandGate = true;
            EnableRunExternalPortraitWarmup = false;
            EnablePreloadGcThrottle = false;

            EnableBasicDiagnostics = false;
            EnableDetailedHitchTrace = false;
            EnableVanillaTelemetry = false;
            EnableCombatSolverTelemetry = false;
            EnableClrGcTelemetry = false;
            EnableCombatPerfTelemetry = false;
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
            return note.StartsWith("BackupFailed:", StringComparison.Ordinal) ||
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

                string legNote;
                if (MigrateLegacyUserConfigFile(cfgPath, nonOverwritingBackupCreator, out legNote)) {
                    if (infoLog != null) {
                        try { infoLog("[Sts2PerfCompatFix] Migrated legacy BaseLib config: " + legNote); } catch {}
                    }
                } else if (!string.IsNullOrEmpty(legNote) &&
                           (legNote.IndexOf("Corrupt", StringComparison.Ordinal) >= 0 ||
                            legNote.IndexOf("Failed", StringComparison.Ordinal) >= 0 ||
                            legNote.IndexOf("ReadError", StringComparison.Ordinal) >= 0)) {
                    if (warnLog != null) {
                        try { warnLog("[Sts2PerfCompatFix] Legacy BaseLib config migration note: " + legNote); } catch {}
                    }
                }

                if (IsFatalMigrationFailure(legNote)) {
                    migrationNote = legNote;
                    if (warnLog != null) {
                        try {
                            warnLog("[Sts2PerfCompatFix] Skipping BaseLib config registration/auto-save for this launch to preserve original config untouched (" + migrationNote + ").");
                        } catch {}
                    }
                    TryApplyReadOnlyConfigFallback(cfgPath, subPrefsPath);
                    CompatConfig.SetPreservedUserSubOptIns(_preservedSilOptIn, _preservedCardPileOptIn, _preservedCombatModSubsOptIn);
                    SyncToCompatConfig("ReadOnlyFallback(MigrationFailed)");
                    return false;
                }

                if (MigrateBeta5UserConfigFile(cfgPath, subPrefsPath, nonOverwritingBackupCreator, out migrationNote)) {
                    if (infoLog != null) {
                        try { infoLog("[Sts2PerfCompatFix] Migrated beta.5 BaseLib config: " + migrationNote); } catch {}
                    }
                } else if (!string.IsNullOrEmpty(migrationNote) &&
                           (migrationNote.IndexOf("Corrupt", StringComparison.Ordinal) >= 0 ||
                            migrationNote.IndexOf("Failed", StringComparison.Ordinal) >= 0 ||
                            migrationNote.IndexOf("ReadError", StringComparison.Ordinal) >= 0)) {
                    if (warnLog != null) {
                        try { warnLog("[Sts2PerfCompatFix] Beta.5 BaseLib config migration note: " + migrationNote); } catch {}
                    }
                }

                if (IsFatalMigrationFailure(migrationNote)) {
                    if (warnLog != null) {
                        try {
                            warnLog("[Sts2PerfCompatFix] Skipping BaseLib config registration/auto-save for this launch to preserve original config untouched (" + migrationNote + ").");
                        } catch {}
                    }
                    TryApplyReadOnlyConfigFallback(cfgPath, subPrefsPath);
                    CompatConfig.SetPreservedUserSubOptIns(_preservedSilOptIn, _preservedCardPileOptIn, _preservedCombatModSubsOptIn);
                    SyncToCompatConfig("ReadOnlyFallback(MigrationFailed)");
                    return false;
                }

                bool? silOpt;
                bool? cardOpt;
                bool? subsOpt;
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
                if (TryReadBoolKey(dict, "EnableAnimeWaifuSilentAdapter", out b)) EnableAnimeWaifuSilentAdapter = b;
                if (TryReadBoolKey(dict, "EnableNecrobinderPortraitsAdapter", out b)) EnableNecrobinderPortraitsAdapter = b;
                if (TryReadBoolKey(dict, "EnableRegentFontLookup", out b)) EnableRegentFontLookup = b;
                if (TryReadBoolKey(dict, "EnableRegentFxDemandGate", out b)) EnableRegentFxDemandGate = b;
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

        internal static bool MigrateBeta5UserConfigFile(string cfgPath, string subPrefsPath, out string note) {
            return MigrateBeta5UserConfigFile(cfgPath, subPrefsPath, null, out note);
        }

        internal static bool MigrateBeta5UserConfigFile(
            string cfgPath,
            string subPrefsPath,
            Func<string, string, bool> nonOverwritingBackupCreator,
            out string note
        ) {
            note = "NoAction";
            if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath)) {
                note = "MissingFile";
                return false;
            }
            if (string.IsNullOrEmpty(subPrefsPath)) {
                subPrefsPath = GetBeta5SubPrefsPath(cfgPath);
            }

            byte[] rawBytes;
            string rawText;
            try {
                rawBytes = File.ReadAllBytes(cfgPath);
                rawText = DecodeUtf8StripBom(rawBytes);
            } catch (Exception ex) {
                note = "ReadError:" + ex.GetType().Name;
                return false;
            }

            if (string.IsNullOrWhiteSpace(rawText)) {
                note = "EmptyFile";
                return false;
            }

            string bakPath = cfgPath + ".pre-beta5.bak";
            Dictionary<string, string> dict;
            try {
                dict = JsonSerializer.Deserialize<Dictionary<string, string>>(rawText);
            } catch (Exception ex) {
                string corruptBakErr;
                if (!TryCreateNonOverwritingBackup(cfgPath, bakPath, rawBytes.Length, nonOverwritingBackupCreator, out corruptBakErr)) {
                    note = "BackupFailed:" + (corruptBakErr ?? "Unknown");
                    return false;
                }
                note = "CorruptJson:" + ex.GetType().Name;
                return false;
            }

            if (dict == null) {
                string nullBakErr;
                if (!TryCreateNonOverwritingBackup(cfgPath, bakPath, rawBytes.Length, nonOverwritingBackupCreator, out nullBakErr)) {
                    note = "BackupFailed:" + (nullBakErr ?? "Unknown");
                    return false;
                }
                note = "CorruptNullDict";
                return false;
            }

            List<string> keysToRemove = new List<string>();
            for (int i = 0; i < Beta5GraduatedRetiredKeys.Length; i++) {
                string foundKey;
                string foundVal;
                if (TryFindKeyIgnoreCase(dict, Beta5GraduatedRetiredKeys[i], out foundKey, out foundVal) && foundKey != null) {
                    keysToRemove.Add(foundKey);
                }
            }

            List<string> deferredOptIns = new List<string>();
            for (int i = 0; i < Beta5DeferredRetiredKeys.Length; i++) {
                string canonical = Beta5DeferredRetiredKeys[i];
                string foundKey;
                string foundVal;
                if (TryFindKeyIgnoreCase(dict, canonical, out foundKey, out foundVal) && foundKey != null) {
                    keysToRemove.Add(foundKey);
                    bool parsedBool;
                    if (CompatConfig.TryParseBool(foundVal, out parsedBool) && parsedBool) {
                        deferredOptIns.Add(canonical);
                    }
                }
            }

            if (keysToRemove.Count == 0) {
                note = "NoRetiredKeys";
                return false;
            }

            // 1. Create a non-overwriting .pre-beta5.bak before mutating user config or sidecar.
            // If backup creation fails, abort cleanly leaving the user config untouched.
            string backupError;
            if (!TryCreateNonOverwritingBackup(cfgPath, bakPath, rawBytes.Length, nonOverwritingBackupCreator, out backupError)) {
                note = "BackupFailed:" + (backupError ?? "Unknown");
                return false;
            }

            // 2. Preserve explicit True opt-ins for deferred sub-items in a separate sidecar so
            // BaseLib cannot re-inject or reset them, without touching master toggles or local cfg overrides.
            if (deferredOptIns.Count > 0 && !string.IsNullOrEmpty(subPrefsPath)) {
                try {
                    Dictionary<string, string> subPrefs = null;
                    if (File.Exists(subPrefsPath)) {
                        try {
                            string existingSubRaw = DecodeUtf8StripBom(File.ReadAllBytes(subPrefsPath));
                            if (!string.IsNullOrWhiteSpace(existingSubRaw)) {
                                subPrefs = JsonSerializer.Deserialize<Dictionary<string, string>>(existingSubRaw);
                            }
                        } catch {
                            subPrefs = null;
                        }
                    }
                    if (subPrefs == null) {
                        subPrefs = new Dictionary<string, string>(StringComparer.Ordinal);
                    }
                    for (int i = 0; i < deferredOptIns.Count; i++) {
                        subPrefs[deferredOptIns[i]] = "True";
                    }
                    string subJson = JsonSerializer.Serialize(subPrefs, JsonWriteOptions);
                    string subTmp = subPrefsPath + ".tmp";
                    File.WriteAllText(subTmp, subJson, Utf8NoBom);
                    File.Move(subTmp, subPrefsPath, true);
                } catch (Exception ex) {
                    note = "SubPrefsWriteFailed:" + ex.GetType().Name;
                    return false;
                }
            }

            // 3. Strip only retired beta.4 UI keys while keeping all existing master flags intact.
            for (int i = 0; i < keysToRemove.Count; i++) {
                dict.Remove(keysToRemove[i]);
            }

            try {
                string updatedJson = JsonSerializer.Serialize(dict, JsonWriteOptions);
                string tmpPath = cfgPath + ".beta5.tmp";
                File.WriteAllText(tmpPath, updatedJson, Utf8NoBom);
                File.Move(tmpPath, cfgPath, true);
            } catch (Exception ex) {
                note = "ConfigWriteFailed:" + ex.GetType().Name;
                return false;
            }

            note = "Beta5Migrated(Removed=" + keysToRemove.Count + ",PreservedOptIn=" + deferredOptIns.Count + ")";
            return true;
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
                string raw = DecodeUtf8StripBom(File.ReadAllBytes(subPrefsPath));
                if (string.IsNullOrWhiteSpace(raw)) return;
                Dictionary<string, string> dict = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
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

        /// <summary>
        /// Migrates legacy split SpirePoker config keys (EnableSpirePokerFxWarmup / EnableSpirePokerAdapter)
        /// into EnableSpirePokerOptimization before BaseLib constructs and auto-resaves ModConfig.
        /// </summary>
        internal static bool MigrateLegacyUserConfigFile(string cfgPath, out string note) {
            return MigrateLegacyUserConfigFile(cfgPath, null, out note);
        }

        internal static bool MigrateLegacyUserConfigFile(
            string cfgPath,
            Func<string, string, bool> nonOverwritingBackupCreator,
            out string note
        ) {
            note = "NoAction";
            if (string.IsNullOrEmpty(cfgPath) || !File.Exists(cfgPath)) {
                note = "MissingFile";
                return false;
            }

            byte[] rawBytes;
            string raw;
            try {
                rawBytes = File.ReadAllBytes(cfgPath);
                raw = DecodeUtf8StripBom(rawBytes);
            } catch (Exception ex) {
                note = "ReadError:" + ex.GetType().Name;
                return false;
            }

            if (string.IsNullOrWhiteSpace(raw)) {
                note = "EmptyFile";
                return false;
            }

            string bakPath = cfgPath + ".bak";
            Dictionary<string, string> dict;
            try {
                dict = JsonSerializer.Deserialize<Dictionary<string, string>>(raw);
            } catch (Exception ex) {
                string corruptBakErr;
                if (!TryCreateNonOverwritingBackup(cfgPath, bakPath, rawBytes.Length, nonOverwritingBackupCreator, out corruptBakErr)) {
                    note = "BackupFailed:" + (corruptBakErr ?? "Unknown");
                    return false;
                }
                note = "CorruptJson:" + ex.GetType().Name;
                return false;
            }

            if (dict == null) {
                string nullBakErr;
                if (!TryCreateNonOverwritingBackup(cfgPath, bakPath, rawBytes.Length, nonOverwritingBackupCreator, out nullBakErr)) {
                    note = "BackupFailed:" + (nullBakErr ?? "Unknown");
                    return false;
                }
                note = "CorruptNullDict";
                return false;
            }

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

            string backupError;
            if (!TryCreateNonOverwritingBackup(cfgPath, bakPath, rawBytes.Length, nonOverwritingBackupCreator, out backupError)) {
                note = "BackupFailed:" + (backupError ?? "Unknown");
                return false;
            }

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

            try {
                string updatedJson = JsonSerializer.Serialize(dict, JsonWriteOptions);
                string tmpPath = cfgPath + ".tmp";
                File.WriteAllText(tmpPath, updatedJson, Utf8NoBom);
                File.Move(tmpPath, cfgPath, true);
            } catch (Exception ex) {
                note = "ConfigWriteFailed:" + ex.GetType().Name;
                return false;
            }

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
            CompatConfig.ApplyBeta5UiValues(
                sourceTag,
                EnableHarmonyModuleCache,
                EnableGodotStringNameAsciiFastPath,
                EnableSpineAutoPlayerAdapter,
                EnableCombatHookCapacity,
                EnableRichTextSineFastPath,
                EnableSpirePokerOptimization,
                EnableQuickRestartAdapter,
                EnableAnimeWaifuSilentAdapter,
                EnableNecrobinderPortraitsAdapter,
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
                EnableCombatPerfTelemetry
            );
        }

        public override void SetupConfigUI(Control optionContainer) {
            InjectLocalizedStringsSafe(true);
            base.SetupConfigUI(optionContainer);
            var status = new Label { Name = "Sts2CrashDiagnosticsStatus" };
            string language = ResolveLanguageBucket(LocManager.Instance == null ? null : LocManager.Instance.Language);
            Action update = delegate {
                if (!GodotObject.IsInstanceValid(status) || !status.IsInsideTree() || status.IsQueuedForDeletion()) return;
                status.Text = CrashStatusText(language, CrashDiagnostics.Status);
            };
            Callable deferredUpdate = Callable.From(update);
            Action changed = delegate {
                if (System.Threading.Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) update();
                else deferredUpdate.CallDeferred();
            };
            status.TreeExiting += delegate { CrashDiagnostics.StateChanged -= changed; };
            optionContainer.AddChild(status);
            optionContainer.MoveChild(status, 0);
            CrashDiagnostics.StateChanged += changed;
            update();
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
                        Dictionary<string, string> entries = BuildLocalizedEntries(prefix, lang);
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

        internal static Dictionary<string, string> BuildLocalizedEntries(string prefix, string lang) {
            string pfx = prefix ?? string.Empty;
            string bucket = ResolveLanguageBucket(lang);
            Dictionary<string, string> entries = new Dictionary<string, string>(80);

            string trimmed = pfx.TrimEnd('-', '_', '.');
            if (!string.IsNullOrEmpty(trimmed)) {
                entries[trimmed + ".mod_title"] = Loc(bucket, "综合模组优化", "綜合模組優化", "STS2 Perf & Compat Fix");
            }

            AddSection(entries, pfx, "General", Loc(bucket,
                "通用底层优化（默认开启）",
                "通用底層優化（預設開啟）",
                "General Optimizations (Default ON)"));

            AddSection(entries, pfx, "ModSpecific", Loc(bucket,
                "指定 Mod 专项优化（默认开启，无对应 Mod 自动跳过）",
                "指定 Mod 專項優化（預設開啟，無對應 Mod 自動略過）",
                "Mod-Specific Optimizations (Default ON, Auto-Skipped If Missing)"));

            AddSection(entries, pfx, "Experimental", Loc(bucket,
                "实验性优化（默认关闭，按需试用）",
                "實驗性優化（預設關閉，按需試用）",
                "Experimental Optimizations (Default OFF)"));

            AddSection(entries, pfx, "Diagnostics", Loc(bucket,
                "故障排查与日志（默认关闭，无特殊情况不建议开启）",
                "故障排查與日誌（預設關閉，無特殊情況不建議開啟）",
                "Troubleshooting and Logs (Default OFF, Only When Needed)"));

            AddOption(entries, pfx, "EnableHarmonyModuleCache",
                Loc(bucket,
                    "缓存Mod归属",
                    "快取 Mod 歸屬",
                    "Cache Mod Ownership"),
                Loc(bucket,
                    "缓存已加载模组的位置信息，减少运行期间重复查找代码归属的开销。（修改后需重启游戏生效）",
                    "快取已載入模組的位置資訊，減少執行期間重複查找程式碼歸屬的開銷。（修改後需重啟遊戲生效）",
                    "Caches loaded module locations to reduce repeated code ownership lookups. (Restart required)"));

            AddOption(entries, pfx, "EnableGodotStringNameAsciiFastPath",
                Loc(bucket,
                    "优化节点名转换分配逻辑",
                    "最佳化節點名稱轉換配置邏輯",
                    "Optimize Node Name Conversion Allocations"),
                Loc(bucket,
                    "优化短英文节点名的字符串转换，减少部分临时对象分配；中文等非 ASCII 名称自动走原版逻辑。（修改后需重启游戏生效）",
                    "最佳化短英文節點名稱的字串轉換，減少部分暫存物件配置；中文等非 ASCII 名稱自動使用原版邏輯。（修改後需重啟遊戲生效）",
                    "Reduces temporary allocations when converting short ASCII node names; non-ASCII names use the original conversion. (Restart required)"));

            AddOption(entries, pfx, "EnableSpineAutoPlayerAdapter",
                Loc(bucket,
                    "角色 Spine 多动画待机兜底兼容",
                    "角色 Spine 多動畫待機備援相容",
                    "Spine Multi-Animation Idle Fallback"),
                Loc(bucket,
                    "当原版或模组使用默认 Spine 播放组件且骨骼包含多套动画时，优先回退到待机动画，减少缺省动作报错。（修改后需重启游戏生效）",
                    "當原版或模組使用預設 Spine 播放元件且骨骼包含多套動畫時，優先回退至待機動畫，減少缺省動作報錯。（修改後需重啟遊戲生效）",
                    "Prefers an idle fallback for multi-animation skeletons using the default Spine player, reducing missing-animation errors. (Restart required)"));

            AddOption(entries, pfx, "EnableSpirePokerOptimization",
                Loc(bucket,
                    "星之符文（SpirePoker）卡顿优化",
                    "星之符文（SpirePoker）卡頓優化",
                    "SpirePoker Performance Optimization"),
                Loc(bucket,
                    "整合特效与 v3 卡框资源预热、界面扫描节流、高频 UI 固定名称缓存、轮廓遮罩快路径与 SpirePoker.log 独立后台异步写盘（队列满、单条过大、写盘异常、退出排空超时或进程硬崩时可能丢失末尾日志，不影响游戏存档）；各子项可通过模组目录本地配置（优先）或 STS2_* 环境变量单独关闭。未安装 SpirePoker 时自动跳过。（修改后需重启游戏生效）",
                    "整合特效與 v3 卡框資源預熱、介面掃描節流、高頻 UI 固定名稱快取、輪廓遮罩快路徑與 SpirePoker.log 獨立背景非同步寫入（佇列滿、單筆過大、寫入異常、結束排空逾時或處理程序當機時可能遺失末尾日誌，不影響遊戲存檔）；各子項可透過模組目錄本機設定（優先）或 STS2_* 環境變數單獨關閉。未安裝 SpirePoker 時自動略過。（修改後需重啟遊戲生效）",
                    "Combines VFX and v3 card-frame pre-warming, UI scan throttling, fixed literal caching, silhouette mask fast-path, and background async writing for SpirePoker.log (entries may be dropped on queue full, oversized lines, I/O fault, drain timeout, or hard crash; saves unaffected). Individual sub-items obey local mod-dir config (higher priority) or STS2_* env overrides. Skipped if SpirePoker is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableQuickRestartAdapter",
                Loc(bucket,
                    "快速重开（QuickRestart）性能优化",
                    "快速重開（QuickRestart）效能優化",
                    "QuickRestart Performance Optimization"),
                Loc(bucket,
                    "缓存按键期间的存档检测结果，减少重复轮询开销；未安装 QuickRestart 时自动跳过。（修改后需重启游戏生效）",
                    "快取按鍵期間的存檔檢測結果，減少重複輪詢開銷；未安裝 QuickRestart 時自動略過。（修改後需重啟遊戲生效）",
                    "Caches save checks while holding the restart key to reduce repeated polling. Skipped if QuickRestart is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableAnimeWaifuSilentAdapter",
                Loc(bucket,
                    "AnimeWaifuSilent 立绘报错修复",
                    "AnimeWaifuSilent 立繪報錯修復",
                    "AnimeWaifuSilent Portrait Error Guard"),
                Loc(bucket,
                    "防护失效卡牌与缺失 UI 节点，减少空引用报错；未安装 AnimeWaifuSilent 时自动跳过。（修改后需重启游戏生效）",
                    "防護失效卡牌與缺失 UI 節點，減少空參考報錯；未安裝 AnimeWaifuSilent 時自動略過。（修改後需重啟遊戲生效）",
                    "Guards invalid cards and missing UI nodes to reduce null-reference errors. Skipped if AnimeWaifuSilent is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableNecrobinderPortraitsAdapter",
                Loc(bucket,
                    "NecrobinderFemPortraits 立绘报错修复",
                    "NecrobinderFemPortraits 立繪報錯修復",
                    "NecrobinderFemPortraits Portrait Error Guard"),
                Loc(bucket,
                    "检查失效 UI 节点并清理旧映射，减少切图报错；未安装对应模组时自动跳过。（修改后需重启游戏生效）",
                    "檢查失效 UI 節點並清理舊映射，減少切圖報錯；未安裝對應模組時自動略過。（修改後需重啟遊戲生效）",
                    "Checks invalid UI nodes and removes stale mappings to reduce portrait-switch errors. Skipped if the mod is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableSharedVisualPreload",
                Loc(bucket,
                    "公共战斗卡面异步预读",
                    "公共戰鬥卡面非同步預讀",
                    "Shared Combat Card Art Preload"),
                Loc(bucket,
                    "提前加载通过公共接口提供的战斗卡面，尝试减少首次显示的等待；可能增加资源缓存占用，不包含人物皮肤、骨架动画或自定义特效。（修改后需重启游戏生效）",
                    "提前載入透過公共介面提供的戰鬥卡面，嘗試減少首次顯示的等待；可能增加資源快取占用，不包含人物造型、骨架動畫或自訂特效。（修改後需重啟遊戲生效）",
                    "Preloads combat card art exposed through shared APIs to reduce first-display waits. May use more cache memory; excludes character skins, skeleton animations and custom VFX. (Restart required)"));

            AddOption(entries, pfx, "EnableCombatHookCapacity",
                Loc(bucket,
                    "战斗与输入分配优化",
                    "戰鬥與輸入配置最佳化",
                    "Combat & Input Allocation Optimizations"),
                Loc(bucket,
                    "统筹战斗事件监听器容量、战斗玩家快照、手柄输入缓存、卡牌所在牌堆快路径与模组钩子订阅者快路径；各子项可通过模组目录本地配置（优先）或 STS2_* 环境变量单独关闭。（修改后需重启游戏生效）",
                    "統籌戰鬥事件監聽器容量、戰鬥玩家快照、控制器輸入快取、卡牌所在牌堆快路徑與模組掛鉤訂閱者快路徑；各子項可透過模組目錄本機設定（優先）或 STS2_* 環境變數單獨關閉。（修改后需重啟遊戲生效）",
                    "Consolidates combat listener capacity, combat player snapshot building, controller input polling cache, card-pile fast-path, and mod-subscriber fast-path. Individual sub-items obey local mod-dir config (higher priority) or STS2_* env overrides. (Restart required)"));

            AddOption(entries, pfx, "EnableRegentFontLookup",
                Loc(bucket,
                    "储君卡面重制（RegentCardsAnimeRework）卡顿优化",
                    "儲君卡面重製（RegentCardsAnimeRework）卡頓優化",
                    "RegentCardsAnimeRework Performance Optimization"),
                Loc(bucket,
                    "收窄储君卡面模组在未登记/未配置卡牌上的字体、高亮、卡图/动画、文案与小卡配色重算并优化字体查找，保留登记卡效果与池化复用；未安装对应模组时自动跳过。（修改后需重启游戏生效）",
                    "收窄儲君卡面模組在未登記/未設定卡牌上的字型、高亮、卡圖/動畫、文案與小卡配色重算並最佳化字型查找，保留登記卡效果與池化重用；未安裝對應模組時自動略過。（修改後需重啟遊戲生效）",
                    "Scopes RegentCardsAnimeRework font, highlight, portrait/animation, text, and tiny-card callbacks to active entries and optimizes font-control lookup while preserving registered visuals and pooling; skipped if not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableRegentFxDemandGate",
                Loc(bucket,
                    "万象辉星（RegentFX）按需特效优化",
                    "萬象輝星（RegentFX）按需特效優化",
                    "RegentFX On-Demand VFX Optimization"),
                Loc(bucket,
                    "单人战斗中仅在牌堆出现「万象辉星」时才创建对应特效控制器，减少无关战斗的卡顿与资源初始化；未安装 RegentFX 时自动跳过。（修改后需重启游戏生效）",
                    "單人戰鬥中僅在牌堆出現「萬象輝星」時才建立對應特效控制器，減少無關戰鬥的卡頓與資源初始化；未安裝 RegentFX 時自動略過。（修改後需重啟遊戲生效）",
                    "Defers creating RegentFX's Supermassive VFX controller in singleplayer until Supermassive is present in combat piles, reducing unrelated combat hitches. Skipped if RegentFX is not installed. (Restart required)"));

            AddOption(entries, pfx, "EnableRichTextSineFastPath",
                Loc(bucket,
                    "波浪文字（RichTextSine）渲染优化",
                    "波浪文字（RichTextSine）渲染優化",
                    "RichTextSine Wave Text Optimization"),
                Loc(bucket,
                    "减少波浪文字效果逐字渲染时的临时对象分配，保留完整颜色、显隐与波浪动画。（修改后需重启游戏生效）",
                    "減少波浪文字效果逐字渲染時的暫存物件配置，保留完整顏色、顯隱與波浪動畫。（修改後需重啟遊戲生效）",
                    "Reduces per-glyph temporary allocations in RichTextSine wave text effects while preserving wave motion, color, and visibility. (Restart required)"));

            AddOption(entries, pfx, "EnableSpineReadbackBypass",
                Loc(bucket,
                    "Spine 渲染去回读优化（实验性）",
                    "Spine 渲染去回讀最佳化（實驗性）",
                    "Spine Mesh Readback Bypass (Experimental)"),
                Loc(bucket,
                    "跳过原版 Spine 角色网格更新时的多余 GPU 同步回读，缓解多骨骼战斗掉帧；仅在当前构建已验证的 Windows x64 游戏 EXE 与原版 Spine 组合上启用，校验不匹配时自动跳过，开启后会增加约 0.6 秒启动校验时间。（修改后需重启游戏生效）",
                    "略過原版 Spine 角色網格更新時的多餘 GPU 同步回讀，緩解多骨骼戰鬥掉幀；僅在目前建置已驗證的 Windows x64 遊戲 EXE 與原版 Spine 組合上啟用，校驗不符時自動略過，開啟後會增加約 0.6 秒啟動校驗時間。（修改後需重啟遊戲生效）",
                    "Bypasses redundant GPU readback during Spine mesh updates to reduce combat frame spikes. Enabled only on the verified Windows x64 game EXE and official Spine build for this release (auto-skipped if mismatched); adds ~0.6s startup integrity check. (Restart required)"));

            AddOption(entries, pfx, "EnableRunExternalPortraitWarmup",
                Loc(bucket,
                    "本局外置立绘包后台预热（实验性）",
                    "本局外置立繪包背景預熱（實驗性）",
                    "Run External Portrait Pack Warmup (Experimental)"),
                Loc(bucket,
                    "开局后在后台分帧预热当前局已核验模组（Silent / Necrobinder 立绘包）的卡池外置立绘并整局持有，减少战后选牌、商店与衍生新卡的首次解码卡顿；存在未知立绘重定向补丁时自动跳过。（修改后需重启游戏生效）",
                    "開局後在背景分影格預熱當前局已核驗模組（Silent / Necrobinder 立繪包）的卡池外置立繪並整局持有，減少戰後選牌、商店與衍生新卡的首次解碼卡頓；存在未知立繪重新導向補丁時自動略過。（修改後需重啟遊戲生效）",
                    "Background-warms verified external card portrait packs (Silent / Necrobinder) across the run pool and holds references until returning to main menu, reducing reward/shop/generated card hitches; skipped if unknown portrait patches exist. (Restart required)"));

            AddOption(entries, pfx, "EnablePreloadGcThrottle",
                Loc(bucket,
                    "开局与重开冗余 GC 去重（实验性）",
                    "開局與重開冗餘 GC 去重（實驗性）",
                    "Run Launch Preload GC Deduplication (Experimental)"),
                Loc(bucket,
                    "在开局、读档或重开短流程内合并预加载阶段连续触发的重复强制 GC.Collect，保留至少一次完整回收；普通房间与常规进战完全保留原版回收行为。（修改后需重启游戏生效）",
                    "在開局、讀檔或重開短流程內合併預載入階段連續觸發的重複強制 GC.Collect，保留至少一次完整回收；普通房間與常規進戰完全保留原版回收行為。（修改后需重啟遊戲生效）",
                    "Deduplicates repeated forced GC.Collect calls within the run launch/load/restart preload sequence while guaranteeing at least one full collection; normal rooms and regular combat entries keep vanilla collection. (Restart required)"));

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
                    "仅在排查问题时开启；会生成本模组诊断日志，普通游玩建议关闭。（修改后需重启游戏生效）",
                    "僅在排查問題時開啟；會產生本模組診斷日誌，一般遊玩建議關閉。（修改後需重啟遊戲生效）",
                    "Generates this mod's diagnostic logs for troubleshooting. Keep disabled for normal play. (Restart required)"));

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
                    "记录战斗卡面加载情况",
                    "記錄戰鬥卡面載入情況",
                    "Log Combat Card Art Loading"),
                Loc(bucket,
                    "需先开启故障排查日志；统计战斗卡面加载与预读情况，仅用于排障。（修改后需重启游戏生效）",
                    "需先開啟故障排查日誌；統計戰鬥卡面載入與預讀情況，僅用於排障。（修改後需重啟遊戲生效）",
                    "Requires troubleshooting logs. Records combat card art loading and preload activity for diagnosis. (Restart required)"));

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
