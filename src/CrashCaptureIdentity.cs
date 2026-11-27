#if !CRASH_CAPTURE_PINNED
namespace Sts2PerfCompatFix {
    // Direct SDK and test builds can run without a native toolchain. They
    // deliberately cannot start an unpinned helper.
    internal static class CrashCaptureIdentity {
        internal static readonly string Sha256 = string.Empty;
        internal static readonly long Bytes = 0;
    }
}
#endif
