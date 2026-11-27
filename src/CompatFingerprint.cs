using System;
using System.Reflection;
using System.Security.Cryptography;

namespace Sts2PerfCompatFix {
    internal static class CompatFingerprint {
        public static bool VerifyMethodIl(
            MethodBase method,
            int expectedIlLength,
            string expectedSha256Prefix16,
            out string detail
        ) {
            if (method == null) {
                detail = "Method null";
                return false;
            }
            MethodBody body = method.GetMethodBody();
            if (body == null) {
                detail = "MethodBody null";
                return false;
            }
            byte[] il = body.GetILAsByteArray();
            int len = il != null ? il.Length : 0;
            string hexPrefix = ComputeSha256Prefix16(il);

            if (len != expectedIlLength || !string.Equals(hexPrefix, expectedSha256Prefix16, StringComparison.OrdinalIgnoreCase)) {
                detail = "IL mismatch (expected=" + expectedIlLength + ":" + expectedSha256Prefix16 +
                         ", actual=" + len + ":" + hexPrefix + ")";
                return false;
            }
            detail = "IL=" + len + ":" + hexPrefix;
            return true;
        }

        public static string ComputeSha256Prefix16(byte[] data) {
            if (data == null || data.Length == 0) return "0000000000000000";
            using (SHA256 sha = SHA256.Create()) {
                byte[] hash = sha.ComputeHash(data);
                char[] chars = new char[16];
                const string hex = "0123456789ABCDEF";
                for (int i = 0; i < 8; i++) {
                    byte b = hash[i];
                    chars[i * 2] = hex[(b >> 4) & 0xF];
                    chars[i * 2 + 1] = hex[b & 0xF];
                }
                return new string(chars);
            }
        }
    }
}
