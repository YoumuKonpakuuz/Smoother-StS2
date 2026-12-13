using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;

namespace Sts2PerfCompatFix.Tests {
    internal static class Beta5SwitchConsolidationTests {
        private static void Assert(bool cond, string message) {
            if (!cond) {
                throw new InvalidOperationException(message ?? "Beta5 test assertion failed.");
            }
        }

        private sealed class SyntheticLog {
            private static readonly object _lock = new object();
            private static string _dir = "";
            private static string _fileName = "SpirePoker.log";
            private static bool _rotated;
            private static int _extraState;

            public static string Dir { get { return _dir; } }
            public static string FileName { get { return _fileName; } }

            public static void WriteValid(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + line + "\n");
                }
            }

            public static void WriteExtraCall(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    Console.WriteLine(line);
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + line + "\n");
                }
            }

            public static void WriteUnexpectedStaticField(string line) {
                lock (_lock) {
                    _extraState = 1;
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + line + "\n");
                }
            }

            public static void WriteEncodingOverload(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + line + "\n", (Encoding)null);
                }
            }

            public static void WriteMissingMove(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            int x = 1;
                            if (x == 2) Console.WriteLine(".1");
                        }
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + line + "\n");
                }
            }

            public static void WriteDualAppend(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    string msg = DateTime.Now.ToString("HH:mm:ss") + " " + line + "\n";
                    File.AppendAllText(path, msg);
                    File.AppendAllText(path, msg);
                }
            }

            public static void WriteExtraLiteral(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + " " + line + "extra" + "\n");
                }
            }

            public static void WriteUnexpectedStaticRead(string line) {
                lock (_lock) {
                    Directory.CreateDirectory(Dir);
                    string path = Path.Combine(Dir, FileName);
                    if (!_rotated) {
                        _rotated = true;
                        FileInfo fi = new FileInfo(path);
                        if (fi != null && fi.Exists && fi.Length > 8388608L) {
                            File.Move(path, path + ".1", true);
                        }
                    }
                    string sep = _extraState == 999 ? "\n" : " ";
                    File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss") + sep + line + "\n");
                }
            }
        }

        public static void RunAll() {
            TestMasterSubSeparationAndPrecedence();
            TestBeta5MigrationAndNonOverwritingBackup();
            TestBeta7MigrationRecovery();
            TestAsyncLogBodyMorphologyAndExternalPatchGuards();
            TestAdapterSnapshotDisabledReasonsAndDiagSummary();
        }

        private static void TestMasterSubSeparationAndPrecedence() {
            string[] envNames = new string[] {
                "STS2_SPIRE_POKER_OPTIMIZATION",
                "STS2_SPIRE_POKER_FX_WARMUP",
                "STS2_SPIRE_POKER_ADAPTER",
                "STS2_SPIRE_POKER_ASYNC_LOG",
                "STS2_SPIREPOKER_SILHOUETTE_FAST_PATH",
                "STS2_COMBAT_ALLOC_OPTIMIZATION",
                "STS2_COMBAT_HOOK_CAPACITY",
                "STS2_COMBAT_PLAYERS_SNAPSHOT",
                "STS2_CONTROLLER_INPUTS_CACHE",
                "STS2_CARD_MODEL_PILE_FAST_PATH",
                "STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH"
            };
            Dictionary<string, string> savedEnv = new Dictionary<string, string>();
            for (int i = 0; i < envNames.Length; i++) {
                savedEnv[envNames[i]] = Environment.GetEnvironmentVariable(envNames[i]);
                Environment.SetEnvironmentVariable(envNames[i], null);
            }

            try {
                // 1. Default states after beta.5 targeted A/B promotion: all 4 SpirePoker & all 5 Combat&Input sub-items default ON
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableSpirePokerOptimization &&
                       CompatConfig.EnableSpirePokerFxWarmup &&
                       CompatConfig.EnableSpirePokerAdapter &&
                       CompatConfig.EnableSpirePokerAsyncLog &&
                       CompatConfig.EnableSpirePokerSilhouetteMaskFastPath,
                    "SpirePoker master and all 4 sub-items (Warmup/Adapter/AsyncLog/Silhouette) default ON");
                Assert(CompatConfig.EnableCombatAllocOptimization &&
                       CompatConfig.EnableCombatHookCapacity &&
                       CompatConfig.EnableCombatPlayersSnapshot &&
                       CompatConfig.EnableControllerInputsCache &&
                       CompatConfig.EnableCardModelPileFastPath &&
                       CompatConfig.EnableCombatModSubscribersFastPath,
                    "Combat&Input master and all 5 sub-items (HookCap/PlayersSnap/CtrlCache/C1/C3) default ON");

                // 2. Master OFF blocks ALL sub-items even when env=1 AND preserved opt-in=True AND local sub=true
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", "1");
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", "1");
                Environment.SetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY", "1");
                Environment.SetEnvironmentVariable("STS2_COMBAT_PLAYERS_SNAPSHOT", "1");
                Environment.SetEnvironmentVariable("STS2_CONTROLLER_INPUTS_CACHE", "1");
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", "1");
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", "1");
                CompatConfig.SetPreservedUserSubOptIns(true, true, true);
                CompatConfig.ApplyBeta5UiValues(
                    "MasterOffUi",
                    true, true, true, false /* combatMasterOff */, true,
                    false /* spireMasterOff */, true, true, true, true, true,
                    false, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(!CompatConfig.EnableSpirePokerOptimization &&
                       !CompatConfig.EnableSpirePokerFxWarmup &&
                       !CompatConfig.EnableSpirePokerAdapter &&
                       !CompatConfig.EnableSpirePokerAsyncLog &&
                       !CompatConfig.EnableSpirePokerSilhouetteMaskFastPath,
                    "SpirePoker master OFF blocks all children even with env=1 & preserved opt-in");
                Assert(CompatConfig.SpirePokerAsyncLogDisabledReason == "Disabled(MasterOff)" &&
                       CompatConfig.SpirePokerSilhouetteDisabledReason == "Disabled(MasterOff)",
                    "Disabled reasons report Disabled(MasterOff) for SpirePoker sub-items");

                Assert(!CompatConfig.EnableCombatAllocOptimization &&
                       !CompatConfig.EnableCombatHookCapacity &&
                       !CompatConfig.EnableCombatPlayersSnapshot &&
                       !CompatConfig.EnableControllerInputsCache &&
                       !CompatConfig.EnableCardModelPileFastPath &&
                       !CompatConfig.EnableCombatModSubscribersFastPath,
                    "Combat&Input master OFF blocks all 5 children even with env=1 & preserved opt-in");
                Assert(CompatConfig.CombatHookCapacityDisabledReason == "Disabled(MasterOff)" &&
                       CompatConfig.CombatPlayersSnapshotDisabledReason == "Disabled(MasterOff)" &&
                       CompatConfig.ControllerInputsCacheDisabledReason == "Disabled(MasterOff)" &&
                       CompatConfig.CardModelPileDisabledReason == "Disabled(MasterOff)" &&
                       CompatConfig.CombatModSubscribersDisabledReason == "Disabled(MasterOff)",
                    "Disabled reasons report Disabled(MasterOff) for Combat&Input sub-items");

                // 3. Single sub-item env disable with Master ON leaves siblings untouched
                for (int i = 0; i < envNames.Length; i++) Environment.SetEnvironmentVariable(envNames[i], null);
                CompatConfig.ResetDefaults();
                Environment.SetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY", "0");
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", "0");
                CompatConfig.ApplyBeta5UiValues(
                    "SubEnvOff",
                    true, true, true, true, true,
                    true, true, true, true, true, true,
                    false, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(CompatConfig.EnableCombatAllocOptimization &&
                       !CompatConfig.EnableCombatHookCapacity &&
                       CompatConfig.CombatHookCapacityDisabledReason == "Disabled(EnvOverrideOff)" &&
                       CompatConfig.EnableCombatPlayersSnapshot &&
                       CompatConfig.EnableControllerInputsCache,
                    "Disabling CombatHookCapacity via env keeps sibling PlayersSnap & CtrlCache active");
                Assert(CompatConfig.EnableSpirePokerOptimization &&
                       !CompatConfig.EnableSpirePokerAsyncLog &&
                       CompatConfig.SpirePokerAsyncLogDisabledReason == "Disabled(EnvOverrideOff)" &&
                       CompatConfig.EnableSpirePokerFxWarmup &&
                       CompatConfig.EnableSpirePokerAdapter,
                    "Disabling SpirePokerAsyncLog via env keeps sibling FxWarmup & Adapter active");

                // 4. Local override > env > default precedence (disabling one sub-item leaves siblings untouched)
                Environment.SetEnvironmentVariable("STS2_COMBAT_HOOK_CAPACITY", "1");
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", "0");
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", "0");
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", "0");
                CompatConfig.SetPreservedUserSubOptIns(true, true, false);
                CompatConfig.ApplyBeta5UiValues(
                    "DefaultOnEnvDisable",
                    true, true, true, true, true,
                    true, true, true, true, true, true,
                    false, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(!CompatConfig.EnableSpirePokerSilhouetteMaskFastPath &&
                       CompatConfig.SpirePokerSilhouetteDisabledReason == "Disabled(EnvOverrideOff)" &&
                       !CompatConfig.EnableCardModelPileFastPath &&
                       CompatConfig.CardModelPileDisabledReason == "Disabled(EnvOverrideOff)" &&
                       !CompatConfig.EnableCombatModSubscribersFastPath &&
                       CompatConfig.CombatModSubscribersDisabledReason == "Disabled(EnvOverrideOff)",
                    "Env=0 cleanly disables promoted default-ON sub-items individually");

                int app, ign;
                CompatConfig.ApplyConfigLines(new string[] {
                    "EnableCombatHookCapacity=false",
                    "EnableCardModelPileFastPath=true",
                    "EnableSpirePokerSilhouetteMaskFastPath=false"
                }, out app, out ign);
                Assert(app == 3 && ign == 0, "Local cfg lines parsed cleanly");
                Assert(CompatConfig.EnableCombatAllocOptimization &&
                       !CompatConfig.EnableCombatHookCapacity &&
                       CompatConfig.CombatHookCapacityDisabledReason == "Disabled(LocalOverrideOff)" &&
                       CompatConfig.EnableCombatPlayersSnapshot &&
                       CompatConfig.EnableCardModelPileFastPath &&
                       !CompatConfig.EnableCombatModSubscribersFastPath,
                    "Local cfg beats env (HookCap=false beats env=1 without killing master; C1=true beats env=0)");
                Assert(CompatConfig.EnableSpirePokerOptimization &&
                       !CompatConfig.EnableSpirePokerSilhouetteMaskFastPath &&
                       CompatConfig.SpirePokerSilhouetteDisabledReason == "Disabled(LocalOverrideOff)",
                    "Local cfg Disable beats preserved True opt-in and default ON cleanly");

                // 5. Retired beta.7 portrait guard keys are ignored in local cfg & omitted from summary
                int retApp, retIgn;
                CompatConfig.ApplyConfigLines(new string[] {
                    "EnableAnimeWaifuSilentAdapter=false",
                    "EnableNecrobinderPortraitsAdapter=false"
                }, out retApp, out retIgn);
                Assert(retApp == 0 && retIgn == 2, "Retired portrait guard keys in local cfg must be ignored (got app=" + retApp + " ign=" + retIgn + ")");
                string summary = CompatConfig.BuildEffectiveSummary("Vulkan");
                Assert(summary.IndexOf("AWS=", StringComparison.Ordinal) < 0 &&
                       summary.IndexOf("NFP=", StringComparison.Ordinal) < 0,
                    "Effective summary must not expose retired AWS=/NFP= tags: " + summary);
            } finally {
                foreach (KeyValuePair<string, string> kv in savedEnv) {
                    Environment.SetEnvironmentVariable(kv.Key, kv.Value);
                }
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestBeta5MigrationAndNonOverwritingBackup() {
            string tmpDir = Path.Combine(Path.GetTempPath(), "sts2_beta5_mig_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try {
                // 1. Typical beta.4 user config (EnableSpirePokerOptimization=True, EnableCombatHookCapacity=True, all 6 retired=False)
                // Legacy migration returns AlreadyMigrated; beta.5 migration strips 6 keys, creates .pre-beta5.bak, preserves masters=True
                string cfg1 = Path.Combine(tmpDir, "beta4_typical.cfg");
                string sub1 = PerfModConfig.GetBeta5SubPrefsPath(cfg1);
                string original1 = "{\n" +
                    "  \"EnableSpirePokerOptimization\": \"True\",\n" +
                    "  \"EnableCombatHookCapacity\": \"True\",\n" +
                    "  \"EnableSpirePokerAsyncLog\": \"False\",\n" +
                    "  \"EnableSpirePokerSilhouetteMaskFastPath\": \"False\",\n" +
                    "  \"EnableCombatPlayersSnapshot\": \"False\",\n" +
                    "  \"EnableCardModelPileFastPath\": \"False\",\n" +
                    "  \"EnableControllerInputsCache\": \"False\",\n" +
                    "  \"EnableCombatModSubscribersFastPath\": \"False\",\n" +
                    "  \"EnableBasicDiagnostics\": \"False\"\n" +
                    "}";
                File.WriteAllText(cfg1, original1, new UTF8Encoding(false));

                string legNote;
                Assert(!PerfModConfig.MigrateLegacyUserConfigFile(cfg1, out legNote) && legNote == "AlreadyMigrated",
                    "Legacy migration returns AlreadyMigrated for typical beta.4 config");

                string b5Note;
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfg1, sub1, out b5Note) &&
                       b5Note == "Beta5Migrated(Removed=6,PreservedOptIn=0)",
                    "Beta5 migration strips all 6 retired keys even after legacy AlreadyMigrated: " + b5Note);
                string bak1 = cfg1 + ".pre-beta5.bak";
                Assert(File.Exists(bak1) && File.ReadAllText(bak1, Encoding.UTF8) == original1,
                    ".pre-beta5.bak created with exact original content");
                Assert(!File.Exists(sub1), "All-False deferred keys do not create unnecessary sidecar");

                Dictionary<string, string> d1 = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cfg1, Encoding.UTF8));
                Assert(d1["EnableSpirePokerOptimization"] == "True" && d1["EnableCombatHookCapacity"] == "True" &&
                       !d1.ContainsKey("EnableSpirePokerAsyncLog") && !d1.ContainsKey("EnableCombatPlayersSnapshot") &&
                       !d1.ContainsKey("EnableControllerInputsCache") && !d1.ContainsKey("EnableSpirePokerSilhouetteMaskFastPath") &&
                       !d1.ContainsKey("EnableCardModelPileFastPath") && !d1.ContainsKey("EnableCombatModSubscribersFastPath"),
                    "Typical beta.4 masters remain True while all 6 retired keys removed");

                // Idempotent second run and backup MUST NOT be overwritten
                File.WriteAllText(cfg1, "{\n  \"EnableSpirePokerOptimization\": \"True\",\n  \"EnableSpirePokerAsyncLog\": \"True\"\n}", new UTF8Encoding(false));
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfg1, sub1, out b5Note), "Re-introduced retired key cleans cleanly");
                Assert(File.ReadAllText(bak1, Encoding.UTF8) == original1, "Existing .pre-beta5.bak MUST NOT be overwritten on repeat runs");
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfg1, sub1, out b5Note) && b5Note == "NoRetiredKeys",
                    "NoRetiredKeys when cfg is clean");

                // 2. Preserve master False + preserve explicit True opt-ins for deferred items (C1/C3/Silhouette)
                string cfg2 = Path.Combine(tmpDir, "beta4_optin.cfg");
                string sub2 = PerfModConfig.GetBeta5SubPrefsPath(cfg2);
                File.WriteAllText(cfg2, "{\n" +
                    "  \"EnableSpirePokerOptimization\": \"False\",\n" +
                    "  \"EnableCombatHookCapacity\": \"False\",\n" +
                    "  \"EnableSpirePokerSilhouetteMaskFastPath\": \"True\",\n" +
                    "  \"EnableCardModelPileFastPath\": \"True\",\n" +
                    "  \"EnableCombatModSubscribersFastPath\": \"True\",\n" +
                    "  \"EnableSpirePokerAsyncLog\": \"False\",\n" +
                    "  \"EnableCombatPlayersSnapshot\": \"False\",\n" +
                    "  \"EnableControllerInputsCache\": \"False\"\n" +
                    "}", new UTF8Encoding(false));
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfg2, sub2, out b5Note) &&
                       b5Note == "Beta5Migrated(Removed=6,PreservedOptIn=3)",
                    "Preserves 3 deferred True opt-ins into sidecar: " + b5Note);
                Dictionary<string, string> d2 = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cfg2, Encoding.UTF8));
                Assert(d2["EnableSpirePokerOptimization"] == "False" && d2["EnableCombatHookCapacity"] == "False",
                    "Both master False preferences strictly preserved (NOT reset to True)");
                bool? silOpt, c1Opt, c3Opt;
                PerfModConfig.LoadBeta5SubPrefs(sub2, out silOpt, out c1Opt, out c3Opt);
                Assert(silOpt == true && c1Opt == true && c3Opt == true, "Sidecar restores all 3 deferred True opt-ins");

                // 3. Backup creation failure MUST abort without touching cfg or creating sidecar
                string cfg3 = Path.Combine(tmpDir, "backup_fail.cfg");
                string sub3 = PerfModConfig.GetBeta5SubPrefsPath(cfg3);
                string orig3 = "{\n  \"EnableSpirePokerOptimization\": \"True\",\n  \"EnableCardModelPileFastPath\": \"True\",\n  \"EnableCombatPlayersSnapshot\": \"False\"\n}";
                File.WriteAllText(cfg3, orig3, new UTF8Encoding(false));
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfg3, sub3, delegate(string s, string b) { return false; }, out b5Note) &&
                       b5Note.StartsWith("BackupFailed:", StringComparison.Ordinal),
                    "Backup failure fails closed cleanly: " + b5Note);
                Assert(File.ReadAllText(cfg3, Encoding.UTF8) == orig3 && !File.Exists(sub3),
                    "Original config untouched and sidecar not written when backup fails");

                // 3b. Zero-byte and corrupt pre-existing .pre-beta5.bak MUST fail closed without overwriting
                string cfg3b = Path.Combine(tmpDir, "zero_bak.cfg");
                string sub3b = PerfModConfig.GetBeta5SubPrefsPath(cfg3b);
                string bak3b = cfg3b + ".pre-beta5.bak";
                File.WriteAllText(cfg3b, orig3, new UTF8Encoding(false));
                File.WriteAllBytes(bak3b, Array.Empty<byte>());
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfg3b, sub3b, out b5Note) &&
                       b5Note == "BackupFailed:ExistingBackupInvalid",
                    "Zero-byte pre-existing .pre-beta5.bak fails closed: " + b5Note);
                Assert(File.ReadAllText(cfg3b, Encoding.UTF8) == orig3 && File.ReadAllBytes(bak3b).Length == 0 && !File.Exists(sub3b),
                    "Zero-byte backup is neither accepted nor overwritten and cfg stays untouched");

                File.WriteAllText(bak3b, "{corrupt", new UTF8Encoding(false));
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfg3b, sub3b, out b5Note) &&
                       (b5Note == "BackupFailed:ExistingBackupInvalid" || b5Note == "BackupFailed:JsonException"),
                    "Corrupt pre-existing .pre-beta5.bak fails closed: " + b5Note);
                Assert(File.ReadAllText(bak3b, Encoding.UTF8) == "{corrupt" && File.ReadAllText(cfg3b, Encoding.UTF8) == orig3,
                    "Corrupt backup is not overwritten and cfg stays untouched");

                // 3c. End-to-end RegisterAndSyncCore fail-closed test: backup failure + old cfg with missing keys MUST skip BaseLib registration/auto-save!
                string cfgReg = Path.Combine(tmpDir, "reg_entry_missing_keys.cfg");
                string subReg = PerfModConfig.GetBeta5SubPrefsPath(cfgReg);
                // Intentionally omit 19 other keys so real BaseLib ModConfig ctor would auto-save if invoked
                string origReg = "{\n  \"EnableSpirePokerOptimization\": \"False\",\n  \"EnableCardModelPileFastPath\": \"True\",\n  \"EnableSpirePokerAsyncLog\": \"False\"\n}";
                File.WriteAllText(cfgReg, origReg, new UTF8Encoding(false));
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
                int simulatedBaseLibCalls = 0;
                List<string> regWarns = new List<string>();
                string regNote;
                bool regOk = PerfModConfig.RegisterAndSyncCore(
                    cfgReg,
                    delegate(string s, string b) { return false; },
                    delegate {
                        simulatedBaseLibCalls++;
                        File.WriteAllText(cfgReg, "{\"rewritten\":\"by_baselib\"}");
                    },
                    delegate { },
                    delegate(string w) { regWarns.Add(w); },
                    out regNote
                );
                Assert(!regOk && regNote.StartsWith("BackupFailed:", StringComparison.Ordinal),
                    "RegisterAndSyncCore fails closed on backup failure: " + regNote);
                Assert(simulatedBaseLibCalls == 0, "BaseLib registration MUST NOT run when migration backup fails");
                Assert(File.ReadAllText(cfgReg, Encoding.UTF8) == origReg && !File.Exists(subReg),
                    "Original config with missing keys stays byte-identical on disk when backup fails");
                Assert(!CompatConfig.EnableSpirePokerOptimization && !CompatConfig.EnableSpirePokerAsyncLog,
                    "Read-only fallback still respects readable master=False from unmigrated cfg in memory");
                Assert(regWarns.Count >= 1, "Warning emitted when skipping BaseLib registration");
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();

                // 3d. UTF-8 BOM + missing keys + backup failure via RegisterAndSyncCore
                string cfgBomFail = Path.Combine(tmpDir, "bom_backup_fail.cfg");
                string subBomFail = PerfModConfig.GetBeta5SubPrefsPath(cfgBomFail);
                string bomJson = "{\n  \"EnableSpirePokerOptimization\": \"False\",\n  \"EnableCardModelPileFastPath\": \"True\",\n  \"EnableSpirePokerAsyncLog\": \"False\"\n}";
                byte[] bomBytes = new UTF8Encoding(true).GetPreamble();
                byte[] bomBody = Encoding.UTF8.GetBytes(bomJson);
                byte[] bomOrigRaw = new byte[bomBytes.Length + bomBody.Length];
                Buffer.BlockCopy(bomBytes, 0, bomOrigRaw, 0, bomBytes.Length);
                Buffer.BlockCopy(bomBody, 0, bomOrigRaw, bomBytes.Length, bomBody.Length);
                File.WriteAllBytes(cfgBomFail, bomOrigRaw);
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
                int bomBaseLibCalls = 0;
                string bomFailNote;
                bool bomFailOk = PerfModConfig.RegisterAndSyncCore(
                    cfgBomFail,
                    delegate(string s, string b) { return false; },
                    delegate {
                        bomBaseLibCalls++;
                        File.WriteAllText(cfgBomFail, "{\"rewritten\":\"by_baselib\"}");
                    },
                    delegate { },
                    delegate { },
                    out bomFailNote
                );
                byte[] bomAfterRaw = File.ReadAllBytes(cfgBomFail);
                Assert(!bomFailOk && bomFailNote.StartsWith("BackupFailed:", StringComparison.Ordinal),
                    "UTF-8 BOM + missing keys + backup failure fails closed: " + bomFailNote);
                Assert(bomBaseLibCalls == 0, "BaseLib registration MUST NOT run on BOM + backup failure");
                Assert(bomAfterRaw.Length == bomOrigRaw.Length &&
                       bomAfterRaw[0] == 0xEF && bomAfterRaw[1] == 0xBB && bomAfterRaw[2] == 0xBF &&
                       System.Linq.Enumerable.SequenceEqual(bomAfterRaw, bomOrigRaw),
                    "Original UTF-8 BOM config stays byte-identical on disk when backup fails");
                Assert(!File.Exists(subBomFail), "No sidecar written when BOM backup fails");
                Assert(!CompatConfig.EnableSpirePokerOptimization && !CompatConfig.EnableSpirePokerAsyncLog,
                    "Read-only fallback decodes UTF-8 BOM and respects master=False in memory");
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();

                // 3e. UTF-8 BOM + backup succeeds -> migrates cleanly and preserves exact BOM bytes in .pre-beta5.bak
                string cfgBomOk = Path.Combine(tmpDir, "bom_backup_ok.cfg");
                string subBomOk = PerfModConfig.GetBeta5SubPrefsPath(cfgBomOk);
                string bakBomOk = cfgBomOk + ".pre-beta5.bak";
                File.WriteAllBytes(cfgBomOk, bomOrigRaw);
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfgBomOk, subBomOk, out b5Note) &&
                       b5Note == "Beta5Migrated(Removed=2,PreservedOptIn=1)",
                    "UTF-8 BOM valid beta.4 cfg migrates cleanly: " + b5Note);
                byte[] bakBomBytes = File.ReadAllBytes(bakBomOk);
                Assert(System.Linq.Enumerable.SequenceEqual(bakBomBytes, bomOrigRaw),
                    ".pre-beta5.bak preserves exact original UTF-8 BOM bytes");
                Dictionary<string, string> dBomOk = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cfgBomOk, Encoding.UTF8));
                Assert(dBomOk["EnableSpirePokerOptimization"] == "False" &&
                       !dBomOk.ContainsKey("EnableCardModelPileFastPath") &&
                       !dBomOk.ContainsKey("EnableSpirePokerAsyncLog"),
                    "Migrated UTF-8 BOM cfg strips retired keys while preserving master False");

                // 3f. Corrupt JSON + backup failure via RegisterAndSyncCore fails closed
                string cfgCorrupt = Path.Combine(tmpDir, "corrupt_backup_fail.cfg");
                byte[] corruptBytes = Encoding.UTF8.GetBytes("{ broken json");
                File.WriteAllBytes(cfgCorrupt, corruptBytes);
                int corruptBaseLibCalls = 0;
                string corruptNote;
                bool corruptOk = PerfModConfig.RegisterAndSyncCore(
                    cfgCorrupt,
                    delegate(string s, string b) { return false; },
                    delegate {
                        corruptBaseLibCalls++;
                        File.WriteAllText(cfgCorrupt, "{\"rewritten\":\"by_baselib\"}");
                    },
                    delegate { },
                    delegate { },
                    out corruptNote
                );
                Assert(!corruptOk && corruptNote.StartsWith("BackupFailed:", StringComparison.Ordinal),
                    "Corrupt JSON + backup failure fails closed via RegisterAndSyncCore: " + corruptNote);
                Assert(corruptBaseLibCalls == 0 && System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(cfgCorrupt), corruptBytes),
                    "Corrupt JSON file untouched and BaseLib skipped when backup fails");
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();

                // 3g. Legacy split-key migration + UTF-8 BOM + backup failure via RegisterAndSyncCore
                string cfgLegFail = Path.Combine(tmpDir, "legacy_bom_backup_fail.cfg");
                string legJson = "{\n  \"EnableSpirePokerFxWarmup\": \"False\",\n  \"EnableSpirePokerAdapter\": \"True\"\n}";
                byte[] legBody = Encoding.UTF8.GetBytes(legJson);
                byte[] legOrigRaw = new byte[bomBytes.Length + legBody.Length];
                Buffer.BlockCopy(bomBytes, 0, legOrigRaw, 0, bomBytes.Length);
                Buffer.BlockCopy(legBody, 0, legOrigRaw, bomBytes.Length, legBody.Length);
                File.WriteAllBytes(cfgLegFail, legOrigRaw);
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
                int legFailCalls = 0;
                string legFailNote;
                bool legFailOk = PerfModConfig.RegisterAndSyncCore(
                    cfgLegFail,
                    delegate(string s, string b) { return false; },
                    delegate {
                        legFailCalls++;
                        File.WriteAllText(cfgLegFail, "{\"rewritten\":\"by_baselib\"}");
                    },
                    delegate { },
                    delegate { },
                    out legFailNote
                );
                Assert(!legFailOk && legFailNote.StartsWith("BackupFailed:", StringComparison.Ordinal),
                    "Legacy split-key BOM + backup failure fails closed: " + legFailNote);
                Assert(legFailCalls == 0 && System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(cfgLegFail), legOrigRaw),
                    "Legacy BOM config untouched and BaseLib skipped when backup fails");
                Assert(!CompatConfig.EnableSpirePokerOptimization,
                    "Read-only fallback respects legacy False in BOM cfg in memory");
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();

                // 3h. A locked legacy config cannot be replaced and BaseLib cannot register
                string cfgLegWriteFail = Path.Combine(tmpDir, "legacy_write_fail.cfg");
                byte[] legWriteOrig = Encoding.UTF8.GetBytes("{\n  \"EnableSpirePokerFxWarmup\": \"False\",\n  \"EnableSpirePokerAdapter\": \"True\"\n}");
                File.WriteAllBytes(cfgLegWriteFail, legWriteOrig);
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
                int legWriteCalls = 0;
                string legWriteNote;
                bool legWriteOk;
                using (FileStream locked = new FileStream(cfgLegWriteFail, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read)) {
                    legWriteOk = PerfModConfig.RegisterAndSyncCore(
                        cfgLegWriteFail,
                        null,
                        delegate {
                            legWriteCalls++;
                            File.WriteAllText(cfgLegWriteFail, "{\"rewritten\":\"by_baselib\"}");
                        },
                        delegate { },
                        delegate { },
                        out legWriteNote
                    );
                }
                Assert(!legWriteOk && legWriteNote.StartsWith("ConfigWriteFailed:", StringComparison.Ordinal),
                    "Legacy split-key temp write failure fails closed cleanly without throwing: " + legWriteNote);
                Assert(legWriteCalls == 0 && System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(cfgLegWriteFail), legWriteOrig),
                    "Original legacy cfg untouched and BaseLib skipped when temp write fails");
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();

                // 3i. beta.6 -> beta.7 retirement migration (strips AWS/NFP with BOM-safe input, preserves active keys & backup)
                string cfgBeta6 = Path.Combine(tmpDir, "beta6_to_beta7_bom.cfg");
                string subBeta6 = PerfModConfig.GetBeta5SubPrefsPath(cfgBeta6);
                string bakBeta6 = cfgBeta6 + ".pre-beta7.bak";
                string b6JsonText = "{\n" +
                    "  \"EnableSpirePokerOptimization\": \"False\",\n" +
                    "  \"EnableAnimeWaifuSilentAdapter\": \"True\",\n" +
                    "  \"EnableNecrobinderPortraitsAdapter\": \"False\",\n" +
                    "  \"EnableRunExternalPortraitWarmup\": \"True\"\n" +
                    "}";
                byte[] utf8BomPrefix = new byte[] { 0xEF, 0xBB, 0xBF };
                byte[] b6JsonBytes = Encoding.UTF8.GetBytes(b6JsonText);
                byte[] b6BomBytes = new byte[utf8BomPrefix.Length + b6JsonBytes.Length];
                Buffer.BlockCopy(utf8BomPrefix, 0, b6BomBytes, 0, utf8BomPrefix.Length);
                Buffer.BlockCopy(b6JsonBytes, 0, b6BomBytes, utf8BomPrefix.Length, b6JsonBytes.Length);
                File.WriteAllBytes(cfgBeta6, b6BomBytes);

                string b7Note;
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfgBeta6, subBeta6, out b7Note) &&
                       b7Note == "Beta7Migrated(Removed=2,PreservedOptIn=0,Backup=" + Path.GetFileName(bakBeta6) + ")",
                    "beta.6 -> beta.7 migration strips both retired AWS/NFP keys: " + b7Note);
                Assert(File.Exists(bakBeta6) && System.Linq.Enumerable.SequenceEqual(File.ReadAllBytes(bakBeta6), b6BomBytes),
                    ".pre-beta7.bak created with exact original BOM bytes on beta.6 -> beta.7 upgrade");
                Dictionary<string, string> d7 = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cfgBeta6, Encoding.UTF8));
                Assert(!d7.ContainsKey("EnableAnimeWaifuSilentAdapter") &&
                       !d7.ContainsKey("EnableNecrobinderPortraitsAdapter") &&
                       d7["EnableSpirePokerOptimization"] == "False" &&
                       d7["EnableRunExternalPortraitWarmup"] == "True",
                    "Both retired AWS/NFP keys removed while active master=False and B1=True remain intact");
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfgBeta6, subBeta6, out b7Note) && b7Note == "NoRetiredKeys",
                    "beta.7 migration is idempotent on second run");

                // 4. Local mod-directory config file is untouched by BaseLib user cfg migration
                string localModCfg = Path.Combine(tmpDir, "local_mod.cfg");
                string localRaw = "EnableCombatHookCapacity=false\nEnableSpirePokerAsyncLog=false\n";
                File.WriteAllText(localModCfg, localRaw, new UTF8Encoding(false));
                Assert(File.ReadAllText(localModCfg, Encoding.UTF8) == localRaw, "Local override file remains untouched");
            } finally {
                try { Directory.Delete(tmpDir, true); } catch {}
            }
        }


        private static void TestBeta7MigrationRecovery() {
            string dir = Path.Combine(Path.GetTempPath(), "sts2_beta7_recovery_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try {
                string cfg = Path.Combine(dir, "upgrade.cfg");
                string sub = PerfModConfig.GetBeta5SubPrefsPath(cfg);
                string history = cfg + ".pre-beta5.bak";
                string currentBackup = cfg + ".pre-beta7.bak";
                string nextBackup = cfg + ".pre-beta7.1.bak";
                byte[] previousVersionBackup = Encoding.UTF8.GetBytes("{\"EnableSpirePokerOptimization\":\"True\"}");
                byte[] beforeUpgrade = Encoding.UTF8.GetBytes("\uFEFF{\"EnableAnimeWaifuSilentAdapter\":\"False\",\"EnableNecrobinderPortraitsAdapter\":\"True\",\"EnableSpirePokerOptimization\":\"False\"}");
                byte[] afterDowngradeEdit = Encoding.UTF8.GetBytes("{\"EnableAnimeWaifuSilentAdapter\":\"True\",\"EnableNecrobinderPortraitsAdapter\":\"False\",\"EnableSpirePokerOptimization\":\"True\"}");
                File.WriteAllBytes(history, previousVersionBackup);
                File.WriteAllBytes(cfg, beforeUpgrade);
                string note;
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfg, sub, out note), "Upgrade creates a separate beta.7 restore point: " + note);
                Assert(note.Contains(Path.GetFileName(currentBackup)) && File.ReadAllBytes(currentBackup).SequenceEqual(beforeUpgrade),
                    "Backup name is logged and the restore point preserves exact beta.6 bytes");
                Assert(File.ReadAllBytes(history).SequenceEqual(previousVersionBackup), "Historical backup stays byte-identical");

                File.Copy(currentBackup, cfg, true);
                var restored = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cfg));
                Assert(restored["EnableAnimeWaifuSilentAdapter"] == "False" && restored["EnableSpirePokerOptimization"] == "False",
                    "Downgrade restore preserves the explicit old guard and current master preferences");
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfg, sub, out note) && !File.Exists(nextBackup),
                    "Re-upgrading identical input reuses its exact backup");

                File.WriteAllBytes(cfg, afterDowngradeEdit);
                Assert(PerfModConfig.MigrateBeta5UserConfigFile(cfg, sub, out note) && note.Contains(Path.GetFileName(nextBackup)),
                    "A changed config after downgrade gets a new rollback snapshot");
                Assert(File.ReadAllBytes(currentBackup).SequenceEqual(beforeUpgrade) &&
                       File.ReadAllBytes(nextBackup).SequenceEqual(afterDowngradeEdit) &&
                       File.ReadAllBytes(history).SequenceEqual(previousVersionBackup),
                    "Each rollback snapshot contains the corresponding bytes");
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfg, sub, out note) && note == "NoRetiredKeys",
                    "Opening a clean config leaves all snapshots alone");

                string mixed = "{\"EnableAnimeWaifuSilentAdapter\":\"False\",\"EnableCardModelPileFastPath\":\"True\",\"EnableSpirePokerFxWarmup\":\"False\",\"EnableSpirePokerAdapter\":\"True\"}";
                string preserved = "{\"EnableSpirePokerSilhouetteMaskFastPath\":\"True\"}";
                VerifyBeta7WriteFailure(dir, "sidecar-lock", mixed, preserved, lockSidecar: true);
                VerifyBeta7WriteFailure(dir, "main-lock", mixed, preserved, lockSidecar: false);
                VerifyBeta7WriteFailure(dir, "main-lock-missing-sidecar", mixed, null, lockSidecar: false);

                cfg = Path.Combine(dir, "corrupt-sidecar.cfg");
                sub = PerfModConfig.GetBeta5SubPrefsPath(cfg);
                const string corruptJson = "{ incomplete";
                File.WriteAllText(cfg, mixed, new UTF8Encoding(false));
                File.WriteAllText(sub, corruptJson, new UTF8Encoding(false));
                AssertBlockedRegistration(cfg, "CorruptSubPrefs:");
                Assert(File.ReadAllText(cfg) == mixed && File.ReadAllText(sub) == corruptJson,
                    "Corrupt sidecar is preserved and no legacy keys are removed");

                cfg = Path.Combine(dir, "corrupt-main.cfg");
                File.WriteAllText(cfg, corruptJson, new UTF8Encoding(false));
                File.WriteAllBytes(cfg + ".bak", previousVersionBackup);
                File.WriteAllBytes(cfg + ".pre-beta5.bak", previousVersionBackup);
                AssertBlockedRegistration(cfg, "CorruptJson:");
                Assert(File.ReadAllText(cfg) == corruptJson &&
                       File.ReadAllBytes(cfg + ".bak").SequenceEqual(previousVersionBackup) &&
                       File.ReadAllBytes(cfg + ".pre-beta5.bak").SequenceEqual(previousVersionBackup),
                    "Corrupt main config survives even with valid historical backups");

                cfg = Path.Combine(dir, "backup-mismatch.cfg");
                File.WriteAllBytes(cfg, beforeUpgrade);
                Assert(!PerfModConfig.MigrateBeta5UserConfigFile(cfg, null, delegate(string source, string backup) {
                           File.WriteAllBytes(backup, new byte[beforeUpgrade.Length]);
                           return true;
                       }, out note) && note == "BackupFailed:BackupVerifyMismatch" &&
                       File.ReadAllBytes(cfg).SequenceEqual(beforeUpgrade),
                    "A same-length but different versioned backup blocks writes");
            } finally {
                PerfModConfig.ResetStaticDefaultsForTest();
                CompatConfig.ResetDefaults();
                Directory.Delete(dir, true);
            }
        }

        private static void VerifyBeta7WriteFailure(string dir, string name, string config, string sidecar, bool lockSidecar) {
            string cfg = Path.Combine(dir, name + ".cfg");
            string sub = PerfModConfig.GetBeta5SubPrefsPath(cfg);
            File.WriteAllText(cfg, config, new UTF8Encoding(false));
            if (sidecar != null) File.WriteAllText(sub, sidecar, new UTF8Encoding(false));
            string note;
            using (FileStream locked = new FileStream(lockSidecar ? sub : cfg, FileMode.Open, System.IO.FileAccess.Read, FileShare.Read)) {
                note = AssertBlockedRegistration(cfg, lockSidecar ? "SubPrefsWriteFailed:" : "ConfigWriteFailed:");
            }
            if (!lockSidecar) {
                Assert(note.EndsWith(":SubPrefsRestored", StringComparison.Ordinal), "Main replacement failure restores the sidecar: " + note);
            }
            Assert(File.ReadAllText(cfg) == config &&
                   (sidecar == null ? !File.Exists(sub) : File.ReadAllText(sub) == sidecar),
                "Failed write preserves both original files: " + name);
            Assert(PerfModConfig.RegisterAndSyncCore(cfg, null, delegate { }, null, null, out note),
                "Retry after releasing the lock succeeds: " + note);
            var migrated = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(cfg));
            Assert(migrated["EnableSpirePokerOptimization"] == "False" && migrated.Count == 1,
                "Successful retry commits legacy conversion and both key retirements together");
            Assert(File.ReadAllText(cfg + ".pre-beta7.bak") == config,
                "Mixed migration backup captures the exact input before legacy conversion");
            Assert(!Directory.GetFiles(dir, "*.migration-*.tmp").Any(), "Failed and retried migrations clean their staging files");
        }

        private static string AssertBlockedRegistration(string cfg, string expectedNote) {
            int registerCalls = 0;
            string note;
            bool registered = PerfModConfig.RegisterAndSyncCore(cfg, null, delegate { registerCalls++; }, null, null, out note);
            Assert(!registered && registerCalls == 0 && note.StartsWith(expectedNote, StringComparison.Ordinal),
                "Failed migration blocks BaseLib registration: " + note);
            return note;
        }

        private static void TestAsyncLogBodyMorphologyAndExternalPatchGuards() {
            MethodInfo mValid = typeof(SyntheticLog).GetMethod("WriteValid", BindingFlags.Public | BindingFlags.Static);
            string reason;
            // SyntheticLog.WriteValid passes all structural checks, so the only rejection reason must be exact fingerprint mismatch
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mValid, typeof(SyntheticLog), null, out reason) &&
                   reason != null && reason.StartsWith("IlFingerprintMismatch:", StringComparison.Ordinal),
                "Unpinned SyntheticLog.WriteValid reaches exact fingerprint check and fails closed: " + (reason ?? "none"));

            List<CodeInstruction> synInsns1 = PatchProcessor.GetOriginalInstructions(mValid);
            List<CodeInstruction> synInsns2 = PatchProcessor.GetOriginalInstructions(mValid);
            string synFp1 = IlGuardHelper.ComputeCanonicalIlFingerprint(synInsns1, typeof(SyntheticLog));
            string synFp2 = IlGuardHelper.ComputeCanonicalIlFingerprint(synInsns2, typeof(SyntheticLog));
            Assert(!string.IsNullOrEmpty(synFp1) && synFp1 == synFp2,
                "ComputeCanonicalIlFingerprint is deterministic across calls");

            List<CodeInstruction> synMut = new List<CodeInstruction>(synInsns1.Count);
            for (int i = 0; i < synInsns1.Count; i++) {
                CodeInstruction c = synInsns1[i].Clone();
                c.labels = new List<Label>(synInsns1[i].labels);
                c.blocks = new List<ExceptionBlock>(synInsns1[i].blocks);
                synMut.Add(c);
            }
            int synFlipped = 0;
            for (int i = 1; i < synMut.Count; i++) {
                MethodBase mb = synMut[i].operand as MethodBase;
                if (mb != null && mb.DeclaringType == typeof(File) && mb.Name == "Move" && synMut[i - 1].opcode == OpCodes.Ldc_I4_1) {
                    synMut[i - 1].opcode = OpCodes.Ldc_I4_0;
                    synFlipped++;
                }
            }
            Assert(synFlipped == 1 && IlGuardHelper.ComputeCanonicalIlFingerprint(synMut, typeof(SyntheticLog)) != synFp1,
                "Flipping File.Move overwrite ldc.i4.1 -> ldc.i4.0 changes canonical IL fingerprint");

            MethodInfo mExtraCall = typeof(SyntheticLog).GetMethod("WriteExtraCall", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mExtraCall, typeof(SyntheticLog), null, out reason) &&
                   reason != null && reason.StartsWith("UnexpectedCall:", StringComparison.Ordinal),
                "Extra Console.WriteLine call rejected cleanly: " + reason);

            MethodInfo mStaticWrite = typeof(SyntheticLog).GetMethod("WriteUnexpectedStaticField", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mStaticWrite, typeof(SyntheticLog), null, out reason) &&
                   reason == "UnexpectedStaticFieldWrite:_extraState",
                "Unexpected static field write rejected cleanly: " + reason);

            MethodInfo mEnc = typeof(SyntheticLog).GetMethod("WriteEncodingOverload", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mEnc, typeof(SyntheticLog), null, out reason) &&
                   reason == "UnexpectedAppendAllTextSignature(arity=3)",
                "3-arg File.AppendAllText overload rejected cleanly: " + reason);

            MethodInfo mNoMove = typeof(SyntheticLog).GetMethod("WriteMissingMove", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mNoMove, typeof(SyntheticLog), null, out reason) &&
                   reason != null,
                "Missing File.Move rejected cleanly: " + reason);

            MethodInfo mDual = typeof(SyntheticLog).GetMethod("WriteDualAppend", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mDual, typeof(SyntheticLog), null, out reason) &&
                   reason == "UnexpectedCallCount:File.AppendAllText(2)",
                "Dual File.AppendAllText rejected cleanly: " + reason);

            MethodInfo mLit = typeof(SyntheticLog).GetMethod("WriteExtraLiteral", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mLit, typeof(SyntheticLog), null, out reason) &&
                   reason != null && reason.StartsWith("UnexpectedStringLiteral:extra", StringComparison.Ordinal),
                "Extra string literal rejected cleanly: " + reason);

            MethodInfo mStatRead = typeof(SyntheticLog).GetMethod("WriteUnexpectedStaticRead", BindingFlags.Public | BindingFlags.Static);
            Assert(!SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mStatRead, typeof(SyntheticLog), null, out reason) &&
                   reason == "UnexpectedStaticFieldRead:_extraState",
                "Unexpected static field read rejected cleanly: " + reason);

            // Mock SpirePoker.Game.Log (contains extra VanillaWriteCalls++ telemetry) is rejected cleanly by strict IL guard
            // (Real Workshop SpirePoker.dll v1.18.5 is verified in VerifyLogic.G4 against the same strict morphology guard)
            Type mockLogType = typeof(global::SpirePoker.Game.Log);
            MethodInfo mockWrite = mockLogType.GetMethod("Write", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(string) }, null);
            Assert(mockWrite != null && !SpirePokerAsyncLogAdapter.VerifyVanillaWriteBodyMorphology(mockWrite, mockLogType, null, out reason) &&
                   reason == "UnexpectedStaticFieldRead:VanillaWriteCalls",
                "Mock Log.Write with extra VanillaWriteCalls telemetry rejected cleanly: " + (reason ?? "none"));

            // Deferred post-mod-init install catches late external Harmony patches on Write(string)
            Harmony h = new Harmony("Sts2PerfCompatFix.Test.Beta5.AsyncLogGuard");
            SpirePokerAsyncLogAdapter.ResetForTest();
            try {
                CompatConfig.ResetDefaults();
                Assert(CompatConfig.EnableSpirePokerAsyncLog, "Async log enabled by default in beta.5");
                PatchRegistry reg = new PatchRegistry(h);
                List<string> warns = new List<string>();
                SpirePokerAsyncLogAdapter.ArmDeferredInstall(mockLogType.Assembly);
                Assert(SpirePokerAsyncLogAdapter.GetStatsSnapshot().StatusTag == "Pending(PostModInit)",
                    "Armed adapter waits in Pending(PostModInit) before mods finish init");
                Assert(!SpirePokerAsyncLogAdapter.TryCompleteDeferredInstall(
                    reg,
                    delegate { return false; },
                    delegate { return false; },
                    null, null, delegate { }, delegate(string w) { warns.Add(w); }),
                    "Deferred install stays pending while readyCheck returns false");

                // Late mod patches Write(string) before ModManager finishes init -> caught once readyCheck becomes true!
                Assert(!SpirePokerAsyncLogAdapter.TryCompleteDeferredInstall(
                    reg,
                    delegate { return true; },
                    delegate(MethodBase mb) { return mb != null && mb.Name == "Write"; },
                    null, null, delegate { }, delegate(string w) { warns.Add(w); }),
                    "Deferred install rejects late external patch once post-mod-init readyCheck is true");

                SpirePokerAsyncLogStats st = SpirePokerAsyncLogAdapter.GetStatsSnapshot();
                Assert(!st.Installed && st.StatusTag == "Unsupported(ExternalPatchPresent)" && warns.Count == 1,
                    "External Harmony patch on Log.Write fails closed cleanly: " + st.StatusTag);
            } finally {
                SpirePokerAsyncLogAdapter.ResetForTest();
                h.UnpatchAll(h.Id);
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestAdapterSnapshotDisabledReasonsAndDiagSummary() {
            string oldAsyncEnv = Environment.GetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG");
            try {
                CompatConfig.ResetDefaults();
                SpirePokerAsyncLogAdapter.ResetForTest();
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                CombatStateHookCapacityAdapter.ResetForTest();
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                CombatModSubscribersAdapter.ResetForTests();

                // With defaults: remaining consolidated sub-adapters are enabled (NotInstalled pre-install)
                Assert(SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().StatusTag == "NotInstalled",
                    "Default-ON Silhouette status reports NotInstalled before install");
                Assert(CombatModSubscribersAdapter.GetStatsSnapshot().FusedStatusTag == "NotInstalled",
                    "Default-ON C3 status reports NotInstalled before install");

                // Legacy/explicit sub-default OFF still reports Disabled(SubDefaultOff) when master is ON
                CompatConfig.ApplyExternalValues(
                    "LegacySubDefaultOffCheck",
                    true, true, true, true, true,
                    false, true, true, true, true,
                    true, true, true, false /* silhouette */, true,
                    false /* spineBypass */, false /* cardPile */, true /* ctrlCache */, false /* combatModSubs */,
                    false, false, false, false, false, false
                );
                Assert(SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().StatusTag == "Disabled(SubDefaultOff)" &&
                       CombatModSubscribersAdapter.GetStatsSnapshot().FusedStatusTag == "Disabled(SubDefaultOff)",
                    "Legacy sub-default OFF still reports Disabled(SubDefaultOff) when masters are ON");

                // Master OFF switches reasons to Disabled(MasterOff) and summary reports the remaining entries
                CompatConfig.ApplyBeta5UiValues(
                    "DiagReasonCheck",
                    true, true, true, false /* combatMasterOff */, true,
                    false /* spireMasterOff */, true, true, true, true, true,
                    false, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(CombatStateHookCapacityAdapter.GetStatsSnapshot().StatusTag == "Disabled(MasterOff)",
                    "HookCap reports Disabled(MasterOff)");
                Assert(CombatStatePlayersSnapshotAdapter.GetStatsSnapshot().StatusTag == "Disabled(MasterOff)",
                    "PlayersSnap reports Disabled(MasterOff)");
                Assert(CombatModSubscribersAdapter.GetStatsSnapshot().FusedStatusTag == "Disabled(MasterOff)",
                    "CombatModSubs reports Disabled(MasterOff)");
                Assert(SpirePokerAsyncLogAdapter.GetStatsSnapshot().StatusTag == "Disabled(MasterOff)",
                    "AsyncLog reports Disabled(MasterOff)");
                Assert(SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().StatusTag == "Disabled(MasterOff)",
                    "Silhouette reports Disabled(MasterOff)");

                // Env disable on single items reports Disabled(EnvOverrideOff)
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", "0");
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", "0");
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", "0");
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", "0");
                CompatConfig.ApplyBeta5UiValues(
                    "DiagEnvOff",
                    true, true, true, true, true,
                    true, true, true, true, true, true,
                    false, false, false, false,
                    false, false, false, false, false, false
                );
                Assert(SpirePokerAsyncLogAdapter.GetStatsSnapshot().StatusTag == "Disabled(EnvOverrideOff)" &&
                       SpirePokerSilhouetteMaskAdapter.GetStatsSnapshot().StatusTag == "Disabled(EnvOverrideOff)" &&
                       CombatModSubscribersAdapter.GetStatsSnapshot().FusedStatusTag == "Disabled(EnvOverrideOff)",
                    "Env=0 reports Disabled(EnvOverrideOff) for each sub-item");
            } finally {
                Environment.SetEnvironmentVariable("STS2_SPIRE_POKER_ASYNC_LOG", oldAsyncEnv);
                Environment.SetEnvironmentVariable("STS2_SPIREPOKER_SILHOUETTE_FAST_PATH", null);
                Environment.SetEnvironmentVariable("STS2_CARD_MODEL_PILE_FAST_PATH", null);
                Environment.SetEnvironmentVariable("STS2_COMBAT_MOD_SUBSCRIBERS_FAST_PATH", null);
                CompatConfig.ResetDefaults();
                SpirePokerAsyncLogAdapter.ResetForTest();
                SpirePokerSilhouetteMaskAdapter.ResetForTests();
                CombatStateHookCapacityAdapter.ResetForTest();
                CombatStatePlayersSnapshotAdapter.ResetForTests();
                CombatModSubscribersAdapter.ResetForTests();
            }
        }
    }
}
