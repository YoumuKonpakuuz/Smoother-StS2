using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Runs;

namespace Sts2PerfCompatFix {
    internal struct RunExternalPortraitStats {
        public string StatusTag;
        public string PacksTag;
        public long RunLaunchCount;
        public long RunCleanUpCount;
        public long SkippedNonVerifiedCount;
        public long SkippedClaimedByOtherCount;
        public RunPortraitWarmupSnapshot Warmup;
    }

    internal enum PortraitPatchKind {
        Prefix = 0,
        Postfix = 1,
        Transpiler = 2,
        Finalizer = 3
    }

    internal struct PortraitPatchDescriptor {
        public PortraitPatchKind Kind;
        public string AssemblyName;
        public string DeclaringTypeFullName;
        public string MethodName;
        public string ReturnTypeFullName;
        public int ParameterCount;
    }

    internal static class RunExternalPortraitGuard {
        internal sealed class VerifiedPackSpec {
            public readonly string AssemblyName;
            public readonly string ShortTag;
            public readonly string ExpectedPrefix;

            public VerifiedPackSpec(string assemblyName, string shortTag, string expectedPrefix) {
                AssemblyName = assemblyName;
                ShortTag = shortTag;
                ExpectedPrefix = expectedPrefix;
            }
        }

        internal static readonly VerifiedPackSpec[] VerifiedPacks = new VerifiedPackSpec[] {
            new VerifiedPackSpec("AnimeWaifuSilent", "AWS", "res://AnimeWaifuSilent/card_portraits/"),
            new VerifiedPackSpec("NecrobinderFemPortraits", "NFP", "res://NecrobinderFemPortraits/card_portraits/")
        };

        public static List<string> ResolveActiveVerifiedPrefixes(out string packsTag) {
            List<string> prefixes = new List<string>(2);
            List<string> tags = new List<string>(2);
            Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();

            for (int i = 0; i < VerifiedPacks.Length; i++) {
                VerifiedPackSpec spec = VerifiedPacks[i];
                Assembly found = null;
                for (int a = 0; a < loaded.Length; a++) {
                    Assembly asm = loaded[a];
                    if (asm == null) continue;
                    string n = null;
                    try { n = asm.GetName().Name; } catch {}
                    if (string.Equals(n, spec.AssemblyName, StringComparison.OrdinalIgnoreCase)) {
                        found = asm;
                        break;
                    }
                }
                if (found == null) continue;

                // Confirm CardPortraitsCore.ModContext.PortraitRoot matches our verified expectation.
                string actualRoot;
                if (!TryReadCardPortraitsCoreRoot(found, out actualRoot)) {
                    continue;
                }
                if (!string.Equals(actualRoot, spec.ExpectedPrefix, StringComparison.OrdinalIgnoreCase)) {
                    continue;
                }

                prefixes.Add(spec.ExpectedPrefix);
                tags.Add(spec.ShortTag);
            }

            packsTag = tags.Count == 0 ? "none" : string.Join("+", tags.ToArray());
            return prefixes;
        }

