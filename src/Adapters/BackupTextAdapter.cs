using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using FileAccess = Godot.FileAccess;
using MegaCrit.Sts2.Core.Saves;
using HarmonyLib;

namespace Sts2PerfCompatFix {
    // This affects only the temporary text passed to the game's original
    // SaveContent.IsWhole. The actual backup bytes, sync, rename, recovery
    // and the entire save-writing path remain the game's own.
    internal static class BackupTextAdapter {
        const string Body = "A2B673200FEBADE5AB91831B4E52FC71A54CA9102C823801FD5B7FA0046B6101";
        internal static int DecodedCount;

        internal static MethodInfo Target() {
            return typeof(GodotFileIo).GetMethod("CopyBackup", BindingFlags.NonPublic | BindingFlags.Instance |
                BindingFlags.DeclaredOnly, null, new Type[] { typeof(string) }, null);
        }

        internal static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableProgressBackupText || registry == null) return;
            MethodInfo target = Target();
            const string key = "ProgressBackupText";
            if (registry.IsAdapterCompleted(key)) return;
            if (!IlGuardHelper.MatchesBody(target, Body)) {
                registry.Record(key, "GodotFileIo.CopyBackup", HookInstallStatus.Unsupported, "Backup reader changed");
                return;
            }
            MethodInfo patch = typeof(BackupTextAdapter).GetMethod("Rewrite", BindingFlags.Static | BindingFlags.NonPublic);
            registry.InstallAdapter(key, delegate(List<AppliedHarmonyPatch> applied) {
                return registry.TryTranspile(key, "GodotFileIo.CopyBackup", target, patch, applied)
                    ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        [HarmonyPriority(Priority.Last)]
        internal static IEnumerable<CodeInstruction> Rewrite(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod) {
            var il = new List<CodeInstruction>(instructions);
            if (IlGuardHelper.ComputeCanonicalIlFingerprint(il, __originalMethod.DeclaringType) != Body) return il;
            var read = typeof(FileAccess).GetMethod("GetAsText", new Type[] { typeof(bool) });
            var verify = typeof(SaveContent).GetMethod("IsWhole", new Type[] { typeof(string) });
            int i = il.FindIndex(ci => ci.Calls(read));
            if (i <= 0 || i + 1 >= il.Count || il[i-1].opcode != OpCodes.Ldc_I4_0 ||
                !il[i+1].Calls(verify) || il[i].labels.Count != 0 || il[i].blocks.Count != 0) return il;
            il[i] = new CodeInstruction(OpCodes.Call, typeof(BackupTextAdapter).GetMethod("ReadText"));
            return il;
        }

        internal static string Decode(byte[] bytes, int expectedLength) {
            if (bytes == null || bytes.Length != expectedLength || expectedLength == 0 ||
                !System.Text.Ascii.IsValid(bytes) || Array.IndexOf(bytes, (byte)0) >= 0) return null;
            return Encoding.ASCII.GetString(bytes);
        }

        // Like FileAccess.GetAsText(false), preserve the read position. Use
        // the same handle and never reopen the path or retain a save buffer.
        public static string ReadText(FileAccess file, bool skipCr) {
            if (skipCr || file.GetPosition() != 0) return file.GetAsText(skipCr);
            ulong length = file.GetLength();
            if (length < 131072 || length > 8388608 || file.GetError() != Godot.Error.Ok ||
                !file.GetPath().EndsWith("/progress.save", StringComparison.Ordinal))
                return file.GetAsText(false);
            byte[] bytes;
            try {
                bytes = file.GetBuffer((long)length);
            } finally {
                file.Seek(0);
            }
            if (file.GetPosition() != 0 || file.GetError() != Godot.Error.Ok) return file.GetAsText(false);
            string text = Decode(bytes, (int)length);
            if (text == null) return file.GetAsText(false);
            Interlocked.Increment(ref DecodedCount);
            return text;
        }
    }
}
