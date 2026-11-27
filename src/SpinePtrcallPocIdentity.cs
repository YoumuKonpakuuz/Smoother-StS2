#if !SPINE_PTRCALL_POC_PINNED
namespace Sts2PerfCompatFix {
    // Direct SDK and test builds can run without a native toolchain. They
    // deliberately fail closed for an unpinned Spine ptrcall PoC artifact.
    internal static class SpinePtrcallPocIdentity {
        internal static readonly string DllSha256 = string.Empty;
        internal static readonly long DllBytes = 0;
        internal static readonly string GdextSha256 = string.Empty;
        internal static readonly long GdextBytes = 0;
    }
}
#endif