        private static bool TryReadCardPortraitsCoreRoot(Assembly asm, out string root) {
            root = null;
            try {
                Type mc = asm.GetType("CardPortraitsCore.ModContext", false);
                if (mc == null) return false;
                PropertyInfo pDesc = mc.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (pDesc != null && pDesc.GetValue(null, null) == null) {
                    return false;
                }
                PropertyInfo pRoot = mc.GetProperty("PortraitRoot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (pRoot == null) return false;
                root = pRoot.GetValue(null, null) as string;
                return !string.IsNullOrEmpty(root);
            } catch {
                return false;
            }
        }

        public static bool IsAllowedPathPrefix(string path, IReadOnlyList<string> allowedPrefixes) {
            if (string.IsNullOrEmpty(path) || allowedPrefixes == null || allowedPrefixes.Count == 0) return false;
            if (path.StartsWith("res://images/atlases/", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = 0; i < allowedPrefixes.Count; i++) {
                string pfx = allowedPrefixes[i];
                if (!string.IsNullOrEmpty(pfx) && path.StartsWith(pfx, StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }
            return false;
        }

        public static bool EvaluatePatchDescriptors(
            IReadOnlyList<PortraitPatchDescriptor> portraitPathPatches,
            IReadOnlyList<PortraitPatchDescriptor> portraitGetterPatches,
            out bool hasCznCorePatch,
            out string failReason
        ) {
            hasCznCorePatch = false;
            failReason = null;

            if (portraitPathPatches != null) {
                for (int i = 0; i < portraitPathPatches.Count; i++) {
                    PortraitPatchDescriptor d = portraitPathPatches[i];
                    if (!IsVerifiedPortraitPathPatch(d)) {
                        failReason = "UnknownPortraitPathPatch:" + FormatDescriptor(d);
                        return false;
                    }
                }
            }

            if (portraitGetterPatches != null) {
                for (int i = 0; i < portraitGetterPatches.Count; i++) {
                    PortraitPatchDescriptor d = portraitGetterPatches[i];
                    bool isCzn;
                    if (!IsVerifiedPortraitGetterPatch(d, out isCzn)) {
                        failReason = "UnknownPortraitGetterPatch:" + FormatDescriptor(d);
                        return false;
                    }
                    if (isCzn) {
                        hasCznCorePatch = true;
                    }
                }
            }

            return true;
        }

        private static string FormatDescriptor(PortraitPatchDescriptor d) {
            return d.Kind.ToString() + ":" + (d.AssemblyName ?? "?") + ":" + (d.DeclaringTypeFullName ?? "?") + "." + (d.MethodName ?? "?") + "/" + d.ParameterCount + "->" + (d.ReturnTypeFullName ?? "?");
        }

        private static bool MatchesExactPatch(
            PortraitPatchDescriptor d,
            PortraitPatchKind kind,
            string typeName,
            string methodName,
            string returnTypeFullName,
            int parameterCount
        ) {
            return d.Kind == kind &&
                   string.Equals(d.DeclaringTypeFullName, typeName, StringComparison.Ordinal) &&
                   string.Equals(d.MethodName, methodName, StringComparison.Ordinal) &&
                   string.Equals(d.ReturnTypeFullName, returnTypeFullName, StringComparison.Ordinal) &&
                   d.ParameterCount == parameterCount;
        }

        private static bool IsVerifiedPortraitPathPatch(PortraitPatchDescriptor d) {
            if (string.Equals(d.AssemblyName, "Sts2PerfCompatFix", StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
            if (string.Equals(d.AssemblyName, "BaseLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "BaseLib.Abstracts.CustomCardPortraitPath", "UseAltTexture", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "MomoLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "MomoLib.Abstracts.MomoCardModel+CustomCardPortraitPath", "Prefix", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "AnimeWaifuSilent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.AssemblyName, "NecrobinderFemPortraits", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Postfix, "CardPortraitsCore.CardPortraitPathReplacementPatch", "Postfix", "System.Void", 2);
            }
            return false;
        }

        private static bool IsVerifiedPortraitGetterPatch(PortraitPatchDescriptor d, out bool isCznCore) {
            isCznCore = false;
            if (string.Equals(d.AssemblyName, "Sts2PerfCompatFix", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "Sts2PerfCompatFix.SharedPreloadAndCombatHooks", "BeforePortraitGetter", "System.Void", 1) ||
                       MatchesExactPatch(d, PortraitPatchKind.Finalizer, "Sts2PerfCompatFix.SharedPreloadAndCombatHooks", "FinalizerPortraitGetter", "System.Exception", 2);
            }
            if (string.Equals(d.AssemblyName, "BaseLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "BaseLib.Abstracts.CustomCardPortrait", "UseAltTexture", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "MomoLib", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Prefix, "MomoLib.Abstracts.MomoCardModel+CustomCardPortrait", "Prefix", "System.Boolean", 2);
            }
            if (string.Equals(d.AssemblyName, "AnimeWaifuSilent", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.AssemblyName, "NecrobinderFemPortraits", StringComparison.OrdinalIgnoreCase)) {
                return MatchesExactPatch(d, PortraitPatchKind.Postfix, "CardPortraitsCore.CardPortraitReplacementPatch", "Postfix", "System.Void", 2);
            }
            if (string.Equals(d.AssemblyName, "CznCore", StringComparison.OrdinalIgnoreCase)) {
                if (MatchesExactPatch(d, PortraitPatchKind.Prefix, "CznCore.Presentation.BundledSkinCardArtService+ModelPortraitPatch", "Prefix", "System.Boolean", 2)) {
                    isCznCore = true;
                    return true;
                }
                return false;
            }
            return false;
        }

        public static bool IsVanillaCardModelType(CardModel card) {
            if (card == null) return false;
            Type cardType = card.GetType();
            if (cardType.Assembly != typeof(CardModel).Assembly) {
                return false;
            }
            for (Type t = cardType; t != null; t = t.BaseType) {
                if (string.Equals(t.FullName, "BaseLib.Abstracts.CustomCardModel", StringComparison.Ordinal) ||
                    string.Equals(t.FullName, "MomoLib.Abstracts.MomoCardModel", StringComparison.Ordinal)) {
                    return false;
                }
            }
            return true;
        }

        public static bool AuditRuntimePortraitHooks(out Func<CardModel, bool> isClaimedByCznCore, out string failReason) {
            isClaimedByCznCore = null;
            failReason = null;

            MethodInfo mPath = typeof(CardModel).GetMethod("get_PortraitPath", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            MethodInfo mPort = typeof(CardModel).GetMethod("get_Portrait", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (mPath == null || mPort == null) {
                failReason = "MissingCardModelPortraitProperty";
                return false;
            }

            List<PortraitPatchDescriptor> pathPatches = CollectDescriptors(mPath);
            List<PortraitPatchDescriptor> portPatches = CollectDescriptors(mPort);

            bool hasCznCore;
            if (!EvaluatePatchDescriptors(pathPatches, portPatches, out hasCznCore, out failReason)) {
                return false;
            }

            if (hasCznCore) {
                if (!TryBindCznCoreClaimChecker(out isClaimedByCznCore)) {
                    failReason = "CznCoreClaimCheckerBindFailed";
                    return false;
                }
            }
            return true;
        }

        private static List<PortraitPatchDescriptor> CollectDescriptors(MethodInfo method) {
            List<PortraitPatchDescriptor> list = new List<PortraitPatchDescriptor>(4);
            Patches info = Harmony.GetPatchInfo(method);
            if (info == null) return list;
            AppendPatchList(info.Prefixes, PortraitPatchKind.Prefix, list);
            AppendPatchList(info.Postfixes, PortraitPatchKind.Postfix, list);
            AppendPatchList(info.Transpilers, PortraitPatchKind.Transpiler, list);
            AppendPatchList(info.Finalizers, PortraitPatchKind.Finalizer, list);
            return list;
        }

        private static void AppendPatchList(IList<Patch> patches, PortraitPatchKind kind, List<PortraitPatchDescriptor> dest) {
            if (patches == null) return;
            for (int i = 0; i < patches.Count; i++) {
                Patch p = patches[i];
                if (p == null || p.PatchMethod == null || p.PatchMethod.DeclaringType == null) continue;
                string asmName = null;
                try { asmName = p.PatchMethod.DeclaringType.Assembly.GetName().Name; } catch {}
                string retName = p.PatchMethod.ReturnType != null ? p.PatchMethod.ReturnType.FullName : null;
                ParameterInfo[] parms = p.PatchMethod.GetParameters();
                dest.Add(new PortraitPatchDescriptor {
                    Kind = kind,
                    AssemblyName = asmName,
                    DeclaringTypeFullName = p.PatchMethod.DeclaringType.FullName,
                    MethodName = p.PatchMethod.Name,
                    ReturnTypeFullName = retName,
                    ParameterCount = parms != null ? parms.Length : 0
                });
            }
        }

        private static bool TryBindCznCoreClaimChecker(out Func<CardModel, bool> checker) {
            checker = null;
            try {
                Assembly[] loaded = AppDomain.CurrentDomain.GetAssemblies();
                Assembly cznAsm = null;
                for (int i = 0; i < loaded.Length; i++) {
                    string n = null;
                    try { n = loaded[i].GetName().Name; } catch {}
                    if (string.Equals(n, "CznCore", StringComparison.OrdinalIgnoreCase)) {
                        cznAsm = loaded[i];
                        break;
                    }
                }
                if (cznAsm == null) return false;

                Type svcType = cznAsm.GetType("CznCore.Presentation.BundledSkinCardArtService", false);
                if (svcType == null) return false;

                FieldInfo fSnapshot = svcType.GetField("_snapshot", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                MethodInfo mResolve = svcType.GetMethod("Resolve", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (fSnapshot == null || mResolve == null) return false;

                ParameterInfo[] rParams = mResolve.GetParameters();
                if (rParams.Length != 2 || rParams[1].ParameterType != typeof(string)) return false;

                checker = delegate(CardModel card) {
                    if (card == null) return false;
                    object snap = fSnapshot.GetValue(null);
                    if (snap == null) return false;
                    Type t = card.GetType();
                    string cardId = t.FullName ?? t.Name;
                    object owner = mResolve.Invoke(null, new object[] { snap, cardId });
                    return owner != null;
                };
                return true;
            } catch {
                return false;
            }
        }
    }

    internal static class RunExternalPortraitWarmupAdapter {
        private static bool _installAttempted;
        private static bool _installed;
        private static string _statusTag = "NotInstalled";
        private static string _packsTag = "none";
        private static long _runLaunchCount;
        private static long _runCleanUpCount;
        private static long _skippedNonVerifiedCount;
        private static long _skippedClaimedByOtherCount;

        public static void TryInstall(PatchRegistry registry) {
            if (!CompatConfig.EnableRunExternalPortraitWarmup || registry == null) return;
            if (_installAttempted) return;
            _installAttempted = true;

            string adapterKey = PatchRegistry.BuildModuleKey("RunExternalPortraitWarmup", typeof(RunManager).Assembly);
            if (registry.IsAdapterCompleted(adapterKey)) {
                _installed = true;
                _statusTag = "Active(Reused)";
                return;
            }

            if (!WarmupActivityGate.EnsureInstalled(registry)) {
                _statusTag = "Failed(WarmupActivityGate)";
                SharedVisualPreloadManager.MarkDisabledByRunHookFailure("WarmupActivityGateFailed");
                return;
            }

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                string err;
                MethodInfo mLaunch = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(RunManager),
                    "Launch",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(RunState),
                    Type.EmptyTypes,
                    out err
                );
                if (mLaunch == null) {
                    registry.Record(adapterKey, "RunManager.Launch()", HookInstallStatus.Unsupported, err ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo postLaunch = typeof(RunExternalPortraitWarmupAdapter).GetMethod("AfterRunLaunch", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "RunManager.Launch()[B1]", mLaunch, false, typeof(RunState), Type.EmptyTypes, null, postLaunch, null, applied)) {
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mCleanUp = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(RunManager),
                    "CleanUp",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(void),
                    new Type[] { typeof(bool) },
                    out err
                );
                if (mCleanUp == null) {
                    registry.Record(adapterKey, "RunManager.CleanUp(bool)", HookInstallStatus.Unsupported, err ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo postClean = typeof(RunExternalPortraitWarmupAdapter).GetMethod("AfterRunCleanUp", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "RunManager.CleanUp(bool)[B1]", mCleanUp, false, typeof(void), new Type[] { typeof(bool) }, null, postClean, null, applied)) {
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mMenu = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(NGame),
                    "ReturnToMainMenu",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(Task),
                    Type.EmptyTypes,
                    out err
                );
                if (mMenu == null) {
                    registry.Record(adapterKey, "NGame.ReturnToMainMenu()", HookInstallStatus.Unsupported, err ?? "Not found");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo preMenu = typeof(RunExternalPortraitWarmupAdapter).GetMethod("BeforeReturnToMainMenu", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "NGame.ReturnToMainMenu()[B1]", mMenu, false, typeof(Task), Type.EmptyTypes, preMenu, null, null, applied)) {
                    return AdapterInstallResult.Failed;
                }

                return AdapterInstallResult.Completed;
            });

            if (ok) {
                _installed = true;
                _statusTag = "Active(Armed)";
            } else {
                _installed = false;
                _statusTag = "Failed(Hooks)";
                SharedVisualPreloadManager.MarkDisabledByRunHookFailure("LifecycleHooksFailed");
            }
        }

        private static void AfterRunLaunch(RunState __result) {
            if (__result == null) return;
            SharedVisualPreloadManager.OnRunLaunched(__result);
        }

        private static void AfterRunCleanUp() {
            _runCleanUpCount++;
            SharedVisualPreloadManager.OnRunCleanedUp("RunCleanUp");
        }

        private static void BeforeReturnToMainMenu() {
            SharedVisualPreloadManager.OnRunCleanedUp("ReturnToMainMenu");
        }

        internal static void OnRunLaunched(RunState state, SharedVisualPreloadCoordinator coordinator) {
            if (state == null || coordinator == null) return;
            _runLaunchCount++;

            string packsTag;
            List<string> prefixes = RunExternalPortraitGuard.ResolveActiveVerifiedPrefixes(out packsTag);
            _packsTag = packsTag;
            if (prefixes.Count == 0) {
                _statusTag = "Active(NoVerifiedPacks)";
                return;
            }

            Func<CardModel, bool> isClaimedByCznCore;
            string guardFailReason;
            if (!RunExternalPortraitGuard.AuditRuntimePortraitHooks(out isClaimedByCznCore, out guardFailReason)) {
                _statusTag = "Skipped(" + (guardFailReason ?? "UnknownPatch") + ")";
                GD.PushWarning("[Sts2PerfCompatFix] RunExternalPortraitWarmup skipped on launch: " + _statusTag);
                return;
            }

            WarmupActivityGate.TrackRunPortraitActivities = true;
            _statusTag = "Active(" + _packsTag + ")";

            IReadOnlyList<Player> players = null;
            try { players = state.Players; } catch {}
            if (players == null || players.Count == 0) return;

            bool isMultiplayer = players.Count > 1;

            // Priority 1: Players' current decks first so opening hand & early draw piles warm first.
            for (int p = 0; p < players.Count; p++) {
                Player player = players[p];
                if (player == null) continue;
                try {
                    if (player.Deck != null && player.Deck.Cards != null) {
                        IReadOnlyList<CardModel> deckCards = player.Deck.Cards;
                        for (int i = 0; i < deckCards.Count; i++) {
                            TryEnqueueIfVerifiedExternalPortrait(deckCards[i], prefixes, isClaimedByCznCore, coordinator, true);
                        }
                    }
                } catch {}
            }

            // Priority 2: Character card pools (covers rewards, shops, discovery, and generated cards).
            for (int p = 0; p < players.Count; p++) {
                Player player = players[p];
                if (player == null || player.Character == null || player.Character.CardPool == null) continue;
                try {
                    foreach (CardModel card in player.Character.CardPool.AllCards) {
                        if (!isMultiplayer && card != null && card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly) {
                            continue;
                        }
                        TryEnqueueIfVerifiedExternalPortrait(card, prefixes, isClaimedByCznCore, coordinator, false);
                    }
                } catch {}
            }

            // Priority 3: Shared card pools (captures curses/colorless/status replacements inside verified packs, e.g. AscendersBane/Apparition).
            try {
                foreach (CardPoolModel pool in ModelDb.AllSharedCardPools) {
                    if (pool == null) continue;
                    foreach (CardModel card in pool.AllCards) {
                        if (!isMultiplayer && card != null && card.MultiplayerConstraint == CardMultiplayerConstraint.MultiplayerOnly) {
                            continue;
                        }
                        TryEnqueueIfVerifiedExternalPortrait(card, prefixes, isClaimedByCznCore, coordinator, false);
                    }
                }
            } catch {}
        }

        private static void TryEnqueueIfVerifiedExternalPortrait(
            CardModel card,
            IReadOnlyList<string> verifiedPrefixes,
            Func<CardModel, bool> isClaimedByCznCore,
            SharedVisualPreloadCoordinator coordinator,
            bool highPriority
        ) {
            if (card == null) return;
            if (!RunExternalPortraitGuard.IsVanillaCardModelType(card)) {
                _skippedNonVerifiedCount++;
                return;
            }
            try {
                if (isClaimedByCznCore != null && isClaimedByCznCore(card)) {
                    _skippedClaimedByOtherCount++;
                    return;
                }
            } catch {
                // Fail-closed per candidate on unexpected external mod error.
                _skippedClaimedByOtherCount++;
                return;
            }

            string path = null;
            try { path = card.PortraitPath; } catch {}
            if (!RunExternalPortraitGuard.IsAllowedPathPrefix(path, verifiedPrefixes)) {
                _skippedNonVerifiedCount++;
                return;
            }
            coordinator.EnqueueCandidate(path, PreloadRetentionScope.RunExternalPortrait, highPriority);
        }

        public static RunExternalPortraitStats GetStatsSnapshot() {
            RunExternalPortraitStats stats = new RunExternalPortraitStats();
            stats.StatusTag = _installed
                ? (SharedVisualPreloadManager.DisabledByRunHookFailure ? ("Disabled(" + (SharedVisualPreloadManager.RunHookFailureReason ?? "HookFail") + ")") : _statusTag)
                : _statusTag;
            stats.PacksTag = _packsTag ?? "none";
            stats.RunLaunchCount = _runLaunchCount;
            stats.RunCleanUpCount = _runCleanUpCount;
            stats.SkippedNonVerifiedCount = _skippedNonVerifiedCount;
            stats.SkippedClaimedByOtherCount = _skippedClaimedByOtherCount;
            stats.Warmup = SharedVisualPreloadManager.GetRunSnapshot();
            return stats;
        }
    }
}
