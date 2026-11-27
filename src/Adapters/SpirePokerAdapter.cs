using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    public static class SpirePokerScanBridge {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static Godot.Collections.Array<Node> ThrottledFindChildren(
            Node target,
            string pattern,
            string type,
            bool recursive,
            bool owned
        ) {
            return SpirePokerAdapter.ExecuteThrottledFindChildren(target, pattern, type, recursive, owned);
        }
    }

    internal sealed class ReadOnlyEmptySkipCache<T> where T : class {
        private readonly Func<bool> _canUseHost;
        private readonly Func<T> _createReadOnly;
        private readonly Func<T, bool> _isReusable;
        private readonly Action<string> _warnOnce;
        private T _cached;
        private bool _faulted;

        public ReadOnlyEmptySkipCache(
            Func<bool> canUseHost,
            Func<T> createReadOnly,
            Func<T, bool> isReusable,
            Action<string> warnOnce
        ) {
            _canUseHost = canUseHost;
            _createReadOnly = createReadOnly;
            _isReusable = isReusable;
            _warnOnce = warnOnce;
        }

        public bool IsFaulted { get { return _faulted; } }
        public bool HasCached { get { return _cached != null; } }

        public bool TryGetReusable(out T value) {
            value = null;
            if (_faulted) return false;
            if (_canUseHost != null && !_canUseHost()) return false;

            if (_cached != null) {
                try {
                    if (_isReusable == null || _isReusable(_cached)) {
                        value = _cached;
                        return true;
                    }
                    FaultOnce("Cached read-only empty collection failed reusability check; disabling skip cache.");
                    return false;
                } catch (Exception ex) {
                    FaultOnce("Cached read-only empty collection threw during reuse check (" + ex.GetType().Name + "); disabling skip cache.");
                    return false;
                }
            }

            try {
                T created = _createReadOnly != null ? _createReadOnly() : null;
                if (created == null || (_isReusable != null && !_isReusable(created))) {
                    FaultOnce("Failed to create valid read-only empty collection; disabling skip cache.");
                    return false;
                }
                _cached = created;
                value = created;
                return true;
            } catch (Exception ex) {
                FaultOnce("Exception creating read-only empty collection (" + ex.GetType().Name + "); disabling skip cache.");
                return false;
            }
        }

        private void FaultOnce(string message) {
            _cached = null;
            if (_faulted) return;
            _faulted = true;
            if (_warnOnce != null) {
                try { _warnOnce(message); } catch {}
            }
        }
    }

    internal static class SpirePokerAdapter {
        private static readonly SpirePokerDirtyState DirtyState = new SpirePokerDirtyState(Stopwatch.Frequency * 4L); // 4s recovery fallback
        private static readonly ReadOnlyEmptySkipCache<Godot.Collections.Array<Node>> SkipEmptyNodesCache = new ReadOnlyEmptySkipCache<Godot.Collections.Array<Node>>(
            delegate() {
                return Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && !Diagnostics.IsShuttingDown;
            },
            delegate() {
                if (!(Engine.GetMainLoop() is SceneTree)) {
                    throw new InvalidOperationException("Godot SceneTree is not initialized.");
                }
                Godot.Collections.Array<Node> arr = new Godot.Collections.Array<Node>();
                arr.MakeReadOnly();
                return arr;
            },
            delegate(Godot.Collections.Array<Node> arr) {
                return arr != null && (Engine.GetMainLoop() is SceneTree) && arr.IsReadOnly && arr.Count == 0;
            },
            delegate(string msg) {
                GD.PushWarning("[Sts2PerfCompatFix] " + msg);
            }
        );
        private static int _cardFramesTickTimingDepth;
        private static bool _tickTranspiled;
        private static bool _afterReloadHooked;
        private static bool _throttleCommitted;

        public static long ExecutedScans { get { return DirtyState.ExecutedScans; } }
        public static long SkippedScans { get { return DirtyState.SkippedScans; } }

        public static void MarkCardTopologyDirty() {
            DirtyState.MarkDirty();
        }

        public static void TryInstall(Assembly spAsm, PatchRegistry registry, bool allowWarmup) {
            if (!CompatConfig.EnableSpirePokerAdapter || spAsm == null || registry == null) return;
            if (registry.CheckRestartRequiredForModReload("SpirePoker", spAsm)) {
                try { GD.PushWarning("[Sts2PerfCompatFix] SpirePoker reloaded in-process; Batch A requires game restart."); } catch {}
                return;
            }

            string adapterKey = PatchRegistry.BuildModuleKey("SpirePoker", spAsm);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            if (spAsm.GetType("SpirePoker.Ui.CardFrames", false) != null) {
                VanillaTelemetryAdapter.InstallCardSignals(registry);
            }
            bool pendingTickTranspile = false;
            bool pendingAfterReload = false;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                pendingTickTranspile = false;
                pendingAfterReload = false;
                _throttleCommitted = false;
                _cardFramesTickTimingDepth = 0;

                Type cfType = spAsm.GetType("SpirePoker.Ui.CardFrames", false);
                Type uiType = spAsm.GetType("SpirePoker.Ui.UiDriver", false);
                if (cfType == null) {
                    registry.Record(adapterKey, "SpirePoker.Ui.CardFrames", HookInstallStatus.Unsupported, "Type missing");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mTick = cfType.GetMethod("Tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (mTick == null || !mTick.IsStatic || mTick.ReturnType != typeof(void)) {
                    registry.Record(adapterKey, "CardFrames.Tick()", HookInstallStatus.Unsupported, mTick == null ? "Method not found" : "Signature mismatch");
                    return AdapterInstallResult.Failed;
                }

                if (!_tickTranspiled) {
                    MethodInfo transTick = typeof(SpirePokerAdapter).GetMethod("CardFramesTickTranspiler", BindingFlags.NonPublic | BindingFlags.Static);
                    if (!registry.TryTranspile(adapterKey, "CardFrames.Tick()[FindChildren]", mTick, transTick, applied)) {
                        return AdapterInstallResult.Failed;
                    }
                    pendingTickTranspile = true;
                }

                MethodInfo mAfterReload = cfType.GetMethod("AfterReload", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly, null, new Type[] { typeof(NCard) }, null);
                if (mAfterReload != null) {
                    MethodInfo postDirty = typeof(SpirePokerAdapter).GetMethod("OnCardDirtySignal", BindingFlags.NonPublic | BindingFlags.Static);
                    if (registry.TryPatchExact(adapterKey, "CardFrames.AfterReload(NCard)", mAfterReload, true, typeof(void), new Type[] { typeof(NCard) }, null, postDirty, null, applied)) {
                        pendingAfterReload = true;
                    }
                } else {
                    registry.Record(adapterKey, "CardFrames.AfterReload(NCard)", HookInstallStatus.Unsupported, "Method signature missing");
                }

                // Telemetry hooks (optional): installed ONLY when EnableBasicDiagnostics is true
                bool degraded = !VanillaTelemetryAdapter.CardSignalsReady || !pendingAfterReload;
                if (!VanillaTelemetryAdapter.CardSignalsReady) {
                    registry.Record(adapterKey, "Dependency.VanillaCardSignals", HookInstallStatus.Unsupported, "Card topology dirty signals unavailable; throttle kept in pass-through mode");
                }

                if (CompatConfig.EnableBasicDiagnostics) {
                    MethodInfo preTick = typeof(SpirePokerAdapter).GetMethod("BeforeCardFramesTick", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo finTick = typeof(SpirePokerAdapter).GetMethod("FinalizerCardFramesTick", BindingFlags.NonPublic | BindingFlags.Static);
                    if (!registry.TryPatchExact(adapterKey, "CardFrames.Tick()[Diag]", mTick, true, typeof(void), Type.EmptyTypes, preTick, null, finTick, applied)) {
                        degraded = true;
                    }

                    if (uiType != null) {
                        MethodInfo mPump = uiType.GetMethod("Pump", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                        MethodInfo prePump = typeof(SpirePokerAdapter).GetMethod("BeforeTimedSimple", BindingFlags.NonPublic | BindingFlags.Static);
                        MethodInfo finPump = typeof(SpirePokerAdapter).GetMethod("FinalizerUiDriverPump", BindingFlags.NonPublic | BindingFlags.Static);
                        if (!registry.TryPatchExact(adapterKey, "UiDriver.Pump()", mPump, true, typeof(void), Type.EmptyTypes, prePump, null, finPump, applied)) {
                            degraded = true;
                        }
                    } else {
                        registry.Record(adapterKey, "SpirePoker.Ui.UiDriver", HookInstallStatus.Unsupported, "Type missing");
                        degraded = true;
                    }

                    MethodInfo preFx = typeof(SpirePokerAdapter).GetMethod("BeforeSpireFx", BindingFlags.NonPublic | BindingFlags.Static);
                    MethodInfo finFx = typeof(SpirePokerAdapter).GetMethod("FinalizerSpireFx", BindingFlags.NonPublic | BindingFlags.Static);

                    if (!PatchStaticMethodsExactArgs(registry, adapterKey, spAsm, "SpirePoker.Ui.PlayFx",
                        new string[] { "OnRunePlayed", "OnCardPlayed", "Play", "Rune116", "OnAttack", "MeteorBounce", "CometFall" },
                        new int[] { 3, 4, 5, 8, 2, 5, 2 }, preFx, finFx, applied)) degraded = true;

                    if (!PatchStaticMethodsExactArgs(registry, adapterKey, spAsm, "SpirePoker.Ui.AwakenFx",
                        new string[] { "Reveal", "Pulse" },
                        new int[] { 3, 3 }, preFx, finFx, applied)) degraded = true;

                    if (!PatchStaticMethodsExactArgs(registry, spAsm, adapterKey, "SpirePoker.Ui.AwakenQ",
                        new string[] { "PlayBirth", "Strike" },
                        new int[] { 4, 3 }, preFx, finFx, applied)) degraded = true;

                    if (!PatchStaticMethodsExactArgs(registry, spAsm, adapterKey, "SpirePoker.Ui.StarDeathFx",
                        new string[] { "OnPlay", "Start" },
                        new int[] { 1, 3 }, preFx, finFx, applied)) degraded = true;

                    if (!PatchStaticMethodsExactArgs(registry, spAsm, adapterKey, "SpirePoker.Ui.SilhouetteMask",
                        new string[] { "Attach", "Borrow", "Measure", "Lowest", "Tick" },
                        new int[] { 8, 3, 1, 2, 0 }, preFx, finFx, applied)) degraded = true;
                }

                return degraded ? AdapterInstallResult.Degraded : AdapterInstallResult.Completed;
            });

            if (ok) {
                if (pendingTickTranspile) _tickTranspiled = true;
                if (pendingAfterReload) _afterReloadHooked = true;
                _throttleCommitted = true;
                registry.MarkModAssemblyBound("SpirePoker", spAsm);
                bool warmBound = allowWarmup && SpirePokerVfxWarmup.TryBindSpirePokerNative(spAsm, registry);
                if (CompatConfig.EnableSpirePokerFxWarmup && !warmBound) {
                    string reason = allowWarmup ? "Native bridge or activity tracking unavailable" : "Late assembly load; preload/save activities may already be in flight";
                    registry.Record(adapterKey, "SpirePoker.Ui.Native[FxWarmup]", HookInstallStatus.Unsupported, reason);
                }
                GD.Print("[Sts2PerfCompatFix] SpirePoker adapter installed (status=" + registry.GetAdapterState(adapterKey) + ", cardSignals=" + VanillaTelemetryAdapter.CardSignalsReady + ", fxWarmBound=" + warmBound + ").");
            } else {
                _tickTranspiled = false;
                _afterReloadHooked = false;
                _throttleCommitted = false;
                _cardFramesTickTimingDepth = 0;
            }
        }

        private static bool PatchStaticMethodsExactArgs(
            PatchRegistry registry,
            string adapterKey,
            Assembly asm,
            string typeName,
            string[] names,
            int[] argCounts,
            MethodInfo pre,
            MethodInfo fin,
            List<AppliedHarmonyPatch> applied
        ) {
            return PatchStaticMethodsExactArgs(registry, asm, adapterKey, typeName, names, argCounts, pre, fin, applied);
        }

        private static bool PatchStaticMethodsExactArgs(
            PatchRegistry registry,
            Assembly asm,
            string adapterKey,
            string typeName,
            string[] names,
            int[] argCounts,
            MethodInfo pre,
            MethodInfo fin,
            List<AppliedHarmonyPatch> applied
        ) {
            Type t = asm.GetType(typeName, false);
            if (t == null) {
                registry.Record(adapterKey, typeName, HookInstallStatus.Unsupported, "Type missing");
                return false;
            }
            bool allOk = true;
            MethodInfo[] declared = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
            for (int i = 0; i < names.Length; i++) {
                MethodInfo match = null;
                bool ambiguous = false;
                for (int j = 0; j < declared.Length; j++) {
                    MethodInfo m = declared[j];
                    if (!m.IsAbstract && !m.IsGenericMethodDefinition && m.Name == names[i] && m.GetParameters().Length == argCounts[i]) {
                        if (match != null) { ambiguous = true; break; }
                        match = m;
                    }
                }
                if (ambiguous || match == null) {
                    registry.Record(adapterKey, t.Name + "." + names[i] + "(argc=" + argCounts[i] + ")", HookInstallStatus.Unsupported, ambiguous ? "Ambiguous overload" : "Method signature missing");
                    allOk = false;
                } else if (!registry.TryPatch(adapterKey, t.Name + "." + names[i] + "(argc=" + argCounts[i] + ")", match, pre, null, fin, applied)) {
                    allOk = false;
                }
            }
            return allOk;
        }

        private static void OnCardDirtySignal() {
            DirtyState.MarkDirty();
        }

        private static void BeforeCardFramesTick(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref _cardFramesTickTimingDepth, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerCardFramesTick(ref CallScope __state, Exception __exception) {
            long elapsed, unusedAlloc;
            if (DepthTracker.ExitInFinalizer(ref __state, ref _cardFramesTickTimingDepth, false, out elapsed, out unusedAlloc)) {
                Diagnostics.AccSpireTickTicks += elapsed;
            }
            return __exception;
        }

        private static IEnumerable<CodeInstruction> CardFramesTickTranspiler(IEnumerable<CodeInstruction> instructions) {
            MethodInfo mFindChildren = typeof(Node).GetMethod(
                "FindChildren",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new Type[] { typeof(string), typeof(string), typeof(bool), typeof(bool) },
                null
            );
            MethodInfo mBridge = typeof(SpirePokerScanBridge).GetMethod(
                "ThrottledFindChildren",
                BindingFlags.Public | BindingFlags.Static
            );
            return RewriteFindChildrenCalls(instructions, mFindChildren, mBridge, true);
        }

        internal static IEnumerable<CodeInstruction> RewriteFindChildrenCalls(
            IEnumerable<CodeInstruction> instructions,
            MethodInfo expectedTarget,
            MethodInfo replacement
        ) {
            return RewriteFindChildrenCalls(instructions, expectedTarget, replacement, false);
        }

        internal static IEnumerable<CodeInstruction> RewriteFindChildrenCalls(
            IEnumerable<CodeInstruction> instructions,
            MethodInfo expectedTarget,
            MethodInfo replacement,
            bool requireImmediateGetEnumerator
        ) {
            if (instructions == null) throw new ArgumentNullException("instructions");
            if (expectedTarget == null) throw new ArgumentNullException("expectedTarget");
            if (replacement == null) throw new ArgumentNullException("replacement");

            List<CodeInstruction> list = new List<CodeInstruction>(instructions);
            int matchCount = 0;
            int matchIndex = -1;
            for (int i = 0; i < list.Count; i++) {
                CodeInstruction ci = list[i];
                if ((ci.opcode == OpCodes.Callvirt || ci.opcode == OpCodes.Call) && object.Equals(ci.operand, expectedTarget)) {
                    matchCount++;
                    matchIndex = i;
                }
            }
            if (matchCount != 1) {
                throw new InvalidOperationException(
                    "Expected exact 1 call to " + expectedTarget.DeclaringType.Name + "." + expectedTarget.Name + ", found " + matchCount
                );
            }

            if (requireImmediateGetEnumerator) {
                int nextIdx = matchIndex + 1;
                while (nextIdx < list.Count && list[nextIdx].opcode == OpCodes.Nop && list[nextIdx].labels.Count == 0) {
                    nextIdx++;
                }
                if (nextIdx >= list.Count || !IsImmediateGetEnumeratorInstruction(list[nextIdx], expectedTarget.ReturnType)) {
                    throw new InvalidOperationException(
                        "Expected immediate read-only GetEnumerator() consumer after " + expectedTarget.DeclaringType.Name + "." + expectedTarget.Name
                    );
                }
            }

            CodeInstruction orig = list[matchIndex];
            CodeInstruction rewritten = new CodeInstruction(OpCodes.Call, replacement);
            rewritten.labels.AddRange(orig.labels);
            rewritten.blocks.AddRange(orig.blocks);
            list[matchIndex] = rewritten;
            return list;
        }

        private static bool IsImmediateGetEnumeratorInstruction(CodeInstruction ci, Type collectionType) {
            if (ci == null || ci.labels.Count != 0) return false;
            if (ci.opcode != OpCodes.Callvirt && ci.opcode != OpCodes.Call) return false;
            MethodInfo gm = ci.operand as MethodInfo;
            if (gm == null || gm.IsStatic || gm.Name != "GetEnumerator" || gm.GetParameters().Length != 0) return false;
            if (collectionType != null && gm.DeclaringType != null && !gm.DeclaringType.IsAssignableFrom(collectionType)) {
                return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static Godot.Collections.Array<Node> ExecuteThrottledFindChildren(
            Node target,
            string pattern,
            string type,
            bool recursive,
            bool owned
        ) {
            bool onMain = Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId;
            bool canThrottle = _throttleCommitted &&
                               VanillaTelemetryAdapter.CardSignalsReady &&
                               _afterReloadHooked &&
                               onMain &&
                               !Diagnostics.IsShuttingDown &&
                               !SkipEmptyNodesCache.IsFaulted &&
                               target != null &&
                               pattern == "*" &&
                               type == "NCard";

            long capturedSeq = 0L;
            if (canThrottle) {
                if (DirtyState.TrySkipFallbackScan(Stopwatch.GetTimestamp(), out capturedSeq)) {
                    Godot.Collections.Array<Node> cachedEmpty;
                    if (SkipEmptyNodesCache.TryGetReusable(out cachedEmpty)) {
                        return cachedEmpty;
                    }
                    // Conservative fallback: skip cache unavailable or lifecycle invalid -> run normal FindChildren.
                }
            }

            bool trackTiming = onMain && CompatConfig.EnableBasicDiagnostics;
            long startTicks = trackTiming ? Stopwatch.GetTimestamp() : 0L;
            bool succeeded = false;
            try {
                Godot.Collections.Array<Node> result = target.FindChildren(pattern, type, recursive, owned);
                succeeded = true;
                return result;
            } finally {
                if (canThrottle) {
                    DirtyState.CompleteFallbackScan(capturedSeq, Stopwatch.GetTimestamp(), succeeded);
                }
                if (trackTiming) {
                    long dt = Stopwatch.GetTimestamp() - startTicks;
                    if (dt > 0L) {
                        Diagnostics.AccFindChTicks += dt;
                        Diagnostics.AccFindChCount++;
                        if (dt * Diagnostics.TicksToMs >= 2.0) {
                            Diagnostics.LastSlowFind = (type ?? "*") + ":" + (pattern ?? "*");
                        }
                    }
                }
            }
        }

        private static void BeforeTimedSimple(out CallScope __state) {
            __state = DepthTracker.EnterSimpleMainThread(Diagnostics.MainThreadId);
        }

        private static Exception FinalizerUiDriverPump(ref CallScope __state, Exception __exception) {
            long dt;
            if (DepthTracker.ExitSimple(ref __state, true, Diagnostics.MainThreadId, out dt)) {
                Diagnostics.AccSpirePumpTicks += dt;
            }
            return __exception;
        }

        private static void BeforeSpireFx(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref Diagnostics.DepthSpireFx, Diagnostics.MainThreadId, true);
        }

        private static Exception FinalizerSpireFx(ref CallScope __state, MethodBase __originalMethod, Exception __exception) {
            bool wasEntered = __state.Entered;
            long dt, dAlloc;
            bool isTop = DepthTracker.ExitInFinalizer(ref __state, ref Diagnostics.DepthSpireFx, true, out dt, out dAlloc);
            if (wasEntered && Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                Diagnostics.AccSpireFxCount++;
            }
            if (isTop) {
                Diagnostics.AccSpireFxTicks += dt;
                Diagnostics.AccSpireFxAllocBytes += dAlloc;
                if (dt * Diagnostics.TicksToMs >= 5.0 && __originalMethod != null && __originalMethod.DeclaringType != null) {
                    Diagnostics.LastSlowSpireFx = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name;
                }
            }
            return __exception;
        }
    }
}
