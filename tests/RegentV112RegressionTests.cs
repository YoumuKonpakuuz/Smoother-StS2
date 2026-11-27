using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Cards;

namespace Sts2PerfCompatFix.Tests {
    internal static class RegentV112RegressionTests {
        private static void Assert(bool cond, string msg) {
            if (!cond) {
                throw new Exception("Assertion failed: " + msg);
            }
        }

        private sealed class FakePortraitAccessor : IRegentPortraitTestAccessor {
            public object GetModel(object cardNode) {
                FakeRegentV112Ns.FakeNCard c = cardNode as FakeRegentV112Ns.FakeNCard;
                return c != null ? c.Model : null;
            }
            public ulong GetCardInstanceId(object cardNode) {
                FakeRegentV112Ns.FakeNCard c = cardNode as FakeRegentV112Ns.FakeNCard;
                return c != null ? c.InstanceId : 0UL;
            }
            public int GetLogicalCardKey(object modelObj) {
                return RuntimeHelpers.GetHashCode(modelObj);
            }
            public void GetPortraitRects(object cardNode, out object portraitRect, out object ancientPortraitRect) {
                FakeRegentV112Ns.FakeNCard c = cardNode as FakeRegentV112Ns.FakeNCard;
                portraitRect = c != null ? c._portrait : null;
                ancientPortraitRect = c != null ? c._ancientPortrait : null;
            }
            public object GetRectTexture(object rectObj) {
                if (rectObj != null && !FakeRegentV112Ns.Harness.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect");
                FakeRegentV112Ns.FakeTextureRect r = rectObj as FakeRegentV112Ns.FakeTextureRect;
                return r != null ? r.Texture : null;
            }
            public void SetRectTexture(object rectObj, object textureObj) {
                if (rectObj != null && !FakeRegentV112Ns.Harness.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect");
                FakeRegentV112Ns.FakeTextureRect r = rectObj as FakeRegentV112Ns.FakeTextureRect;
                if (r != null) {
                    r.Texture = textureObj as FakeRegentV112Ns.FakeTexture;
                    Action<FakeRegentV112Ns.FakeTextureRect> cb = r.OnTextureAssigned;
                    if (cb != null) cb(r);
                }
            }
            public bool GetRectVisible(object rectObj) {
                if (rectObj != null && !FakeRegentV112Ns.Harness.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeControl");
                FakeRegentV112Ns.FakeControl r = rectObj as FakeRegentV112Ns.FakeControl;
                return r != null && r.Visible;
            }
            public void SetRectVisible(object rectObj, bool visible) {
                if (rectObj != null && !FakeRegentV112Ns.Harness.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeControl");
                FakeRegentV112Ns.FakeControl r = rectObj as FakeRegentV112Ns.FakeControl;
                if (r != null) r.Visible = visible;
            }
            public int GetRectStretchMode(object rectObj) {
                if (rectObj != null && !FakeRegentV112Ns.Harness.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect");
                FakeRegentV112Ns.FakeTextureRect r = rectObj as FakeRegentV112Ns.FakeTextureRect;
                return r != null ? r.StretchMode : 0;
            }
            public void SetRectStretchMode(object rectObj, int mode) {
                if (rectObj != null && !FakeRegentV112Ns.Harness.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect");
                FakeRegentV112Ns.FakeTextureRect r = rectObj as FakeRegentV112Ns.FakeTextureRect;
                if (r != null) r.StretchMode = mode;
            }
            public string ResolveCardId(object modelObj) {
                return FakeRegentV112Ns.CardReplacementRegistry.ResolveCardId(modelObj as FakeRegentV112Ns.FakeCardModel);
            }
            public bool TryResolveReplacementTexture(object modelObj, string cardId, ulong instanceId, int logicalCardKey, out object textureObj) {
                FakeRegentV112Ns.FakeTexture tex;
                bool ok = FakeRegentV112Ns.PortraitPatch.TryResolveReplacementTexture(modelObj as FakeRegentV112Ns.FakeCardModel, cardId, instanceId, logicalCardKey, out tex);
                textureObj = tex;
                return ok;
            }
            public bool HasAnimation(string cardId) {
                return FakeRegentV112Ns.AnimationReplacementRegistry.HasAnimation(cardId);
            }
            public void BindAnimation(string cardId, object rect1, object rect2) {
                FakeRegentV112Ns.AnimationReplacementRegistry.Bind(cardId, rect1 as FakeRegentV112Ns.FakeTextureRect, rect2 as FakeRegentV112Ns.FakeTextureRect);
            }
            public void UnbindAnimationTargets(object rect1, object rect2) {
                FakeRegentV112Ns.AnimationReplacementRegistry.UnbindTargets(rect1 as FakeRegentV112Ns.FakeTextureRect, rect2 as FakeRegentV112Ns.FakeTextureRect);
            }
            public void ApplyAnimationFrame(object sessionObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.ApplySessionObj(sessionObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession);
            }
            public IDictionary GetAnimSessions() {
                return FakeRegentV112Ns.AnimationReplacementRegistry.Sessions;
            }
            public object GetAnimSessionEntry(object sessionObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.Entry : null;
            }
            public string GetAnimSessionCardId(object sessionObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.CardId : null;
            }
            public int GetAnimSessionFrameIndex(object sessionObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.FrameIndex : 0;
            }
            public IList GetAnimSessionBindings(object sessionObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.Bindings : null;
            }
            public int GetAnimEntryFrameCount(object entryObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry e = entryObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry;
                return (e != null && e.Frames != null) ? e.Frames.Count : 0;
            }
            public string GetAnimFrameImage(object entryObj, int frameIndex) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry e = entryObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry;
                if (e == null || e.Frames == null || frameIndex < 0 || frameIndex >= e.Frames.Count) return null;
                return e.Frames[frameIndex].Image;
            }
            public object LoadAnimTexture(string path) {
                return FakeRegentV112Ns.AnimationReplacementRegistry.LoadTexture(path);
            }
            public object GetAnimBindingTarget(object bindingObj) {
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationBinding b = bindingObj as FakeRegentV112Ns.AnimationReplacementRegistry.AnimationBinding;
                return b != null ? b.Target : null;
            }
            public object CreateAnimBinding(ulong targetId, object targetRect) {
                return new FakeRegentV112Ns.AnimationReplacementRegistry.AnimationBinding {
                    TargetId = targetId,
                    Target = targetRect as FakeRegentV112Ns.FakeTextureRect
                };
            }
            public void UpdatePortraitBlurParams(object cardNode) {
                FakeRegentV112Ns.FakeNCard c = cardNode as FakeRegentV112Ns.FakeNCard;
                if (c != null) c.UpdateBlurCalls++;
            }
            public object ReadStateTexture(object portraitStateObj) {
                FakeRegentV112Ns.PortraitPatch.PortraitState st = portraitStateObj as FakeRegentV112Ns.PortraitPatch.PortraitState;
                return st != null ? st.Texture : null;
            }
            public int ReadStateStretchMode(object portraitStateObj) {
                FakeRegentV112Ns.PortraitPatch.PortraitState st = portraitStateObj as FakeRegentV112Ns.PortraitPatch.PortraitState;
                return st != null ? st.StretchMode : 0;
            }
            public void InvokeOriginalRemember(string cardId, object rectObj, object cacheObj) {
                FakeRegentV112Ns.PortraitPatch.InvokeRemember(cardId, rectObj as FakeRegentV112Ns.FakeTextureRect, cacheObj as Dictionary<string, FakeRegentV112Ns.PortraitPatch.PortraitState>);
            }
            public void InvokeOriginalRestore(string cardId, object rectObj, object cacheObj) {
                FakeRegentV112Ns.PortraitPatch.InvokeRestore(cardId, rectObj as FakeRegentV112Ns.FakeTextureRect, cacheObj as Dictionary<string, FakeRegentV112Ns.PortraitPatch.PortraitState>);
            }
            public void InvokeOriginalClearGenerated(string cardId, object rectObj, object cacheObj) {
                FakeRegentV112Ns.PortraitPatch.InvokeClearGen(cardId, rectObj as FakeRegentV112Ns.FakeTextureRect, cacheObj as Dictionary<string, FakeRegentV112Ns.PortraitPatch.PortraitState>);
            }
            public void InvokeOriginalApplyPortraitTexture(object rectObj, object texObj) {
                FakeRegentV112Ns.PortraitPatch.InvokeApplyTex(rectObj as FakeRegentV112Ns.FakeTextureRect, texObj as FakeRegentV112Ns.FakeTexture);
            }
        }

        private sealed class FakeFrameMaskAccessor : IRegentFrameMaskTestAccessor {
            public bool TryGetCustomFrameState(object cardNode, out IList<object> snapshots, out IList<object> surfaces) {
                return FakeRegentV112Ns.CustomFrameRuntime.TryGetStateForTest(cardNode as FakeRegentV112Ns.FakeNCard, out snapshots, out surfaces);
            }
            public void RemoveCustomFrameState(object cardNode) {
                FakeRegentV112Ns.CustomFrameRuntime.RemoveStateForTest(cardNode as FakeRegentV112Ns.FakeNCard);
            }
            public void RestoreSnapshotSafe(object snapshot, Func<object, bool> checkValidity, Action onDisposedSkip) {
                FakeRegentV112Ns.CustomFrameRuntime.Snapshot s = snapshot as FakeRegentV112Ns.CustomFrameRuntime.Snapshot;
                if (s == null || s.Control == null || !checkValidity(s.Control)) return;
                FakeRegentV112Ns.FakeTextureRect tr = s.Control as FakeRegentV112Ns.FakeTextureRect;
                if (tr != null) {
                    if (s.Texture != null && !checkValidity(s.Texture)) {
                        s.Texture = null;
                        if (onDisposedSkip != null) onDisposedSkip();
                    } else {
                        tr.Texture = s.Texture;
                    }
                    tr.ExpandMode = s.Expand;
                    tr.StretchMode = s.Stretch;
                }
                s.Control.Scale = s.Scale;
                s.Control.Visible = s.Visible;
                if (s.Material != null && !checkValidity(s.Material)) {
                    s.Material = null;
                    if (onDisposedSkip != null) onDisposedSkip();
                } else {
                    s.Control.Material = s.Material;
                }
            }
            public void FreeSurface(object surfaceNode) {
                FakeRegentV112Ns.FakeSurfaceNode sn = surfaceNode as FakeRegentV112Ns.FakeSurfaceNode;
                if (sn != null) sn.Freed = true;
            }
            public object FindPortraitCanvasGroup(object cardNode) {
                FakeRegentV112Ns.FakeNCard c = cardNode as FakeRegentV112Ns.FakeNCard;
                return c != null ? c.CanvasGroup : null;
            }
            public bool IsCardVisibilityHidden(object cardNode) {
                FakeRegentV112Ns.FakeNCard c = cardNode as FakeRegentV112Ns.FakeNCard;
                return c != null && c.VisibilityHidden;
            }
            public bool MaskResourceExists(string path) { return true; }
            public object LoadMaskMaterial(string path) {
                return FakeRegentV112Ns.FramePatch.MaskLoadResult;
            }
            public object ReadCanvasItemMaterial(object item) {
                FakeRegentV112Ns.FakeControl c = item as FakeRegentV112Ns.FakeControl;
                return c != null ? c.Material : null;
            }
            public void WriteCanvasItemMaterial(object item, object material) {
                FakeRegentV112Ns.FakeControl c = item as FakeRegentV112Ns.FakeControl;
                if (c != null) c.Material = material as FakeRegentV112Ns.FakeMaterial;
            }
            public bool TryGetMaskState(object cardNode, out object appliedMat, out object beforeMat) {
                return FakeRegentV112Ns.FramePatch.TryGetMaskForTest(cardNode as FakeRegentV112Ns.FakeNCard, out appliedMat, out beforeMat);
            }
            public void SetMaskState(object cardNode, object appliedMat, object beforeMat) {
                FakeRegentV112Ns.FramePatch.SetMaskForTest(cardNode as FakeRegentV112Ns.FakeNCard, appliedMat as FakeRegentV112Ns.FakeMaterial, beforeMat as FakeRegentV112Ns.FakeMaterial);
            }
            public void RemoveMaskState(object cardNode) {
                FakeRegentV112Ns.FramePatch.RemoveMaskForTest(cardNode as FakeRegentV112Ns.FakeNCard);
            }
        }

        public static void RunAll() {
            RegentCommon.SuppressGodotLogForTests = true;
            try {
                TestConfigIndependence();
                TestTextureCacheAndSafetyOnlyFallback();
                TestPortraitScopeLifecycleOwnershipAndAnimIsolation();
                TestPortraitDefaultsAndGuardForwarderLifecycle();
                TestCustomFrameAndMaskSafety();
                TestTextAndTinyCardScopeAndIsolation();
                TestRealLiveRegentAndTinyCardDlls();
            } finally {
                RegentCommon.SuppressGodotLogForTests = false;
                RegentCommon.ResetStatsForTests();
                RegentPortraitAdapter.ResetForTests();
                RegentFrameMaskSafetyAdapter.ResetForTests();
                RegentTextAndTinyCardAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestConfigIndependence() {
            CompatConfig.ResetDefaults();
            Assert(CompatConfig.EnableRegentResourceSafety && CompatConfig.EnableRegentPortraitSafety &&
                   CompatConfig.EnableRegentFrameMaskSafety && CompatConfig.EnableRegentTextureCacheSafety &&
                   CompatConfig.EnableRegentPortraitScope && CompatConfig.EnableRegentTextScope &&
                   CompatConfig.EnableRegentTinyCardScope,
                "All Regent safety & scope flags default ON");

            int applied, ignored;
            // Disabling EnableRegentFontLookup disables scope/perf opts but MUST keep ResourceSafety enabled!
            CompatConfig.ApplyConfigLines(new string[] { "EnableRegentFontLookup=false" }, out applied, out ignored);
            Assert(!CompatConfig.EnableRegentFontLookup && !CompatConfig.EnableRegentPortraitScope &&
                   !CompatConfig.EnableRegentTextScope && !CompatConfig.EnableRegentTinyCardScope,
                "EnableRegentFontLookup=false disables Regent scope features");
            Assert(CompatConfig.EnableRegentResourceSafety && CompatConfig.EnableRegentPortraitSafety &&
                   CompatConfig.EnableRegentFrameMaskSafety && CompatConfig.EnableRegentTextureCacheSafety,
                "ResourceSafety stays enabled independently when EnableRegentFontLookup=false");

            // Disabling EnableRegentResourceSafety independently shuts off safety while leaving scope ON
            CompatConfig.ApplyConfigLines(new string[] { "EnableRegentResourceSafety=false" }, out applied, out ignored);
            Assert(!CompatConfig.EnableRegentResourceSafety && !CompatConfig.EnableRegentPortraitSafety &&
                   !CompatConfig.EnableRegentFrameMaskSafety && !CompatConfig.EnableRegentTextureCacheSafety,
                "EnableRegentResourceSafety=false independently disables resource safety guards");
            Assert(CompatConfig.EnableRegentFontLookup && CompatConfig.EnableRegentPortraitScope,
                "Scope features stay active when ResourceSafety is turned off for diagnostics");

            // Per-subfeature diagnostic shutdown
            CompatConfig.ApplyConfigLines(new string[] {
                "EnableRegentPortraitScope=false",
                "EnableRegentTextScope=false",
                "EnableRegentTinyCardScope=false",
                "EnableRegentFrameMaskSafety=false"
            }, out applied, out ignored);
            Assert(!CompatConfig.EnableRegentPortraitScope && !CompatConfig.EnableRegentTextScope &&
                   !CompatConfig.EnableRegentTinyCardScope && !CompatConfig.EnableRegentFrameMaskSafety &&
                   CompatConfig.EnableRegentPortraitSafety,
                "Per-feature diagnostic subflags disable independently");
            CompatConfig.ResetDefaults();
        }

        private static void TestTextureCacheAndSafetyOnlyFallback() {
            Assembly testAsm = typeof(FakeRegentV112Ns.PortraitPatch).Assembly;
            string ns = typeof(FakeRegentV112Ns.PortraitPatch).Namespace;
            FakeRegentV112Ns.Harness.ResetAll(true);
            RegentCommon.ResetStatsForTests();
            RegentCommon.TestValidityOverride = FakeRegentV112Ns.Harness.IsFakeObjectValid;

            // Enable ResourceSafety ONLY, disable PortraitScope -> tests old-branch safety fallback!
            CompatConfig.ResetDefaults();
            int app, ign;
            CompatConfig.ApplyConfigLines(new string[] { "EnableRegentFontLookup=false" }, out app, out ign);
            RegentPortraitAdapter.ResetForTests();

            Harmony h = new Harmony("sts2perf.regent.safetyonly." + Guid.NewGuid().ToString("N"));
            try {
                PatchRegistry reg = new PatchRegistry(h);
                bool any = RegentPortraitAdapter.TryInstallInternal(
                    testAsm,
                    reg,
                    ns,
                    typeof(FakeRegentV112Ns.FakeNCard),
                    typeof(FakeRegentV112Ns.FakeTextureRect),
                    typeof(FakeRegentV112Ns.FakeTexture),
                    null,
                    new FakePortraitAccessor(),
                    Thread.CurrentThread.ManagedThreadId
                );
                Assert(any, "Safety adapters install even when EnableRegentFontLookup=false");
                RegentTextureCacheSafetyStats cs = RegentPortraitAdapter.GetCacheSafetyStatsSnapshot();
                RegentPortraitSafetyStats ps = RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot();
                RegentPortraitScopeStats ss = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                Assert(cs.Installed && ps.Installed && !ss.Installed && ss.StatusTag == "Disabled",
                    "Cache & Portrait safety active while PortraitScope Disabled (cs=" + cs.StatusTag + " reason=" + cs.FailureReason + ", ps=" + ps.StatusTag + ", ss=" + ss.StatusTag + ")");

                // 1. Replacement TextureCache eviction on disposed entry + explicit null preservation
                FakeRegentV112Ns.FakeTexture cachedTex = new FakeRegentV112Ns.FakeTexture { Name = "SovTex1" };
                FakeRegentV112Ns.FakeTexture intactOther = new FakeRegentV112Ns.FakeTexture { Name = "OtherValidTex" };
                FakeRegentV112Ns.CardReplacementRegistry.SeedCache("sov.png", cachedTex);
                FakeRegentV112Ns.CardReplacementRegistry.SeedCache("other.png", intactOther);
                FakeRegentV112Ns.CardReplacementRegistry.SeedCache("explicit_null.png", null);

                FakeRegentV112Ns.Harness.MarkDisposed(cachedTex);
                FakeRegentV112Ns.FakeTexture reloaded;
                bool okTex = FakeRegentV112Ns.CardReplacementRegistry.TryGetTexture("SovereignBlade", out reloaded);
                Assert(okTex && reloaded != null && reloaded != cachedTex && FakeRegentV112Ns.Harness.IsFakeObjectValid(reloaded),
                    "Disposed TextureCache entry evicted & reloaded cleanly");
                Assert(FakeRegentV112Ns.CardReplacementRegistry.GetCacheEntry("other.png") == intactOther,
                    "Non-targeted valid TextureCache entries untouched (O(1) eviction)");

                FakeRegentV112Ns.FakeTexture nullOut;
                bool nullHit = FakeRegentV112Ns.CardReplacementRegistry.TryGetTexture("ExplicitNullCard", out nullOut);
                Assert(!nullHit && nullOut == null && FakeRegentV112Ns.CardReplacementRegistry.ContainsCacheKey("explicit_null.png"),
                    "Explicit null cache entry preserved without eviction");

                // Animation & Random LoadTexture cache eviction too
                FakeRegentV112Ns.FakeTexture animDead = new FakeRegentV112Ns.FakeTexture { Name = "AnimDead" };
                FakeRegentV112Ns.AnimationReplacementRegistry.SeedCache("anim0.png", animDead);
                FakeRegentV112Ns.Harness.MarkDisposed(animDead);
                FakeRegentV112Ns.FakeTexture animLive = FakeRegentV112Ns.AnimationReplacementRegistry.LoadTexture("anim0.png");
                Assert(animLive != null && animLive != animDead, "Animation TextureCache evicts disposed & reloads");

                FakeRegentV112Ns.FakeTexture randDead = new FakeRegentV112Ns.FakeTexture { Name = "RandDead" };
                FakeRegentV112Ns.RandomReplacementRegistry.SeedCache("rand0.png", randDead);
                FakeRegentV112Ns.Harness.MarkDisposed(randDead);
                FakeRegentV112Ns.FakeTexture randLive = FakeRegentV112Ns.RandomReplacementRegistry.LoadTexture("rand0.png");
                Assert(randLive != null && randLive != randDead, "Random TextureCache evicts disposed & reloads");

                // 2. Old-branch Safety fallback: Lake card cached disposed vanilla texture in DefaultPortraitStates -> purged & preserved!
                FakeRegentV112Ns.FakeTexture deadLakeTex = new FakeRegentV112Ns.FakeTexture { Name = "DisposedLake" };
                FakeRegentV112Ns.FakeTexture freshLakeTex = new FakeRegentV112Ns.FakeTexture { Name = "FreshLake" };
                FakeRegentV112Ns.PortraitPatch.SeedLegacyDefaultState("St2bs.LakeCard", deadLakeTex, 3);
                FakeRegentV112Ns.Harness.MarkDisposed(deadLakeTex);

                FakeRegentV112Ns.FakeNCard lakeCard = new FakeRegentV112Ns.FakeNCard {
                    Model = new FakeRegentV112Ns.FakeCardModel("St2bs.LakeCard"),
                    InstanceId = 101UL
                };
                lakeCard._portrait.Texture = freshLakeTex;
                lakeCard._portrait.StretchMode = 2;
                FakeRegentV112Ns.PortraitPatch.InvokeTryReplacePortrait(lakeCard);
                Assert(lakeCard._portrait.Texture == freshLakeTex &&
                       FakeRegentV112Ns.PortraitPatch.GetLegacyPortraitTex("St2bs.LakeCard") == freshLakeTex,
                    "Safety-only fallback preserved fresh Lake texture and evicted disposed cache entry");

                // 2b. When disposed entry reaches SafeRestoreDefaultState directly (e.g. rect also disposed or skipped Remember): entry is purged cleanly without writing!
                FakeRegentV112Ns.FakeTexture deadLake2 = new FakeRegentV112Ns.FakeTexture { Name = "DisposedLake2" };
                FakeRegentV112Ns.PortraitPatch.SeedLegacyDefaultState("St2bs.LakeCard2", deadLake2, 3);
                FakeRegentV112Ns.Harness.MarkDisposed(deadLake2);
                FakeRegentV112Ns.FakeNCard lakeCard2 = new FakeRegentV112Ns.FakeNCard {
                    Model = new FakeRegentV112Ns.FakeCardModel("St2bs.LakeCard2"),
                    InstanceId = 103UL
                };
                lakeCard2._portrait.Texture = deadLake2;
                FakeRegentV112Ns.PortraitPatch.InvokeTryReplacePortrait(lakeCard2);
                Assert(!FakeRegentV112Ns.PortraitPatch.HasLegacyPortraitState("St2bs.LakeCard2") &&
                       RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot().PurgedStateEntries >= 2,
                    "Safety-only RestoreDefaultState purged disposed DefaultPortraitStates record without crash");

                // 3. Explicit null in DefaultPortraitStates restores null cleanly
                FakeRegentV112Ns.PortraitPatch.SeedLegacyDefaultState("St2bs.NullOrigCard", null, 4);
                FakeRegentV112Ns.FakeNCard nullCard = new FakeRegentV112Ns.FakeNCard {
                    Model = new FakeRegentV112Ns.FakeCardModel("St2bs.NullOrigCard"),
                    InstanceId = 102UL
                };
                nullCard._portrait.Texture = freshLakeTex;
                FakeRegentV112Ns.PortraitPatch.InvokeTryReplacePortrait(nullCard);
                Assert(nullCard._portrait.Texture == null && nullCard._portrait.StretchMode == 4,
                    "Safety-only fallback preserves explicit null restoration semantics");
            } finally {
                h.UnpatchAll(h.Id);
                RegentPortraitAdapter.ResetForTests();
                RegentCommon.ResetStatsForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestPortraitScopeLifecycleOwnershipAndAnimIsolation() {
            Assembly testAsm = typeof(FakeRegentV112Ns.PortraitPatch).Assembly;
            string ns = typeof(FakeRegentV112Ns.PortraitPatch).Namespace;
            FakeRegentV112Ns.Harness.ResetAll(false);
            RegentCommon.ResetStatsForTests();
            RegentCommon.TestValidityOverride = FakeRegentV112Ns.Harness.IsFakeObjectValid;

            // 1. WaitingForInit when _loaded == false
            CompatConfig.ResetDefaults();
            RegentPortraitAdapter.ResetForTests();
            Harmony hWait = new Harmony("sts2perf.regent.portwait." + Guid.NewGuid().ToString("N"));
            try {
                PatchRegistry regWait = new PatchRegistry(hWait);
                RegentPortraitAdapter.TryInstallInternal(
                    testAsm, regWait, ns,
                    typeof(FakeRegentV112Ns.FakeNCard),
                    typeof(FakeRegentV112Ns.FakeTextureRect),
                    typeof(FakeRegentV112Ns.FakeTexture),
                    null, new FakePortraitAccessor(), Thread.CurrentThread.ManagedThreadId
                );
                RegentPortraitScopeStats waitStats = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                Assert(!waitStats.Installed && waitStats.StatusTag == "WaitingForInit",
                    "PortraitScope waits when registries _loaded == false (got " + waitStats.StatusTag + ")");
            } finally {
                hWait.UnpatchAll(hWait.Id);
                RegentPortraitAdapter.ResetForTests();
            }

            // 2. Full installation with real Harmony postfixes on FakeNCard
            FakeRegentV112Ns.Harness.ResetAll(true);
            Harmony hRegent = new Harmony("regentCardsAnimeRework");
            Harmony hPerf = new Harmony("sts2perf.regent.portscope." + Guid.NewGuid().ToString("N"));
            try {
                Type tCard = typeof(FakeRegentV112Ns.FakeNCard);
                hRegent.Patch(tCard.GetMethod("UpdateVisuals"), null, new HarmonyMethod(typeof(FakeRegentV112Ns.PortraitPatch).GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hRegent.Patch(tCard.GetMethod("_EnterTree"), null, new HarmonyMethod(typeof(FakeRegentV112Ns.PortraitPatch).GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                hRegent.Patch(tCard.GetMethod("SetPortraitTexture"), null, new HarmonyMethod(typeof(FakeRegentV112Ns.PortraitPatch).GetMethod("SetPortraitTexturePostfix", BindingFlags.NonPublic | BindingFlags.Static)));

                CompatConfig.ResetDefaults();
                RegentPortraitAdapter.ResetForTests();
                PatchRegistry reg = new PatchRegistry(hPerf);
                bool ok = RegentPortraitAdapter.TryInstallInternal(
                    testAsm, reg, ns,
                    tCard, typeof(FakeRegentV112Ns.FakeTextureRect), typeof(FakeRegentV112Ns.FakeTexture),
                    null, new FakePortraitAccessor(), Thread.CurrentThread.ManagedThreadId
                );
                Assert(ok && RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().Installed, "PortraitScope installed cleanly");

                // 2a. Unregistered card: zero DefaultPortraitStates entries, zero UnbindCalls
                FakeRegentV112Ns.FakeTexture lakeTex = new FakeRegentV112Ns.FakeTexture { Name = "LakePortrait" };
                FakeRegentV112Ns.FakeCardModel lakeModel = new FakeRegentV112Ns.FakeCardModel("St2bs.LakeStrike") { PortraitTex = lakeTex };
                FakeRegentV112Ns.FakeNCard lakeNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 1UL, Model = lakeModel };
                lakeNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                lakeNode._EnterTree();
                Assert(lakeNode._portrait.Texture == lakeTex &&
                       !FakeRegentV112Ns.PortraitPatch.HasLegacyPortraitState("St2bs.LakeStrike") &&
                       FakeRegentV112Ns.Harness.AnimUnbindCardIdCalls == 0 &&
                       FakeRegentV112Ns.Harness.AnimUnbindTargetCalls == 0,
                    "Unregistered Lake card skips Remember/Restore/Unbind completely");

                // 2a-1. Cross-layer static first-write reentrancy (_activeTrackedNodeCount == 0):
                // Synchronous foreign Lake reuse inside Layer 1 setter MUST abort Layer 2 and preserve foreign textures & stretch modes!
                FakeRegentV112Ns.FakeTexture staticForeignPortrait = new FakeRegentV112Ns.FakeTexture { Name = "StaticForeignPortrait" };
                FakeRegentV112Ns.FakeTexture staticForeignAncient = new FakeRegentV112Ns.FakeTexture { Name = "StaticForeignAncient" };
                FakeRegentV112Ns.FakeCardModel staticSovModel = new FakeRegentV112Ns.FakeCardModel("SovereignBlade");
                FakeRegentV112Ns.FakeCardModel staticForeignModel = new FakeRegentV112Ns.FakeCardModel("St2bs.LakeStrike") {
                    PortraitTex = staticForeignPortrait
                };
                FakeRegentV112Ns.FakeNCard staticReviewNode = new FakeRegentV112Ns.FakeNCard {
                    InstanceId = 1998UL,
                    Model = staticSovModel
                };
                bool staticReentered = false;
                staticReviewNode._portrait.OnTextureAssigned = delegate(FakeRegentV112Ns.FakeTextureRect r) {
                    if (staticReentered) return;
                    staticReentered = true;
                    staticReviewNode.OnFreedToPool();
                    staticReviewNode.OnReturnedFromPool();
                    staticReviewNode.Model = staticForeignModel;
                    staticReviewNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                    staticReviewNode._portrait.StretchMode = 4;
                    staticReviewNode._ancientPortrait.Texture = staticForeignAncient;
                    staticReviewNode._ancientPortrait.StretchMode = 5;
                };
                staticReviewNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(staticReentered &&
                       object.ReferenceEquals(staticReviewNode.Model, staticForeignModel) &&
                       object.ReferenceEquals(staticReviewNode._portrait.Texture, staticForeignPortrait) &&
                       staticReviewNode._portrait.StretchMode == 4 &&
                       object.ReferenceEquals(staticReviewNode._ancientPortrait.Texture, staticForeignAncient) &&
                       staticReviewNode._ancientPortrait.StretchMode == 5,
                    "Static Layer 1 first-write reentrant foreign Lake reuse preserves foreign Texture & StretchMode on both layers");
                staticReviewNode._portrait.OnTextureAssigned = null;
                staticReviewNode.OnFreedToPool();

                // 2a-2. Cross-layer static first-write disposal: disposing _ancientPortrait during Layer 1 setter MUST NOT throw ODE!
                FakeRegentV112Ns.FakeTexture origAncientBeforeDispose = new FakeRegentV112Ns.FakeTexture { Name = "OrigAncientBeforeDispose" };
                FakeRegentV112Ns.FakeCardModel disposedAncientModel = new FakeRegentV112Ns.FakeCardModel("SovereignBlade");
                FakeRegentV112Ns.FakeNCard disposedAncientNode = new FakeRegentV112Ns.FakeNCard {
                    InstanceId = 1999UL,
                    Model = disposedAncientModel
                };
                disposedAncientNode._ancientPortrait.Texture = origAncientBeforeDispose;
                bool ancientDisposedCbFired = false;
                disposedAncientNode._portrait.OnTextureAssigned = delegate(FakeRegentV112Ns.FakeTextureRect r) {
                    if (ancientDisposedCbFired) return;
                    ancientDisposedCbFired = true;
                    FakeRegentV112Ns.Harness.MarkDisposed(disposedAncientNode._ancientPortrait);
                };
                disposedAncientNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.FakeTexture expectedSovTex;
                FakeRegentV112Ns.CardReplacementRegistry.TryGetTexture("SovereignBlade", out expectedSovTex);
                Assert(ancientDisposedCbFired &&
                       object.ReferenceEquals(disposedAncientNode._portrait.Texture, expectedSovTex) &&
                       object.ReferenceEquals(disposedAncientNode._ancientPortrait.Texture, origAncientBeforeDispose) &&
                       !FakeRegentV112Ns.Harness.IsFakeObjectValid(disposedAncientNode._ancientPortrait),
                    "Disposing _ancientPortrait during Layer 1 static setter skips Layer 2 safely with zero ODE");
                disposedAncientNode._portrait.OnTextureAssigned = null;
                disposedAncientNode.OnFreedToPool();
                Assert(disposedAncientNode._portrait.Texture == null &&
                       object.ReferenceEquals(disposedAncientNode._ancientPortrait.Texture, origAncientBeforeDispose),
                    "Cleanup after Layer 2 disposal restores Layer 1 cleanly and skips disposed Layer 2 with zero ODE");

                // 2b. Same animated cardId on TWO nodes (Node A & Node B): switching/pooling A MUST keep B animating!
                FakeRegentV112Ns.FakeCardModel animModelA = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                FakeRegentV112Ns.FakeCardModel animModelB = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                FakeRegentV112Ns.FakeNCard nodeA = new FakeRegentV112Ns.FakeNCard { InstanceId = 10UL };
                nodeA._portrait.Texture = new FakeRegentV112Ns.FakeTexture { Name = "OrigA" };
                nodeA._portrait.StretchMode = 3;
                nodeA.Model = animModelA;
                nodeA.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);

                FakeRegentV112Ns.FakeNCard nodeB = new FakeRegentV112Ns.FakeNCard { InstanceId = 11UL };
                nodeB._portrait.Texture = new FakeRegentV112Ns.FakeTexture { Name = "OrigB" };
                nodeB.Model = animModelB;
                nodeB.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);

                Assert(FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", nodeA._portrait) &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", nodeB._portrait),
                    "Both Node A and Node B bound to MeteorShower animation");

                int bindCountAfterAB = FakeRegentV112Ns.Harness.AnimBindCalls;
                // Re-running UpdateVisuals & _EnterTree on Node A reuses binding without redundant Bind!
                nodeA._EnterTree();
                nodeA.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV112Ns.Harness.AnimBindCalls == bindCountAfterAB &&
                       RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().AnimReusedCalls >= 1,
                    "Repeated UpdateVisuals/EnterTree reuses existing animation binding");

                // Now switch Node A to Lake card -> Node A unbinds ONLY via UnbindTargets, Node B MUST remain bound!
                FakeRegentV112Ns.FakeTexture origA = nodeA._portrait.Texture; // wait: OrigA was snapshotted before replacement!
                nodeA.Model = lakeModel;
                Assert(FakeRegentV112Ns.Harness.AnimUnbindCardIdCalls == 0 &&
                       !FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", nodeA._portrait) &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", nodeB._portrait) &&
                       nodeA._portrait.StretchMode == 3 &&
                       nodeA._portrait.Texture == lakeTex,
                    "Switching Node A to Lake unbinds only Node A via UnbindTargets, restores StretchMode=3 before Reload, and preserves Node B animation");

                // 2c. Pooled Registered -> OnFreedToPool -> OnReturnedFromPool -> Unregistered Lake
                FakeRegentV112Ns.FakeTexture origSov = new FakeRegentV112Ns.FakeTexture { Name = "VanillaSovOrig" };
                FakeRegentV112Ns.FakeTexture ancientBefore = new FakeRegentV112Ns.FakeTexture { Name = "VanillaAncientOrig" };
                FakeRegentV112Ns.FakeNCard pooled = new FakeRegentV112Ns.FakeNCard { InstanceId = 20UL };
                pooled._portrait.Texture = origSov;
                pooled._portrait.StretchMode = 2;
                pooled._ancientPortrait.Texture = ancientBefore;
                pooled._ancientPortrait.StretchMode = 1;
                pooled.Model = new FakeRegentV112Ns.FakeCardModel("SovereignBlade");
                pooled.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(pooled._portrait.StretchMode == 6 && pooled._portrait.Texture != origSov && pooled._ancientPortrait.Texture != ancientBefore,
                    "Registered SovereignBlade replaced portrait & ancient portrait layers");

                // Also test SetPortraitTexture keeps the original pre-Regent snapshot (origSov), NOT BigPortrait!
                FakeRegentV112Ns.FakeTexture bigVanilla = new FakeRegentV112Ns.FakeTexture { Name = "BigVanilla" };
                pooled.SetPortraitTexture(bigVanilla);
                Assert(pooled.UpdateBlurCalls == 1 && pooled._portrait.Texture != bigVanilla,
                    "SetPortraitTexture applies override & invokes UpdatePortraitBlurParams");

                pooled.OnFreedToPool();
                Assert(pooled._portrait.Texture == null && // vanilla OnFreedToPool clears _portrait.Texture = null
                       pooled._portrait.StretchMode == 2 &&
                       pooled._ancientPortrait.Texture == ancientBefore &&
                       pooled._ancientPortrait.StretchMode == 1,
                    "OnFreedToPool restores pre-Regent snapshot & StretchMode cleanly (including _ancientPortrait)");
                pooled.OnReturnedFromPool();
                pooled.Model = lakeModel;
                pooled.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(pooled._portrait.Texture == lakeTex && pooled._portrait.StretchMode == 2,
                    "Pooled node reused as Lake retains Lake art and pre-Regent StretchMode");

                // 2d. Third-party write BEFORE vs AFTER Regent & explicit null & disposed original snapshot
                // Explicit null before Regent -> restoring puts null back!
                FakeRegentV112Ns.FakeNCard nullOrigNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 21UL };
                nullOrigNode._portrait.Texture = null;
                nullOrigNode._portrait.StretchMode = 0;
                nullOrigNode.Model = new FakeRegentV112Ns.FakeCardModel("SovereignBlade");
                nullOrigNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(nullOrigNode._portrait.Texture != null, "Replaced over explicit null");
                nullOrigNode.OnReturnedFromPool();
                Assert(nullOrigNode._portrait.Texture == null && nullOrigNode._portrait.StretchMode == 0,
                    "Explicit null before Regent restores back to null cleanly");

                // Third-party writes AFTER Regent -> must NOT overwrite 3rd-party texture, only unbind anim targets!
                FakeRegentV112Ns.FakeTexture thirdPartyTex = new FakeRegentV112Ns.FakeTexture { Name = "ThirdPartyPortrait" };
                FakeRegentV112Ns.FakeNCard thirdAfterNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 22UL };
                thirdAfterNode._portrait.Texture = new FakeRegentV112Ns.FakeTexture { Name = "OrigBeforeAnim" };
                thirdAfterNode.Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                thirdAfterNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", thirdAfterNode._portrait), "Bound before 3rd-party write");
                thirdAfterNode._portrait.Texture = thirdPartyTex; // 3rd-party overwrites AFTER Regent!
                FakeRegentV112Ns.AnimationReplacementRegistry.Tick(0.05);
                Assert(thirdAfterNode._portrait.Texture == thirdPartyTex &&
                       !FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", thirdAfterNode._portrait),
                    "Tick detects Texture takeover BEFORE writing, revokes binding immediately, and keeps thirdPartyTex");
                thirdAfterNode.OnReturnedFromPool();
                Assert(thirdAfterNode._portrait.Texture == thirdPartyTex &&
                       !FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", thirdAfterNode._portrait),
                    "Third-party write AFTER Regent is preserved while own animation binding is cleanly unbound");

                // Disposed original snapshot before restore -> must skip writing disposed texture and preserve current valid layer
                FakeRegentV112Ns.FakeTexture soonDeadOrig = new FakeRegentV112Ns.FakeTexture { Name = "SoonDead" };
                FakeRegentV112Ns.FakeNCard deadSnapNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 23UL };
                deadSnapNode._portrait.Texture = soonDeadOrig;
                deadSnapNode.Model = new FakeRegentV112Ns.FakeCardModel("SovereignBlade");
                deadSnapNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.FakeTexture curRegentTex = deadSnapNode._portrait.Texture;
                FakeRegentV112Ns.Harness.MarkDisposed(soonDeadOrig);
                deadSnapNode.OnReturnedFromPool();
                Assert(deadSnapNode._portrait.Texture == curRegentTex,
                    "Disposed OriginalTexture is skipped cleanly without crash on pool restore");

                // Same-reference ambiguity: untracked node holding a Regent replacement texture reference is NOT wiped!
                FakeRegentV112Ns.FakeTexture sharedRepTex;
                FakeRegentV112Ns.CardReplacementRegistry.TryGetTexture("SovereignBlade", out sharedRepTex);
                FakeRegentV112Ns.FakeNCard untrackedNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 24UL };
                untrackedNode._portrait.Texture = sharedRepTex;
                untrackedNode.Model = new FakeRegentV112Ns.FakeCardModel("St2bs.SharedRefUnregistered"); // unregistered, PortraitTex=null
                untrackedNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(untrackedNode._portrait.Texture == sharedRepTex,
                    "Same texture reference alone on untracked node never wipes texture");

                // Model swap bypassing set_Model (ambiguity: same texture ref / new model) -> preserves rect texture & unbinds confirmed animation
                FakeRegentV112Ns.FakeNCard bypassNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 25UL };
                bypassNode._portrait.Texture = new FakeRegentV112Ns.FakeTexture { Name = "BypassOrig" };
                bypassNode.Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                bypassNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.FakeTexture meteorAnimTex = bypassNode._portrait.Texture;
                Assert(FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", bypassNode._portrait),
                    "Bypass node bound animation");
                typeof(FakeRegentV112Ns.FakeNCard).GetField("_model", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(bypassNode, new FakeRegentV112Ns.FakeCardModel("St2bs.DirectBypass"));
                bypassNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(bypassNode._portrait.Texture == meteorAnimTex &&
                       !FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", bypassNode._portrait),
                    "Bypassed model swap preserves texture when ownership unconfirmed while unbinding own animation");

                // 2d-extra: Queue reparenting (_ExitTree -> _EnterTree without pool transition) MUST preserve animation!
                FakeRegentV112Ns.FakeNCard queueCard = new FakeRegentV112Ns.FakeNCard { InstanceId = 30UL };
                queueCard._portrait.Texture = new FakeRegentV112Ns.FakeTexture { Name = "QueueOrig" };
                queueCard.Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                queueCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationBinding queueBnd =
                    FakeRegentV112Ns.AnimationReplacementRegistry.GetFirstBindingForTarget("MeteorShower", queueCard._portrait);
                Assert(queueBnd != null, "Queue card bound before reparent");
                queueCard._ExitTree();
                queueCard._EnterTree();
                queueCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(
                           FakeRegentV112Ns.AnimationReplacementRegistry.GetFirstBindingForTarget("MeteorShower", queueCard._portrait),
                           queueBnd),
                    "Reparenting (_ExitTree/_EnterTree without pool exit) preserves same animation binding");

                // Independent Visible & StretchMode preservation across Tick & Restore!
                FakeRegentV112Ns.FakeTexture beforeTickTex = queueCard._portrait.Texture;
                queueCard._portrait.Visible = false; // Another mod hid the portrait layer ONLY!
                queueCard._portrait.StretchMode = 4; // Another mod set custom StretchMode!
                FakeRegentV112Ns.AnimationReplacementRegistry.Tick(0.05); // Advances session frame cleanly!
                Assert(queueCard._portrait.Texture != null &&
                       queueCard._portrait.Texture != beforeTickTex &&
                       queueCard._portrait.Visible == false &&
                       queueCard._portrait.StretchMode == 4,
                    "Animation tick updates Texture frame while preserving external Visible=false and StretchMode=4");
                queueCard.OnFreedToPool();
                Assert(queueCard._portrait.Texture == null && // vanilla cleared to null on freed
                       queueCard._portrait.Visible == false &&
                       queueCard._portrait.StretchMode == 4,
                    "Pool free preserves external Visible=false and StretchMode=4 while cleaning own Texture binding");

                // Same-node, same-model, ZERO-frame pool free -> rebind + stale write & stale cleanup attack!
                FakeRegentV112Ns.FakeCardModel sameInstantModel = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                FakeRegentV112Ns.FakeNCard zeroGapNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 31UL };
                zeroGapNode._portrait.Texture = new FakeRegentV112Ns.FakeTexture { Name = "ZeroGapOrig" };
                zeroGapNode.Model = sameInstantModel;
                zeroGapNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationBinding staleBnd =
                    FakeRegentV112Ns.AnimationReplacementRegistry.GetFirstBindingForTarget("MeteorShower", zeroGapNode._portrait);
                zeroGapNode.OnFreedToPool();
                zeroGapNode.OnReturnedFromPool();
                zeroGapNode.Model = sameInstantModel; // Same node, same model, zero frame gap!
                zeroGapNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationBinding freshBnd =
                    FakeRegentV112Ns.AnimationReplacementRegistry.GetFirstBindingForTarget("MeteorShower", zeroGapNode._portrait);
                Assert(staleBnd != null && freshBnd != null && !object.ReferenceEquals(staleBnd, freshBnd),
                    "Zero-frame same-node/same-model rebind issues distinct AnimationBinding & Token");
                // Inject stale binding back into session list & attempt stale token cleanup -> freshBnd MUST survive intact!
                FakeRegentV112Ns.AnimationReplacementRegistry.Sessions["MeteorShower"].Bindings.Insert(0, staleBnd);
                zeroGapNode._portrait.StretchMode = 5; // Marker to prove stale write doesn't touch or corrupt new bind!
                FakeRegentV112Ns.AnimationReplacementRegistry.Tick(0.05);
                RegentPortraitAdapter.TryAttemptStaleTokenCleanupForTests("MeteorShower", staleBnd, 1L);
                RegentPortraitAdapter.TryAttemptStaleTokenCleanupForTests("MeteorShower", freshBnd, 1L);
                Assert(FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", zeroGapNode._portrait) &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.GetFirstBindingForTarget("MeteorShower", zeroGapNode._portrait) == freshBnd &&
                       !FakeRegentV112Ns.AnimationReplacementRegistry.Sessions["MeteorShower"].Bindings.Contains(staleBnd) &&
                       zeroGapNode._portrait.StretchMode == 5,
                    "Stale binding write & stale token cleanup cannot disrupt new binding on zero-gap reuse");
                zeroGapNode.OnFreedToPool();

                // 32 concurrent same-ID targets interleaved Play/Cancel/Return/Free + Reentrant callback during Tick!
                FakeRegentV112Ns.FakeNCard[] swarmCards = new FakeRegentV112Ns.FakeNCard[32];
                for (int i = 0; i < swarmCards.Length; i++) {
                    swarmCards[i] = new FakeRegentV112Ns.FakeNCard { InstanceId = 1000UL + (ulong)i };
                    swarmCards[i].Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                    swarmCards[i].UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                }
                Assert(FakeRegentV112Ns.AnimationReplacementRegistry.GetBindingCount("MeteorShower") >= 32, "All 32 MeteorShower nodes bound");
                FakeRegentV112Ns.FakeNCard reentBindCard = new FakeRegentV112Ns.FakeNCard { InstanceId = 1099UL };
                swarmCards[0]._portrait.OnTextureAssigned = delegate(FakeRegentV112Ns.FakeTextureRect r) {
                    r.OnTextureAssigned = null;
                    r.Visible = false; // Marker: recheck must NOT clobber Visible=false back to true!
                    swarmCards[0].OnFreedToPool();
                    reentBindCard.Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                    reentBindCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                };
                FakeRegentV112Ns.AnimationReplacementRegistry.Tick(0.05);
                Assert(swarmCards[0]._portrait.Visible == false &&
                       !FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", swarmCards[0]._portrait) &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", reentBindCard._portrait) &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound("MeteorShower", swarmCards[15]._portrait),
                    "Reentrant callback during ApplyCurrentFrame stops further writes cleanly, defers removal/add safely, keeps siblings alive");
                // Clean remaining swarm cards interleaving reparent, cancel, return, free
                for (int i = 1; i < swarmCards.Length; i++) {
                    if ((i % 3) == 0) { swarmCards[i]._ExitTree(); swarmCards[i]._EnterTree(); }
                    swarmCards[i].OnFreedToPool();
                }
                reentBindCard.OnFreedToPool();
                nodeB.OnFreedToPool();
                Assert(FakeRegentV112Ns.AnimationReplacementRegistry.GetBindingCount("MeteorShower") == 0,
                    "All interleaved animated nodes cleaned with zero residual bindings");

                // 2d-review: Same-node pool+rebind inside old Texture setter MUST NOT clobber new animation display epoch!
                Dictionary<string, FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry> reviewEntries =
                    (Dictionary<string, FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry>)typeof(
                        FakeRegentV112Ns.AnimationReplacementRegistry).GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);
                const string secondId = "ReviewSecondAnim";
                reviewEntries[secondId] = new FakeRegentV112Ns.AnimationReplacementRegistry.AnimationEntry {
                    CardId = secondId,
                    Loop = true,
                    Frames = new List<FakeRegentV112Ns.AnimationReplacementRegistry.AnimationFrame> {
                        new FakeRegentV112Ns.AnimationReplacementRegistry.AnimationFrame { Image = "review_0.png", DurationMs = 33 },
                        new FakeRegentV112Ns.AnimationReplacementRegistry.AnimationFrame { Image = "review_1.png", DurationMs = 33 }
                    }
                };
                FakeRegentV112Ns.FakeNCard reviewCard = new FakeRegentV112Ns.FakeNCard { InstanceId = 2000UL, Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower") };
                reviewCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession oldSession = FakeRegentV112Ns.AnimationReplacementRegistry.Sessions["MeteorShower"];
                FakeRegentV112Ns.FakeCardModel secondModel = new FakeRegentV112Ns.FakeCardModel(secondId) {
                    PortraitTex = new FakeRegentV112Ns.FakeTexture { Name = "ReviewSecondOriginal" }
                };
                reviewCard._portrait.OnTextureAssigned = delegate(FakeRegentV112Ns.FakeTextureRect rect) {
                    rect.OnTextureAssigned = null;
                    reviewCard.OnFreedToPool();
                    reviewCard.OnReturnedFromPool();
                    reviewCard.Model = secondModel;
                    reviewCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                };
                oldSession.FrameIndex = 1;
                FakeRegentV112Ns.AnimationReplacementRegistry.ApplySessionCurrentFrame("MeteorShower");
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession newSession = FakeRegentV112Ns.AnimationReplacementRegistry.Sessions[secondId];
                FakeRegentV112Ns.FakeTexture newStart = FakeRegentV112Ns.AnimationReplacementRegistry.LoadTexture("review_0.png");
                FakeRegentV112Ns.FakeTexture newNext = FakeRegentV112Ns.AnimationReplacementRegistry.LoadTexture("review_1.png");
                Assert(reviewCard._portrait.Texture == newStart &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound(secondId, reviewCard._portrait),
                    "Identical node has a fresh visible animation binding after reentrant reuse inside Texture setter");
                newSession.FrameIndex = 1;
                FakeRegentV112Ns.AnimationReplacementRegistry.ApplySessionCurrentFrame(secondId);
                Assert(reviewCard._portrait.Texture == newNext &&
                       FakeRegentV112Ns.AnimationReplacementRegistry.IsTargetBound(secondId, reviewCard._portrait),
                    "Fresh animation advances cleanly after reentrant reuse of the identical NCard");
                reviewCard.OnFreedToPool();

                // 2e. Zero OpCodes.Newobj & 0 B steady-state allocation across ALL fast paths + static repeat refresh + active steady Tick!
                MethodInfo[] fastHooks = new MethodInfo[] {
                    typeof(RegentPortraitAdapter).GetMethod("OnCardModelSettingPrefix", BindingFlags.NonPublic | BindingFlags.Static),
                    typeof(RegentPortraitAdapter).GetMethod("OnCardPoolTransitionPrefix", BindingFlags.NonPublic | BindingFlags.Static)
                };
                for (int fi = 0; fi < fastHooks.Length; fi++) {
                    List<CodeInstruction> fIl = PatchProcessor.GetOriginalInstructions(fastHooks[fi]);
                    for (int ii = 0; ii < fIl.Count; ii++) {
                        Assert(fIl[ii].opcode != OpCodes.Newobj, "Zero OpCodes.Newobj in " + fastHooks[fi].Name);
                    }
                }
                // Re-bind one active animation node so _activeTrackedNodeCount > 0 while probing normal card fast path!
                FakeRegentV112Ns.FakeNCard bgAnimNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 2001UL };
                bgAnimNode.Model = new FakeRegentV112Ns.FakeCardModel("MeteorShower");
                bgAnimNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                FakeRegentV112Ns.FakeCardModel l1 = new FakeRegentV112Ns.FakeCardModel("St2bs.L1");
                FakeRegentV112Ns.FakeCardModel l2 = new FakeRegentV112Ns.FakeCardModel("St2bs.L2");
                FakeRegentV112Ns.AnimationReplacementRegistry.AnimationSession activeSess =
                    FakeRegentV112Ns.AnimationReplacementRegistry.Sessions["MeteorShower"];
                for (int w = 0; w < 2000; w++) {
                    lakeNode.Model = (w & 1) == 0 ? l1 : l2;
                    lakeNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                    lakeNode.OnReturnedFromPool();
                    if (w < 50) {
                        FakeRegentV112Ns.AnimationReplacementRegistry.ApplySessionObj(activeSess);
                        bgAnimNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                    }
                }
                GC.GetAllocatedBytesForCurrentThread();
                long b0 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 5000; k++) {
                    lakeNode.Model = (k & 1) == 0 ? l1 : l2;
                    lakeNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                    lakeNode.OnReturnedFromPool();
                }
                long normalWhileOtherAnimBytes = GC.GetAllocatedBytesForCurrentThread() - b0;

                long bAnim0 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 1000; k++) {
                    FakeRegentV112Ns.AnimationReplacementRegistry.ApplySessionObj(activeSess);
                    bgAnimNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                }
                long activeAnimSteadyBytes = GC.GetAllocatedBytesForCurrentThread() - bAnim0;

                // Static hit repeat refresh (same SovereignBlade model -> 0 WeakReference / 0 B steady-state!)
                FakeRegentV112Ns.FakeNCard staticSteadyNode = new FakeRegentV112Ns.FakeNCard { InstanceId = 2002UL };
                staticSteadyNode.Model = new FakeRegentV112Ns.FakeCardModel("SovereignBlade");
                for (int w = 0; w < 500; w++) {
                    staticSteadyNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                    staticSteadyNode._EnterTree();
                }
                long bStatic0 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 5000; k++) {
                    staticSteadyNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                    staticSteadyNode._EnterTree();
                }
                long staticRepeatBytes = GC.GetAllocatedBytesForCurrentThread() - bStatic0;
                staticSteadyNode.OnFreedToPool();

                Console.WriteLine("[INFO] Release 0B gates: normalWhileOtherAnim=" + normalWhileOtherAnimBytes +
                    " B, activeAnimSteady=" + activeAnimSteadyBytes + " B, staticRepeat5k=" + staticRepeatBytes + " B");
                Assert(normalWhileOtherAnimBytes == 0 && activeAnimSteadyBytes == 0 && staticRepeatBytes == 0,
                    "Steady-state allocates 0 B: normalCard=" + normalWhileOtherAnimBytes + " B, activeAnim=" + activeAnimSteadyBytes + " B, staticRepeat=" + staticRepeatBytes + " B");
                bgAnimNode.OnFreedToPool();

                // Empty AnimationReplacementRegistry (a == 0): MUST skip Bind / ApplyCurrentFrame / Tick Harmony hooks
                hPerf.UnpatchAll(hPerf.Id);
                RegentPortraitAdapter.ResetForTests();
                ((System.Collections.IDictionary)typeof(FakeRegentV112Ns.AnimationReplacementRegistry)
                    .GetField("Entries", BindingFlags.NonPublic | BindingFlags.Static)
                    .GetValue(null)).Clear();
                PatchRegistry regNoAnim = new PatchRegistry(hPerf);
                bool okNoAnim = RegentPortraitAdapter.TryInstallInternal(
                    testAsm, regNoAnim, ns,
                    tCard, typeof(FakeRegentV112Ns.FakeTextureRect), typeof(FakeRegentV112Ns.FakeTexture),
                    null, new FakePortraitAccessor(), Thread.CurrentThread.ManagedThreadId
                );
                RegentPortraitScopeStats noAnimStats = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                MethodInfo mAnimBind = typeof(FakeRegentV112Ns.AnimationReplacementRegistry).GetMethod("Bind", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mAnimApply = typeof(FakeRegentV112Ns.AnimationReplacementRegistry).GetMethod("ApplyCurrentFrame", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mAnimTick = typeof(FakeRegentV112Ns.AnimationReplacementRegistry).GetMethod("Tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                Assert(okNoAnim && noAnimStats.Installed && noAnimStats.StatusTag == "Active(c=2,u=0,a=0,r=0)",
                    "Empty AnimationReplacementRegistry installs cleanly (got " + noAnimStats.StatusTag + ")");
                Assert(!RegentCommon.HasAnyHarmonyPatchOnMethod(mAnimBind) &&
                       !RegentCommon.HasAnyHarmonyPatchOnMethod(mAnimApply) &&
                       !RegentCommon.HasAnyHarmonyPatchOnMethod(mAnimTick),
                    "Empty AnimationReplacementRegistry (a == 0) mounts ZERO Harmony hooks on Bind/ApplyCurrentFrame/Tick");
                FakeRegentV112Ns.FakeNCard noAnimStaticNode = new FakeRegentV112Ns.FakeNCard {
                    InstanceId = 3001UL,
                    Model = new FakeRegentV112Ns.FakeCardModel("SovereignBlade")
                };
                noAnimStaticNode.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(noAnimStaticNode._portrait.Texture, expectedSovTex),
                    "Static portrait replacement still active when a == 0");
                noAnimStaticNode.OnFreedToPool();
            } finally {
                hPerf.UnpatchAll(hPerf.Id);
                hRegent.UnpatchAll(hRegent.Id);
                RegentPortraitAdapter.ResetForTests();
                RegentCommon.ResetStatsForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestCustomFrameAndMaskSafety() {
            Assembly testAsm = typeof(FakeRegentV112Ns.CustomFrameRuntime).Assembly;
            string ns = typeof(FakeRegentV112Ns.CustomFrameRuntime).Namespace;
            FakeRegentV112Ns.Harness.ResetAll(true);
            RegentCommon.ResetStatsForTests();
            RegentCommon.TestValidityOverride = FakeRegentV112Ns.Harness.IsFakeObjectValid;
            CompatConfig.ResetDefaults();
            RegentFrameMaskSafetyAdapter.ResetForTests();

            Harmony h = new Harmony("sts2perf.regent.framemask." + Guid.NewGuid().ToString("N"));
            try {
                PatchRegistry reg = new PatchRegistry(h);
                bool ok = RegentFrameMaskSafetyAdapter.TryInstallInternal(
                    testAsm,
                    reg,
                    ns,
                    typeof(FakeRegentV112Ns.FakeNCard),
                    typeof(FakeRegentV112Ns.FakeTexture),
                    null,
                    new FakeFrameMaskAccessor()
                );
                Assert(ok &&
                       RegentFrameMaskSafetyAdapter.GetFrameSafetyStatsSnapshot().Installed &&
                       RegentFrameMaskSafetyAdapter.GetMaskSafetyStatsSnapshot().Installed,
                    "CustomFrame & Mask safety guards installed cleanly");

                // 1. CustomFrameRuntime.Textures cache eviction on disposed entry
                FakeRegentV112Ns.FakeTexture cfDead = new FakeRegentV112Ns.FakeTexture { Name = "CfDead" };
                FakeRegentV112Ns.CustomFrameRuntime.SeedCache("cf.png", cfDead);
                FakeRegentV112Ns.Harness.MarkDisposed(cfDead);
                FakeRegentV112Ns.FakeTexture cfFresh = FakeRegentV112Ns.CustomFrameRuntime.Load("cf.png");
                Assert(cfFresh != null && cfFresh != cfDead, "CustomFrameRuntime.Load evicts disposed cached texture & reloads");

                // 2. CustomFrameRuntime.Restore: disposed Texture + disposed Material skipped while transforms, explicit null, & Surfaces freed
                FakeRegentV112Ns.FakeTexture curValidTex = new FakeRegentV112Ns.FakeTexture { Name = "ValidCurTex" };
                FakeRegentV112Ns.FakeMaterial curValidMat = new FakeRegentV112Ns.FakeMaterial { Name = "ValidCurMat" };
                FakeRegentV112Ns.FakeTexture disposedSnapTex = new FakeRegentV112Ns.FakeTexture { Name = "DisposedSnapTex" };
                FakeRegentV112Ns.FakeMaterial disposedSnapMat = new FakeRegentV112Ns.FakeMaterial { Name = "DisposedSnapMat" };
                FakeRegentV112Ns.Harness.MarkDisposed(disposedSnapTex);
                FakeRegentV112Ns.Harness.MarkDisposed(disposedSnapMat);

                FakeRegentV112Ns.FakeTextureRect rDead = new FakeRegentV112Ns.FakeTextureRect {
                    Texture = curValidTex,
                    Material = curValidMat,
                    Scale = 2f,
                    Visible = false,
                    ExpandMode = 9,
                    StretchMode = 8
                };
                FakeRegentV112Ns.FakeTextureRect rNull = new FakeRegentV112Ns.FakeTextureRect {
                    Texture = curValidTex,
                    Material = curValidMat,
                    Scale = 3f,
                    Visible = false
                };
                FakeRegentV112Ns.FakeSurfaceNode surf = new FakeRegentV112Ns.FakeSurfaceNode();
                FakeRegentV112Ns.FakeNCard cfCard = new FakeRegentV112Ns.FakeNCard { InstanceId = 50UL };
                FakeRegentV112Ns.CustomFrameRuntime.SeedStateForTest(
                    cfCard,
                    new FakeRegentV112Ns.CustomFrameRuntime.Snapshot[] {
                        new FakeRegentV112Ns.CustomFrameRuntime.Snapshot {
                            Control = rDead,
                            Texture = disposedSnapTex,
                            Material = disposedSnapMat,
                            Scale = 1f,
                            Visible = true,
                            Expand = 1,
                            Stretch = 5
                        },
                        new FakeRegentV112Ns.CustomFrameRuntime.Snapshot {
                            Control = rNull,
                            Texture = null,
                            Material = null,
                            Scale = 1f,
                            Visible = true,
                            Expand = 1,
                            Stretch = 4
                        }
                    },
                    new FakeRegentV112Ns.FakeSurfaceNode[] { surf }
                );
                FakeRegentV112Ns.CustomFrameRuntime.Restore(cfCard);
                Assert(rDead.Texture == curValidTex && rDead.Material == curValidMat &&
                       rDead.Scale == 1f && rDead.Visible && rDead.ExpandMode == 1 && rDead.StretchMode == 5,
                    "CustomFrameRuntime.Restore skips disposed Texture/Material while still restoring layout, Expand/Stretch & visibility");
                Assert(rNull.Texture == null && rNull.Material == null && rNull.Scale == 1f && rNull.Visible,
                    "CustomFrameRuntime.Restore assigns explicit null Texture/Material cleanly");
                Assert(surf.Freed && !FakeRegentV112Ns.CustomFrameRuntime.HasStateForTest(cfCard),
                    "CustomFrameRuntime.Restore frees surface nodes & removes State");

                // Normal-card fast path (no State in CustomFrameRuntime / MaskStates) -> 0 B!
                FakeRegentV112Ns.FakeNCard normalCfCard = new FakeRegentV112Ns.FakeNCard { InstanceId = 55UL };
                for (int w = 0; w < 500; w++) {
                    FakeRegentV112Ns.CustomFrameRuntime.Restore(normalCfCard);
                    FakeRegentV112Ns.FramePatch.InvokeApplyPortraitMask(normalCfCard, false);
                }
                long cb0 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 5000; k++) {
                    FakeRegentV112Ns.CustomFrameRuntime.Restore(normalCfCard);
                    FakeRegentV112Ns.FramePatch.InvokeApplyPortraitMask(normalCfCard, false);
                }
                long normalCfBytes = GC.GetAllocatedBytesForCurrentThread() - cb0;
                Assert(normalCfBytes == 0, "Normal card CustomFrame.Restore + ApplyPortraitMask allocates 0 B (got " + normalCfBytes + " B)");

                // 3. FramePatch.ApplyPortraitMask: disposed Before material skipped & MaskState removed; explicit null restores null
                FakeRegentV112Ns.FakeMaterial appliedMaskMat = new FakeRegentV112Ns.FakeMaterial { Name = "AppliedMask" };
                FakeRegentV112Ns.FakeMaterial disposedBeforeMat = new FakeRegentV112Ns.FakeMaterial { Name = "DisposedBefore" };
                FakeRegentV112Ns.Harness.MarkDisposed(disposedBeforeMat);

                FakeRegentV112Ns.FakeNCard maskCardDead = new FakeRegentV112Ns.FakeNCard { InstanceId = 60UL };
                maskCardDead.CanvasGroup.Material = appliedMaskMat;
                FakeRegentV112Ns.FramePatch.SetMaskForTest(maskCardDead, appliedMaskMat, disposedBeforeMat);
                FakeRegentV112Ns.FramePatch.InvokeApplyPortraitMask(maskCardDead, false);
                Assert(maskCardDead.CanvasGroup.Material == appliedMaskMat &&
                       !FakeRegentV112Ns.FramePatch.HasMaskForTest(maskCardDead),
                    "MaskState with disposed Before skips Material overwrite and removes stale record");

                FakeRegentV112Ns.FakeNCard maskCardNull = new FakeRegentV112Ns.FakeNCard { InstanceId = 61UL };
                maskCardNull.CanvasGroup.Material = appliedMaskMat;
                FakeRegentV112Ns.FramePatch.SetMaskForTest(maskCardNull, appliedMaskMat, null);
                FakeRegentV112Ns.FramePatch.InvokeApplyPortraitMask(maskCardNull, false);
                Assert(maskCardNull.CanvasGroup.Material == null &&
                       !FakeRegentV112Ns.FramePatch.HasMaskForTest(maskCardNull),
                    "MaskState with explicit null Before restores null cleanly");
            } finally {
                h.UnpatchAll(h.Id);
                RegentFrameMaskSafetyAdapter.ResetForTests();
                RegentCommon.ResetStatsForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestTextAndTinyCardScopeAndIsolation() {
            Assembly testAsm = typeof(FakeRegentV112Ns.CardTextPresentation).Assembly;
            string ns = typeof(FakeRegentV112Ns.CardTextPresentation).Namespace;
            FakeRegentV112Ns.Harness.ResetAll(true);
            RegentCommon.ResetStatsForTests();
            RegentCommon.TestValidityOverride = FakeRegentV112Ns.Harness.IsFakeObjectValid;

            // 1. Sub-adapter waiting on FrameReplacementRegistry._loaded == false
            FakeRegentV112Ns.FrameReplacementRegistry.Reset(false, 0);
            CompatConfig.ResetDefaults();
            RegentTextAndTinyCardAdapter.ResetForTests();
            Harmony hWait = new Harmony("sts2perf.regent.twait." + Guid.NewGuid().ToString("N"));
            try {
                PatchRegistry regWait = new PatchRegistry(hWait);
                RegentTextAndTinyCardAdapter.TryInstallInternal(
                    testAsm, regWait, ns,
                    typeof(FakeRegentV112Ns.FakeNCard),
                    typeof(FakeRegentV112Ns.FakeTinyCard),
                    typeof(FakeRegentV112Ns.FakeCardModel),
                    typeof(FakeRegentV112Ns.FakeCardPoolModel),
                    typeof(CardRarity),
                    null
                );
                Assert(RegentTextAndTinyCardAdapter.GetTextStatsSnapshot().Installed &&
                       !RegentTextAndTinyCardAdapter.GetTinyCardStatsSnapshot().SpoofInstalled &&
                       RegentTextAndTinyCardAdapter.GetTinyCardStatsSnapshot().SpoofStatusTag == "WaitingForInit",
                    "TextScope installs independently while TinyCard/Spoof waits for FrameReplacementRegistry._loaded");
            } finally {
                hWait.UnpatchAll(hWait.Id);
                RegentTextAndTinyCardAdapter.ResetForTests();
            }

            // 2. Full installation with 3 Ancient entries (exact match to v1.1.2 PCK!)
            FakeRegentV112Ns.FrameReplacementRegistry.Reset(true, 3);
            Harmony hRegent = new Harmony("regentCardsAnimeRework");
            Harmony hSibling = new Harmony("sts2perf.regent.tinysib." + Guid.NewGuid().ToString("N"));
            Harmony hPerf = new Harmony("sts2perf.regent.tt." + Guid.NewGuid().ToString("N"));
            try {
                Type tModel = typeof(FakeRegentV112Ns.FakeCardModel);
                Type tTiny = typeof(FakeRegentV112Ns.FakeTinyCard);
                MethodInfo mGetRarity = tModel.GetProperty("Rarity").GetGetMethod();
                MethodInfo mSpoofPost = typeof(FakeRegentV112Ns.CardUiModeSpoofPatch).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mGetBanner = tTiny.GetMethod("GetBannerColor", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo mTinyPost = typeof(FakeRegentV112Ns.TinyCardBannerColorPatch).GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mSibBanner = typeof(FakeRegentV112Ns.Harness).GetMethod("SiblingTinyBannerPostfix", BindingFlags.Public | BindingFlags.Static);
                MethodInfo mExitTree = typeof(FakeRegentV112Ns.FakeNCard).GetMethod("_ExitTree", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo mFreedPool = typeof(FakeRegentV112Ns.FakeNCard).GetMethod("OnFreedToPool", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo mTextExitPre = typeof(FakeRegentV112Ns.TextPatch).GetMethod("ExitTreePrefix", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo mTextFreedPre = typeof(FakeRegentV112Ns.TextPatch).GetMethod("FreedToPoolPrefix", BindingFlags.NonPublic | BindingFlags.Static);

                hRegent.Patch(mGetRarity, null, new HarmonyMethod(mSpoofPost));
                hSibling.Patch(mGetBanner, null, new HarmonyMethod(mSibBanner));
                hRegent.Patch(mGetBanner, null, new HarmonyMethod(mTinyPost));
                hRegent.Patch(mExitTree, new HarmonyMethod(mTextExitPre), null);
                hRegent.Patch(mFreedPool, new HarmonyMethod(mTextFreedPre), null);

                CompatConfig.ResetDefaults();
                RegentTextAndTinyCardAdapter.ResetForTests();
                PatchRegistry reg = new PatchRegistry(hPerf);
                bool any = RegentTextAndTinyCardAdapter.TryInstallInternal(
                    testAsm, reg, ns,
                    typeof(FakeRegentV112Ns.FakeNCard),
                    tTiny,
                    tModel,
                    typeof(FakeRegentV112Ns.FakeCardPoolModel),
                    typeof(CardRarity),
                    null
                );
                RegentTextScopeStats ts = RegentTextAndTinyCardAdapter.GetTextStatsSnapshot();
                RegentTinyCardScopeStats tcs = RegentTextAndTinyCardAdapter.GetTinyCardStatsSnapshot();
                Assert(any && ts.Installed &&
                       !tcs.SpoofInstalled && tcs.SpoofStatusTag == "Skipped(PreInlined)" &&
                       !tcs.BannerInstalled && tcs.BannerStatusTag == "Skipped(NoModelParam)" &&
                       tcs.AncientCardCount == 3,
                    "TextScope active while pre-inlined Spoof (Skipped(PreInlined)) and model-less TinyCard (Skipped(NoModelParam)) conservatively preserved (ancient=" + tcs.AncientCardCount + ")");

                // 2a. TextScope: unmatched no-op skips Apply + ClearAll (0 States created) with 0 B allocation!
                FakeRegentV112Ns.FakeNCard txtCard = new FakeRegentV112Ns.FakeNCard { InstanceId = 70UL };
                for (int w = 0; w < 500; w++) {
                    FakeRegentV112Ns.CardTextPresentation.Apply(txtCard, "upgrade", "", "", "", null, null, null, null);
                    FakeRegentV112Ns.CardTextPresentation.ClearAll(txtCard);
                }
                long tb0 = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 5000; k++) {
                    FakeRegentV112Ns.CardTextPresentation.Apply(txtCard, "upgrade", "", "", "", null, null, null, null);
                    FakeRegentV112Ns.CardTextPresentation.ClearAll(txtCard);
                }
                long textNoOpBytes = GC.GetAllocatedBytesForCurrentThread() - tb0;
                txtCard._ExitTree();
                txtCard.OnFreedToPool();
                long clearSkipAfterHooks = RegentTextAndTinyCardAdapter.GetTextStatsSnapshot().ClearAllSkipCalls;
                Console.WriteLine("[INFO] Release JIT probe: TextClearAll via ExitTree/OnFreedToPool -> clearBody=" +
                    FakeRegentV112Ns.Harness.TextOriginalClearAllBodies + ", clearSkipStat=" + clearSkipAfterHooks +
                    ", textNoOpAlloc5k=" + textNoOpBytes + " B");
                Assert(textNoOpBytes == 0 &&
                       FakeRegentV112Ns.Harness.TextOriginalApplyBodies == 0 &&
                       FakeRegentV112Ns.Harness.TextOriginalClearAllBodies == 0 &&
                       !FakeRegentV112Ns.CardTextPresentation.HasStateForTest(txtCard),
                    "Unmatched no-op text skips Apply & ClearAll completely with 0 B allocated (got " + textNoOpBytes + " B)");

                // Add-on upgrade preview (non-empty) passes through, creates State, AND reset (empty) STILL runs cleanup because State exists!
                FakeRegentV112Ns.FormattedTextDocument fmtDoc = new FakeRegentV112Ns.FormattedTextDocument { HasFormatting = true };
                FakeRegentV112Ns.CardTextPresentation.Apply(txtCard, "upgrade", "CustomTitle", "", "", fmtDoc, null, null, null);
                Assert(FakeRegentV112Ns.Harness.TextOriginalApplyBodies == 1 && FakeRegentV112Ns.CardTextPresentation.HasStateForTest(txtCard),
                    "Non-empty/formatted upgrade preview creates State cleanly");
                FakeRegentV112Ns.CardTextPresentation.Apply(txtCard, "upgrade", "", "", "", null, null, null, null);
                Assert(FakeRegentV112Ns.Harness.TextOriginalApplyBodies == 2,
                    "Subsequent reset when node has prior State passes through to cleanup path");
                FakeRegentV112Ns.CardTextPresentation.ClearAll(txtCard);
                Assert(FakeRegentV112Ns.Harness.TextOriginalClearAllBodies == 1 && !FakeRegentV112Ns.CardTextPresentation.HasStateForTest(txtCard),
                    "ClearAll runs when State existed and removes State cleanly");

                // 2b. NTinyCard / TinyCardBannerColorPatch retains original behavior cleanly (no ambient thread-static hooks mounted)!
                FakeRegentV112Ns.FakeCardModel lakeTinyModel = new FakeRegentV112Ns.LakeStrike("St2bs.LakeStrike") { RawRarity = CardRarity.Common };
                FakeRegentV112Ns.FakeCardModel sovTinyModel = new FakeRegentV112Ns.SovereignBlade("MegaCrit.Sts2.Core.Models.Cards.SovereignBlade") { RawRarity = CardRarity.Token };
                FakeRegentV112Ns.FakeTinyCard tiny = new FakeRegentV112Ns.FakeTinyCard();
                tiny.SetCard(lakeTinyModel);
                Assert(FakeRegentV112Ns.Harness.TinyBannerPostfixCalls == 1 &&
                       !RegentCommon.HasAnyHarmonyPatchOnMethod(tTiny.GetMethod("SetCard", BindingFlags.Public | BindingFlags.Instance)) &&
                       !RegentCommon.HasAnyHarmonyPatchOnMethod(tTiny.GetMethod("Set", BindingFlags.Public | BindingFlags.Instance)),
                    "NTinyCard leaves original logic untouched without mounting global/ambient context hooks");
                tiny.SetCard(sovTinyModel);
                tiny.Set(new FakeRegentV112Ns.FakeCardPoolModel(), CardType.Attack, CardRarity.Rare);
                Assert(FakeRegentV112Ns.Harness.TinyBannerPostfixCalls == 3, "NTinyCard calls flow cleanly through original chain");
            } finally {
                hPerf.UnpatchAll(hPerf.Id);
                hSibling.UnpatchAll(hSibling.Id);
                hRegent.UnpatchAll(hRegent.Id);
                RegentTextAndTinyCardAdapter.ResetForTests();
                RegentCommon.ResetStatsForTests();
                CompatConfig.ResetDefaults();
            }

            // 3. Disabled switch still disables both cleanly
            FakeRegentV112Ns.FrameReplacementRegistry.Reset(true, 3);
            Harmony hDis = new Harmony("sts2perf.regent.tdis." + Guid.NewGuid().ToString("N"));
            try {
                CompatConfig.ResetDefaults();
                int appC, ignC;
                CompatConfig.ApplyConfigLines(new string[] { "EnableRegentTinyCardScope=false" }, out appC, out ignC);
                RegentTextAndTinyCardAdapter.ResetForTests();
                PatchRegistry regDis = new PatchRegistry(hDis);
                RegentTextAndTinyCardAdapter.TryInstallInternal(
                    testAsm, regDis, ns,
                    typeof(FakeRegentV112Ns.FakeNCard),
                    typeof(FakeRegentV112Ns.FakeTinyCard),
                    typeof(FakeRegentV112Ns.FakeCardModel),
                    typeof(FakeRegentV112Ns.FakeCardPoolModel),
                    typeof(CardRarity),
                    null
                );
                RegentTextScopeStats tsDis = RegentTextAndTinyCardAdapter.GetTextStatsSnapshot();
                RegentTinyCardScopeStats tcsDis = RegentTextAndTinyCardAdapter.GetTinyCardStatsSnapshot();
                Assert(tsDis.Installed && tcsDis.SpoofStatusTag == "Disabled" && tcsDis.BannerStatusTag == "Disabled",
                    "TinyCard disabled state isolates cleanly without affecting TextScope");
            } finally {
                hDis.UnpatchAll(hDis.Id);
                RegentTextAndTinyCardAdapter.ResetForTests();
                RegentCommon.ResetStatsForTests();
                CompatConfig.ResetDefaults();
            }
        }

        private static void TestRealLiveRegentAndTinyCardDlls() {
            string regentDll = Program.ResolveWorkshopModDll("RegentV112_LiveDll", @"3747626664\RegentCardsAnimeRework.dll");
            if (string.IsNullOrEmpty(regentDll)) {
                return;
            }
            Assembly regAsm = Assembly.LoadFrom(regentDll);
            Type nCard = typeof(MegaCrit.Sts2.Core.Nodes.Cards.NCard);
            Type rectType = typeof(Godot.TextureRect);
            Type texType = typeof(Godot.Texture2D);
            Type tinyCard = typeof(MegaCrit.Sts2.Core.Nodes.Cards.NTinyCard);
            Type cardModel = typeof(MegaCrit.Sts2.Core.Models.CardModel);
            Type cardPool = typeof(MegaCrit.Sts2.Core.Models.CardPoolModel);

            // 1. TextureCache IL checks
            string reason;
            Type[] cacheTypes = new Type[] {
                regAsm.GetType("regentCardsAnimeRework.CardReplacementRegistry", false),
                regAsm.GetType("regentCardsAnimeRework.CardReplacementRegistry", false),
                regAsm.GetType("regentCardsAnimeRework.AnimationReplacementRegistry", false),
                regAsm.GetType("regentCardsAnimeRework.RandomReplacementRegistry", false),
                regAsm.GetType("regentCardsAnimeRework.CustomFrameRuntime", false)
            };
            string[] cacheMethods = new string[] { "TryGetTexture", "TryGetUpgradeTexture", "LoadTexture", "LoadTexture", "Load" };
            string[] cacheFields = new string[] { "TextureCache", "TextureCache", "TextureCache", "TextureCache", "Textures" };
            Type[][] cacheParams = new Type[][] {
                new Type[] { typeof(string), texType.MakeByRefType() },
                new Type[] { typeof(string), typeof(bool), texType.MakeByRefType() },
                new Type[] { typeof(string) },
                new Type[] { typeof(string) },
                new Type[] { typeof(string) }
            };
            for (int i = 0; i < cacheTypes.Length; i++) {
                Assert(cacheTypes[i] != null, "Live cache type resolved: " + i);
                MethodInfo m = cacheTypes[i].GetMethod(cacheMethods[i], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, cacheParams[i], null);
                FieldInfo f = cacheTypes[i].GetField(cacheFields[i], BindingFlags.NonPublic | BindingFlags.Static);
                Assert(m != null && f != null, "Live cache method/field resolved: " + cacheMethods[i]);
                List<CodeInstruction> il = PatchProcessor.GetOriginalInstructions(m);
                Assert(RegentCommon.CountAndRewriteDictTryGet(il, typeof(string), texType, f, null, out reason) == 1,
                    "Live DLL 1x TryGetValue verified on " + cacheTypes[i].Name + "." + m.Name + " (" + reason + ")");
            }

            // 2. PortraitPatch safety site counts & 3. Portrait forwarders (supports v1.1.2 PortraitState and v53B410DE+ PortraitDefaults/GuardPortraitUpdate)
            Type portPatch = regAsm.GetType("regentCardsAnimeRework.PortraitPatch", false);
            Type portState = portPatch.GetNestedType("PortraitState", BindingFlags.Public | BindingFlags.NonPublic);
            Type portDefaults = portPatch.GetNestedType("PortraitDefaults", BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo mTryRep = portPatch.GetMethod("TryReplacePortrait", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard }, null);
            MethodInfo mTryOvr = portPatch.GetMethod("TryOverridePortraitTexture", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard }, null);
            MethodInfo mApp = portPatch.GetMethod("ApplyPortraitTexture", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { rectType, texType }, null);
            MethodInfo mUpdateVisPost = portPatch.GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mEnterPost = portPatch.GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mSetTexPost = portPatch.GetMethod("SetPortraitTexturePostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mVerifySites = typeof(RegentPortraitAdapter).GetMethod("VerifyPortraitRewriteSites", BindingFlags.NonPublic | BindingFlags.Static);
            Assert(mTryRep != null && mTryOvr != null && mApp != null && mUpdateVisPost != null && mEnterPost != null && mSetTexPost != null && mVerifySites != null,
                "Resolved core live PortraitPatch methods");

            string portraitLayoutTag;
            if (portState != null) {
                portraitLayoutTag = "v1.1.2-PortraitState";
                Type dictState = typeof(Dictionary<,>).MakeGenericType(new Type[] { typeof(string), portState });
                MethodInfo mRem = portPatch.GetMethod("RememberDefaultState", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(string), rectType, dictState }, null);
                MethodInfo mRes = portPatch.GetMethod("RestoreDefaultState", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(string), rectType, dictState }, null);
                MethodInfo mClr = portPatch.GetMethod("ClearGeneratedTextureIfUnrestored", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(string), rectType, dictState }, null);
                Assert(mRem != null && mRes != null && mClr != null, "Resolved legacy PortraitPatch state methods");
                object[] repArgs = new object[] { PatchProcessor.GetOriginalInstructions(mTryRep), mRem, mRes, mClr, mApp, 2, 2, 2, 2, null };
                Assert((bool)mVerifySites.Invoke(null, repArgs), "Live TryReplacePortrait site counts match (2/2/2/2): " + repArgs[9]);
                object[] ovrArgs = new object[] { PatchProcessor.GetOriginalInstructions(mTryOvr), mRem, mRes, mClr, mApp, 0, 0, 0, 2, null };
                Assert((bool)mVerifySites.Invoke(null, ovrArgs), "Live TryOverridePortraitTexture site counts match (0/0/0/2): " + ovrArgs[9]);

                Assert(RegentCommon.VerifySingleArgForwardingIl(mUpdateVisPost, mTryRep, null, out reason),
                    "Live PortraitPatch.UpdateVisualsPostfix verified (" + reason + ")");
                Assert(RegentCommon.VerifySingleArgForwardingIl(mEnterPost, mTryRep, null, out reason),
                    "Live PortraitPatch.EnterTreePostfix verified (" + reason + ")");
                Assert(RegentCommon.VerifySingleArgForwardingIl(mSetTexPost, mTryOvr, null, out reason),
                    "Live PortraitPatch.SetPortraitTexturePostfix verified (" + reason + ")");
            } else {
                portraitLayoutTag = "PortraitDefaults+Guard";
                Assert(portDefaults != null, "Live PortraitDefaults nested type resolved when PortraitState absent");
                FieldInfo fNodeDef = portPatch.GetField("NodeDefaults", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                Assert(fNodeDef != null && fNodeDef.FieldType.IsGenericType &&
                       fNodeDef.FieldType.GetGenericTypeDefinition() == typeof(ConditionalWeakTable<,>) &&
                       fNodeDef.GetValue(null) != null,
                    "Live PortraitPatch.NodeDefaults ConditionalWeakTable verified");
                MethodInfo mRestorePortraits = portPatch.GetMethod("RestoreDefaultPortraits", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard, rectType, rectType, cardModel }, null);
                MethodInfo mRestorePortraitSingle = portPatch.GetMethod("RestoreDefaultPortrait", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { rectType, texType, typeof(Godot.TextureRect.StretchModeEnum) }, null);
                MethodInfo mGuardUpdate = portPatch.GetMethod("GuardPortraitUpdate", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard, typeof(bool) }, null);
                Assert(mRestorePortraits != null && mRestorePortraitSingle != null && mGuardUpdate != null,
                    "Resolved PortraitDefaults restore methods & GuardPortraitUpdate");

                MethodInfo mHasUnsafe = typeof(RegentPortraitAdapter).GetMethod("HasTextureOrGodotObjectMember", BindingFlags.NonPublic | BindingFlags.Static);
                object[] unsafeArgs = new object[] { portDefaults, texType, null };
                Assert(!(bool)mHasUnsafe.Invoke(null, unsafeArgs), "Live PortraitDefaults contains zero Texture2D/GodotObject fields/props: " + unsafeArgs[2]);

                List<CodeInstruction> repIl = PatchProcessor.GetOriginalInstructions(mTryRep);
                List<CodeInstruction> ovrIl = PatchProcessor.GetOriginalInstructions(mTryOvr);
                object[] repArgs = new object[] { repIl, null, null, null, mApp, 0, 0, 0, 2, null };
                Assert((bool)mVerifySites.Invoke(null, repArgs), "Live TryReplacePortrait site counts match (0/0/0/2): " + repArgs[9]);
                object[] ovrArgs = new object[] { ovrIl, null, null, null, mApp, 0, 0, 0, 2, null };
                Assert((bool)mVerifySites.Invoke(null, ovrArgs), "Live TryOverridePortraitTexture site counts match (0/0/0/2): " + ovrArgs[9]);
                MethodInfo mCountCalls = typeof(RegentPortraitAdapter).GetMethod("CountExactMethodCalls", BindingFlags.NonPublic | BindingFlags.Static);
                Assert((int)mCountCalls.Invoke(null, new object[] { repIl, mRestorePortraits }) == 1 &&
                       (int)mCountCalls.Invoke(null, new object[] { ovrIl, mRestorePortraits }) == 0,
                    "Live TryReplacePortrait/TryOverridePortraitTexture RestoreDefaultPortraits counts match (1/0)");

                Assert(RegentCommon.VerifyBoolArgForwardingIl(mUpdateVisPost, mGuardUpdate, false, null, out reason),
                    "Live PortraitPatch.UpdateVisualsPostfix -> GuardPortraitUpdate(false) verified (" + reason + ")");
                Assert(RegentCommon.VerifyBoolArgForwardingIl(mEnterPost, mGuardUpdate, false, null, out reason),
                    "Live PortraitPatch.EnterTreePostfix -> GuardPortraitUpdate(false) verified (" + reason + ")");
                Assert(RegentCommon.VerifyBoolArgForwardingIl(mSetTexPost, mGuardUpdate, true, null, out reason),
                    "Live PortraitPatch.SetPortraitTexturePostfix -> GuardPortraitUpdate(true) verified (" + reason + ")");
                Assert(RegentCommon.VerifyGuardPortraitUpdateIl(mGuardUpdate, mTryRep, mTryOvr, null, out reason),
                    "Live PortraitPatch.GuardPortraitUpdate IL verified (" + reason + ")");
            }

            // Verify real TryInstallPortraitSafety installs cleanly on the live Regent DLL (and unpatches cleanly)
            CompatConfig.ResetDefaults();
            int appCfgLive, ignCfgLive;
            CompatConfig.ApplyConfigLines(new string[] {
                "EnableRegentTextureCacheSafety=false",
                "EnableRegentPortraitSafety=true",
                "EnableRegentFontLookup=false",
                "EnableRegentPortraitScope=false"
            }, out appCfgLive, out ignCfgLive);
            RegentPortraitAdapter.ResetForTests();
            Harmony hLiveSafety = new Harmony("Sts2PerfCompatFix.Test.LivePortraitSafety");
            PatchRegistry regLiveSafety = new PatchRegistry(hLiveSafety);
            try {
                bool installedLiveSafety = RegentPortraitAdapter.TryInstall(regAsm, regLiveSafety);
                RegentPortraitSafetyStats liveSafetyStats = RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot();
                Assert(installedLiveSafety && liveSafetyStats.Installed && liveSafetyStats.StatusTag == "Active(Transpiled)",
                    "Real Workshop RegentCardsAnimeRework.dll installs RegentPortraitSafety cleanly: " + liveSafetyStats.StatusTag + " / " + liveSafetyStats.FailureReason);
            } finally {
                hLiveSafety.UnpatchAll(hLiveSafety.Id);
                RegentPortraitAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }

            Type cfType = regAsm.GetType("regentCardsAnimeRework.CustomFrameRuntime", false);
            Type fpType = regAsm.GetType("regentCardsAnimeRework.FramePatch", false);
            Type ctpType = regAsm.GetType("regentCardsAnimeRework.CardTextPresentation", false);
            Type docType = regAsm.GetType("regentCardsAnimeRework.FormattedTextDocument", false);
            Type spoofType = regAsm.GetType("regentCardsAnimeRework.CardUiModeSpoofPatch", false);
            Type tinyPatchType = regAsm.GetType("regentCardsAnimeRework.TinyCardBannerColorPatch", false);
            Type animRegType = regAsm.GetType("regentCardsAnimeRework.AnimationReplacementRegistry", false);

            MethodInfo mCfRestore = cfType.GetMethod("Restore", BindingFlags.Public | BindingFlags.Static, null, new Type[] { nCard }, null);
            MethodInfo mApplyMask = fpType.GetMethod("ApplyPortraitMask", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard, typeof(bool) }, null);
            Assert(mCfRestore != null && mApplyMask != null, "Live CustomFrameRuntime.Restore & FramePatch.ApplyPortraitMask resolved");

            MethodInfo setTexSetter = rectType.GetProperty("Texture").GetSetMethod();
            MethodInfo setMatSetter = typeof(Godot.CanvasItem).GetProperty("Material").GetSetMethod();
            int cfTexCount, cfMatCount, maskMatCount, unusedCount;
            RegentCommon.CountAndRewriteMethodCalls(PatchProcessor.GetOriginalInstructions(mCfRestore), setTexSetter, setTexSetter, setMatSetter, setMatSetter, null, out cfTexCount, out cfMatCount, out reason);
            Assert(cfTexCount == 1 && cfMatCount == 1, "Live CustomFrameRuntime.Restore setter site counts match (1 set_Texture, 1 set_Material): got (" + cfTexCount + "," + cfMatCount + ")");
            RegentCommon.CountAndRewriteMethodCalls(PatchProcessor.GetOriginalInstructions(mApplyMask), setMatSetter, setMatSetter, null, null, null, out maskMatCount, out unusedCount, out reason);
            Assert(maskMatCount == 2, "Live FramePatch.ApplyPortraitMask setter site count matches (2 set_Material): got " + maskMatCount);

            // AnimationReplacementRegistry live members & Frame/Entry/Session/Binding delegates
            Type animSessType = animRegType.GetNestedType("AnimationSession", BindingFlags.Public | BindingFlags.NonPublic);
            Type animBndType = animRegType.GetNestedType("AnimationBinding", BindingFlags.Public | BindingFlags.NonPublic);
            Type animEntType = animRegType.GetNestedType("AnimationEntry", BindingFlags.Public | BindingFlags.NonPublic);
            Type animFrmType = animRegType.GetNestedType("AnimationFrame", BindingFlags.Public | BindingFlags.NonPublic);
            Assert(animSessType != null && animBndType != null && animEntType != null && animFrmType != null &&
                   animRegType.GetMethod("Bind", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) != null &&
                   animRegType.GetMethod("ApplyCurrentFrame", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static) != null &&
                   animRegType.GetMethod("Tick", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(double) }, null) != null,
                "Live AnimationReplacementRegistry nested types and Bind/ApplyCurrentFrame/Tick methods verified");

            Assert(ctpType.GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard, typeof(string), typeof(string), typeof(string), typeof(string), docType, docType, docType, typeof(bool?) }, null) != null,
                "Live CardTextPresentation.Apply verified");
            Assert(ctpType.GetMethod("ClearAll", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { nCard }, null) != null,
                "Live CardTextPresentation.ClearAll verified");
            Assert(spoofType.GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { cardModel, typeof(CardRarity).MakeByRefType() }, null) != null,
                "Live CardUiModeSpoofPatch.Postfix verified");
            Assert(tinyPatchType.GetMethod("Postfix", BindingFlags.NonPublic | BindingFlags.Static, null, new Type[] { typeof(Godot.Color).MakeByRefType(), typeof(CardRarity) }, null) != null,
                "Live TinyCardBannerColorPatch.Postfix verified");
            Assert(tinyCard.GetMethod("SetCard", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { cardModel }, null) != null &&
                   tinyCard.GetMethod("GetBannerColor", BindingFlags.NonPublic | BindingFlags.Instance, null, new Type[] { typeof(CardRarity) }, null) != null,
                "Live sts2.dll NTinyCard methods verified");

            Console.WriteLine("[INFO] Verified real RegentCardsAnimeRework.dll (" + portraitLayoutTag + ") Portrait, Anim, CustomFrame(1/1), Mask(2), Text, Spoof, and sts2.dll NTinyCard IL morphologies.");
        }

        private static void TestPortraitDefaultsAndGuardForwarderLifecycle() {
            Assembly testAsm = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).Assembly;
            Type nCard = typeof(FakeRegentV113PortraitDefaultsNs.FakeNCard113);
            Type rectType = typeof(FakeRegentV113PortraitDefaultsNs.FakeTextureRect113);
            Type texType = typeof(FakeRegentV113PortraitDefaultsNs.FakeTexture113);
            FakePortraitDefaultsAccessor accessor = new FakePortraitDefaultsAccessor();

            // 0. Guard/Forwarder IL verifier negative & positive self-checks
            string reason;
            MethodInfo mUpd = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("UpdateVisualsPostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mSet = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("SetPortraitTexturePostfix", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mGuard = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("GuardPortraitUpdate", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mRep = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("TryReplacePortrait", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mOvr = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("TryOverridePortraitTexture", BindingFlags.NonPublic | BindingFlags.Static);
            MethodInfo mBadGuard = typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("MutatedGuardForNegativeTest", BindingFlags.NonPublic | BindingFlags.Static);
            Assert(RegentCommon.VerifyBoolArgForwardingIl(mUpd, mGuard, false, null, out reason), "Fake bool forwarder (false) passes");
            Assert(!RegentCommon.VerifyBoolArgForwardingIl(mUpd, mGuard, true, null, out reason), "Fake bool forwarder rejects wrong bool constant");
            Assert(RegentCommon.VerifyBoolArgForwardingIl(mSet, mGuard, true, null, out reason), "Fake bool forwarder (true) passes");
            Assert(RegentCommon.VerifyGuardPortraitUpdateIl(mGuard, mRep, mOvr, null, out reason), "Fake GuardPortraitUpdate passes IL verification");
            Assert(!RegentCommon.VerifyGuardPortraitUpdateIl(mBadGuard, mRep, mOvr, null, out reason), "Mutated GuardPortraitUpdate calling extra helper fails closed");
            Assert(!RegentCommon.VerifyGuardPortraitUpdateIl(mGuard, mOvr, mRep, null, out reason), "Swapped TryReplace/TryOverride targets in GuardPortraitUpdate fails closed (" + reason + ")");
            bool invertedBranchChanged = false;
            bool invertedBranchAccepted = RegentCommon.VerifyGuardPortraitUpdateIl(
                mGuard,
                mRep,
                mOvr,
                delegate(MethodBase method) {
                    List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                    for (int i = 0; i < instructions.Count; i++) {
                        CodeInstruction ci = instructions[i];
                        if (ci.opcode == OpCodes.Brfalse_S) { ci.opcode = OpCodes.Brtrue_S; invertedBranchChanged = true; break; }
                        if (ci.opcode == OpCodes.Brtrue_S) { ci.opcode = OpCodes.Brfalse_S; invertedBranchChanged = true; break; }
                        if (ci.opcode == OpCodes.Brfalse) { ci.opcode = OpCodes.Brtrue; invertedBranchChanged = true; break; }
                        if (ci.opcode == OpCodes.Brtrue) { ci.opcode = OpCodes.Brfalse; invertedBranchChanged = true; break; }
                    }
                    return instructions;
                },
                out reason
            );
            Assert(invertedBranchChanged && !invertedBranchAccepted,
                "Inverted conditional branch in GuardPortraitUpdate fails closed (" + reason + ")");

            // [P2 Regression] Redirecting fallthrough branch exit to the taken branch (both calls on one path) must fail closed
            bool alteredFallthroughToTaken = false;
            bool fallthroughToTakenAccepted = RegentCommon.VerifyGuardPortraitUpdateIl(
                mGuard,
                mRep,
                mOvr,
                delegate(MethodBase method) {
                    List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                    int cond = instructions.FindIndex(delegate(CodeInstruction ci) {
                        return ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse ||
                               ci.opcode == OpCodes.Brtrue_S || ci.opcode == OpCodes.Brtrue;
                    });
                    if (cond < 0 || !(instructions[cond].operand is Label)) return instructions;
                    Label taken = (Label)instructions[cond].operand;
                    for (int idx = cond + 1; idx < instructions.Count && (instructions[idx].labels == null || !instructions[idx].labels.Contains(taken)); idx++) {
                        CodeInstruction ci = instructions[idx];
                        if (ci.opcode == OpCodes.Br || ci.opcode == OpCodes.Br_S ||
                            ci.opcode == OpCodes.Leave || ci.opcode == OpCodes.Leave_S) {
                            ci.opcode = OpCodes.Br_S;
                            ci.operand = taken;
                            alteredFallthroughToTaken = true;
                            break;
                        }
                    }
                    return instructions;
                },
                out reason
            );
            Assert(alteredFallthroughToTaken && !fallthroughToTakenAccepted,
                "Fallthrough exit redirected to taken branch fails closed (" + reason + ")");

            // [P2 Regression] Redirecting taken branch exit back to the fallthrough call must fail closed
            bool alteredTakenToFallthrough = false;
            bool takenToFallthroughAccepted = RegentCommon.VerifyGuardPortraitUpdateIl(
                mGuard,
                mRep,
                mOvr,
                delegate(MethodBase method) {
                    List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                    int cond = instructions.FindIndex(delegate(CodeInstruction ci) {
                        return ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse ||
                               ci.opcode == OpCodes.Brtrue_S || ci.opcode == OpCodes.Brtrue;
                    });
                    if (cond < 0 || !(instructions[cond].operand is Label) || cond + 1 >= instructions.Count) return instructions;
                    Label taken = (Label)instructions[cond].operand;
                    int takenIdx = instructions.FindIndex(delegate(CodeInstruction ci) {
                        return ci.labels != null && ci.labels.Contains(taken);
                    });
                    if (takenIdx < 0) return instructions;
                    Label fallthroughLbl = new DynamicMethod("p2_taken_to_fallthrough", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
                    if (instructions[cond + 1].labels == null) instructions[cond + 1].labels = new List<Label>();
                    instructions[cond + 1].labels.Add(fallthroughLbl);
                    for (int idx = takenIdx; idx < instructions.Count; idx++) {
                        CodeInstruction ci = instructions[idx];
                        if (ci.opcode == OpCodes.Br || ci.opcode == OpCodes.Br_S ||
                            ci.opcode == OpCodes.Leave || ci.opcode == OpCodes.Leave_S) {
                            ci.opcode = OpCodes.Br_S;
                            ci.operand = fallthroughLbl;
                            alteredTakenToFallthrough = true;
                            break;
                        }
                    }
                    return instructions;
                },
                out reason
            );
            Assert(alteredTakenToFallthrough && !takenToFallthroughAccepted,
                "Taken branch exit redirected to fallthrough call fails closed (" + reason + ")");

            // [P2 Regression] Redirecting fallthrough exit into catch handler must fail closed
            bool alteredToCatch = false;
            bool jumpToCatchAccepted = RegentCommon.VerifyGuardPortraitUpdateIl(
                mGuard,
                mRep,
                mOvr,
                delegate(MethodBase method) {
                    List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                    int cond = instructions.FindIndex(delegate(CodeInstruction ci) {
                        return ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse ||
                               ci.opcode == OpCodes.Brtrue_S || ci.opcode == OpCodes.Brtrue;
                    });
                    int catchIdx = instructions.FindIndex(delegate(CodeInstruction ci) {
                        if (ci.blocks == null) return false;
                        for (int b = 0; b < ci.blocks.Count; b++) {
                            if (ci.blocks[b].blockType == ExceptionBlockType.BeginCatchBlock) return true;
                        }
                        return false;
                    });
                    if (cond < 0 || catchIdx < 0 || !(instructions[cond].operand is Label)) return instructions;
                    Label taken = (Label)instructions[cond].operand;
                    Label catchLbl = new DynamicMethod("p2_to_catch", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
                    if (instructions[catchIdx].labels == null) instructions[catchIdx].labels = new List<Label>();
                    instructions[catchIdx].labels.Add(catchLbl);
                    for (int idx = cond + 1; idx < instructions.Count && (instructions[idx].labels == null || !instructions[idx].labels.Contains(taken)); idx++) {
                        CodeInstruction ci = instructions[idx];
                        if (ci.opcode == OpCodes.Br || ci.opcode == OpCodes.Br_S ||
                            ci.opcode == OpCodes.Leave || ci.opcode == OpCodes.Leave_S) {
                            ci.opcode = OpCodes.Leave_S;
                            ci.operand = catchLbl;
                            alteredToCatch = true;
                            break;
                        }
                    }
                    return instructions;
                },
                out reason
            );
            Assert(alteredToCatch && !jumpToCatchAccepted,
                "Fallthrough exit redirected into catch handler fails closed (" + reason + ")");

            // [P2 Regression] Redirecting fallthrough exit into a backward cycle must fail closed
            bool alteredCycle = false;
            bool cycleAccepted = RegentCommon.VerifyGuardPortraitUpdateIl(
                mGuard,
                mRep,
                mOvr,
                delegate(MethodBase method) {
                    List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                    int cond = instructions.FindIndex(delegate(CodeInstruction ci) {
                        return ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse ||
                               ci.opcode == OpCodes.Brtrue_S || ci.opcode == OpCodes.Brtrue;
                    });
                    if (cond < 0 || !(instructions[cond].operand is Label)) return instructions;
                    Label taken = (Label)instructions[cond].operand;
                    Label loopLbl = new DynamicMethod("p2_cycle", typeof(void), Type.EmptyTypes).GetILGenerator().DefineLabel();
                    if (instructions[0].labels == null) instructions[0].labels = new List<Label>();
                    instructions[0].labels.Add(loopLbl);
                    for (int idx = cond + 1; idx < instructions.Count && (instructions[idx].labels == null || !instructions[idx].labels.Contains(taken)); idx++) {
                        CodeInstruction ci = instructions[idx];
                        if (ci.opcode == OpCodes.Br || ci.opcode == OpCodes.Br_S ||
                            ci.opcode == OpCodes.Leave || ci.opcode == OpCodes.Leave_S) {
                            ci.opcode = OpCodes.Br_S;
                            ci.operand = loopLbl;
                            alteredCycle = true;
                            break;
                        }
                    }
                    return instructions;
                },
                out reason
            );
            Assert(alteredCycle && !cycleAccepted,
                "Fallthrough exit creating a backward cycle fails closed (" + reason + ")");

            // [P2 Regression] Removing branch separation (replacing fallthrough exit with nop) must fail closed
            bool removedSep = false;
            bool removedSepAccepted = RegentCommon.VerifyGuardPortraitUpdateIl(
                mGuard,
                mRep,
                mOvr,
                delegate(MethodBase method) {
                    List<CodeInstruction> instructions = PatchProcessor.GetOriginalInstructions(method);
                    int cond = instructions.FindIndex(delegate(CodeInstruction ci) {
                        return ci.opcode == OpCodes.Brfalse_S || ci.opcode == OpCodes.Brfalse ||
                               ci.opcode == OpCodes.Brtrue_S || ci.opcode == OpCodes.Brtrue;
                    });
                    if (cond < 0 || !(instructions[cond].operand is Label)) return instructions;
                    Label taken = (Label)instructions[cond].operand;
                    for (int idx = cond + 1; idx < instructions.Count && (instructions[idx].labels == null || !instructions[idx].labels.Contains(taken)); idx++) {
                        CodeInstruction ci = instructions[idx];
                        if (ci.opcode == OpCodes.Br || ci.opcode == OpCodes.Br_S ||
                            ci.opcode == OpCodes.Leave || ci.opcode == OpCodes.Leave_S) {
                            ci.opcode = OpCodes.Nop;
                            ci.operand = null;
                            removedSep = true;
                            break;
                        }
                    }
                    return instructions;
                },
                out reason
            );
            Assert(removedSep && !removedSepAccepted,
                "Missing branch separation (nop fallthrough exit) fails closed (" + reason + ")");

            // 1. Safety-only mode on PortraitDefaults + GuardPortraitUpdate (EnableRegentPortraitScope = false)
            FakeRegentV113PortraitDefaultsNs.Harness113.ResetAll(true);
            RegentCommon.ResetStatsForTests();
            RegentCommon.TestValidityOverride = FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid;
            RegentPortraitAdapter.ResetForTests();
            CompatConfig.ResetDefaults();
            int appCfg1, ignCfg1;
            CompatConfig.ApplyConfigLines(new string[] {
                "EnableRegentFontLookup=false",
                "EnableRegentTextureCacheSafety=false",
                "EnableRegentPortraitSafety=true",
                "EnableRegentPortraitScope=false"
            }, out appCfg1, out ignCfg1);

            Harmony h1 = new Harmony("Sts2PerfCompatFix.Test.PortraitDefaultsSafetyOnly");
            PatchRegistry r1 = new PatchRegistry(h1);
            try {
                MethodInfo vUpd = nCard.GetMethod("UpdateVisuals", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo vEnt = nCard.GetMethod("_EnterTree", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo vSet = nCard.GetMethod("SetPortraitTexture", BindingFlags.Public | BindingFlags.Instance);
                h1.Patch(vUpd, postfix: new HarmonyMethod(mUpd));
                h1.Patch(vEnt, postfix: new HarmonyMethod(typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                h1.Patch(vSet, postfix: new HarmonyMethod(mSet));

                Assert(RegentPortraitAdapter.TryInstallInternal(testAsm, r1, "FakeRegentV113PortraitDefaultsNs", nCard, rectType, texType, null, accessor, Thread.CurrentThread.ManagedThreadId),
                    "PortraitDefaults safety-only adapter installs cleanly");
                RegentPortraitSafetyStats s1 = RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot();
                Assert(s1.Installed && s1.StatusTag == "Active(Transpiled)", "Safety-only StatusTag Active(Transpiled): " + s1.FailureReason);

                // Seed a disposed texture in CardReplacementRegistry TextureCache and verify both TryReplacePortrait & TryOverridePortraitTexture skip safely!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 deadTex = new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "DisposedSovTex" };
                FakeRegentV113PortraitDefaultsNs.Harness113.MarkDisposed(deadTex);
                FakeRegentV113PortraitDefaultsNs.CardReplacementRegistry.SeedCache("sov.png", deadTex);

                FakeRegentV113PortraitDefaultsNs.FakeTexture113 origCardTex = new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "VanillaSovOrig" };
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 safeCard = new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 500UL };
                safeCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                safeCard.Model = new FakeRegentV113PortraitDefaultsNs.FakeCardModel113("SovereignBlade") { PortraitTex = origCardTex };
                safeCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                safeCard.SetPortraitTexture(new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "InspectVanilla" });
                RegentPortraitSafetyStats afterDead = RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot();
                Assert(afterDead.SkippedDisposed >= 4 && !FakeRegentV113PortraitDefaultsNs.PortraitPatch.FailureLogged,
                    "SafeApplyPortraitTexture skipped all 4 disposed ApplyPortraitTexture sites without exceptions (skipped=" + afterDead.SkippedDisposed + ")");
                // Inspect SetPortraitTexture preserved its valid InspectVanilla texture without clobbering with disposed deadTex
                Assert(safeCard._portrait.Texture != deadTex && safeCard._portrait.Texture.Name == "InspectVanilla",
                    "Disposed replacement texture did not overwrite valid TextureRect");
            } finally {
                h1.UnpatchAll(h1.Id);
                RegentPortraitAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }

            // 2. Full Safety + Scope on PortraitDefaults + GuardPortraitUpdate + realistic NCard.UpdateVisuals -> UpdatePortrait()
            FakeRegentV113PortraitDefaultsNs.Harness113.ResetAll(true);
            RegentCommon.ResetStatsForTests();
            RegentCommon.TestValidityOverride = FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid;
            RegentPortraitAdapter.ResetForTests();
            CompatConfig.ResetDefaults();
            int appCfg2, ignCfg2;
            CompatConfig.ApplyConfigLines(new string[] {
                "EnableRegentFontLookup=true",
                "EnableRegentTextureCacheSafety=true",
                "EnableRegentPortraitSafety=true",
                "EnableRegentPortraitScope=true"
            }, out appCfg2, out ignCfg2);

            Harmony h2 = new Harmony("Sts2PerfCompatFix.Test.PortraitDefaultsFullScope");
            PatchRegistry r2 = new PatchRegistry(h2);
            try {
                MethodInfo vUpd = nCard.GetMethod("UpdateVisuals", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo vEnt = nCard.GetMethod("_EnterTree", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo vSet = nCard.GetMethod("SetPortraitTexture", BindingFlags.Public | BindingFlags.Instance);
                h2.Patch(vUpd, postfix: new HarmonyMethod(mUpd));
                h2.Patch(vEnt, postfix: new HarmonyMethod(typeof(FakeRegentV113PortraitDefaultsNs.PortraitPatch).GetMethod("EnterTreePostfix", BindingFlags.NonPublic | BindingFlags.Static)));
                h2.Patch(vSet, postfix: new HarmonyMethod(mSet));

                Assert(RegentPortraitAdapter.TryInstallInternal(testAsm, r2, "FakeRegentV113PortraitDefaultsNs", nCard, rectType, texType, null, accessor, Thread.CurrentThread.ManagedThreadId),
                    "PortraitDefaults full scope + safety installs cleanly");
                RegentPortraitSafetyStats s2 = RegentPortraitAdapter.GetPortraitSafetyStatsSnapshot();
                RegentPortraitScopeStats sc2 = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                Assert(s2.Installed && sc2.Installed, "Both PortraitSafety & PortraitScope installed on PortraitDefaults+GuardPortraitUpdate (" + s2.StatusTag + " / " + sc2.StatusTag + " / " + sc2.FailureReason + ")");

                // 2a. Realistic _EnterTree (Texture==null) followed by UpdateVisuals (UpdatePortrait sets Model.PortraitTex before Postfix)
                //     -> OriginalTexture upgrades from null to Model.PortraitTex, and StretchMode=5 is preserved!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 vanillaSov = new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "VanillaSovRealPortrait" };
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 vanillaLake = new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "VanillaLakePortrait" };
                FakeRegentV113PortraitDefaultsNs.FakeCardModel113 sovModel = new FakeRegentV113PortraitDefaultsNs.FakeCardModel113("SovereignBlade") { PortraitTex = vanillaSov };
                FakeRegentV113PortraitDefaultsNs.FakeCardModel113 lakeModel = new FakeRegentV113PortraitDefaultsNs.FakeCardModel113("LakeStrike") { PortraitTex = vanillaLake };

                FakeRegentV113PortraitDefaultsNs.FakeNCard113 seqCard = new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 600UL };
                seqCard._portrait.Texture = null;
                seqCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                seqCard.SetRawModelWithoutPortraitForEnterTreeTest(sovModel);
                seqCard._EnterTree(); // Before UpdateVisuals -> _portrait.Texture was null
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 expectedSov;
                FakeRegentV113PortraitDefaultsNs.CardReplacementRegistry.TryGetTexture("SovereignBlade", out expectedSov);
                Assert(object.ReferenceEquals(seqCard._portrait.Texture, expectedSov) && seqCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCovered,
                    "_EnterTree replaced Regent static card cleanly");

                // Next, real UpdateVisuals runs UpdatePortrait() -> sets _portrait.Texture = vanillaSov BEFORE UpdateVisualsPostfix!
                seqCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(seqCard._portrait.Texture, expectedSov) && seqCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCovered,
                    "UpdateVisuals re-applies Regent static replacement over UpdatePortrait()");

                // Verify switching/returning restores upgraded VanillaSovRealPortrait (NOT null) and StretchMode=5!
                seqCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(seqCard._portrait.Texture, vanillaSov) && seqCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "Restore after _EnterTree -> UpdateVisuals restores upgraded Model.PortraitTex instead of null, plus StretchMode=5");

                // Verify non-Regent card misses via fast-skip (0 NodeDefaults allocations, 0 Unbind calls, leaves vanillaLake untouched)
                int unbindBeforeMiss = FakeRegentV113PortraitDefaultsNs.Harness113.AnimUnbindTargetCalls + FakeRegentV113PortraitDefaultsNs.Harness113.AnimUnbindCardIdCalls;
                long missBefore = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().MissSkipCalls;
                seqCard.Model = lakeModel;
                seqCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                seqCard._EnterTree();
                int unbindAfterMiss = FakeRegentV113PortraitDefaultsNs.Harness113.AnimUnbindTargetCalls + FakeRegentV113PortraitDefaultsNs.Harness113.AnimUnbindCardIdCalls;
                Assert(object.ReferenceEquals(seqCard._portrait.Texture, vanillaLake) &&
                       seqCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered &&
                       unbindAfterMiss == unbindBeforeMiss &&
                       FakeRegentV113PortraitDefaultsNs.PortraitPatch.GetNodeDefaultsCountForTest() == 0 &&
                       RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().MissSkipCalls >= missBefore + 2,
                    "Missed non-Regent card skips in fast path with zero NodeDefaults allocations and zero Unbind calls");

                // 2b. CRITICAL REGRESSION: Animated card repeated UpdateVisuals where realistic UpdatePortrait() writes Model.PortraitTex BEFORE Postfix!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 vanillaMeteor = new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "VanillaMeteor" };
                FakeRegentV113PortraitDefaultsNs.FakeCardModel113 meteorModel = new FakeRegentV113PortraitDefaultsNs.FakeCardModel113("MeteorShower") { PortraitTex = vanillaMeteor };
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 animCard = new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 601UL };
                animCard._portrait.Texture = null;
                animCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                animCard.SetRawModelWithoutPortraitForEnterTreeTest(meteorModel);
                animCard._EnterTree();
                animCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);

                Assert(FakeRegentV113PortraitDefaultsNs.Harness113.AnimBindCalls == 1 &&
                       FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", animCard._portrait),
                    "Animated MeteorShower bound once across _EnterTree + initial UpdateVisuals");

                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Tick(0.05);
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 frame1Tex = FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.LoadTexture("meteor_frame1.png");
                Assert(object.ReferenceEquals(animCard._portrait.Texture, frame1Tex), "Tick advanced animated card to frame 1");

                // Now fire multiple UpdateVisuals refreshes (every one runs UpdatePortrait() -> _portrait.Texture = vanillaMeteor before Postfix!)
                long reusedBefore = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().AnimReusedCalls;
                long ambigBefore = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().AmbiguousPreservedCalls;
                animCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                animCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                animCard._EnterTree();
                animCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                RegentPortraitScopeStats animRefreshStats = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                Assert(FakeRegentV113PortraitDefaultsNs.Harness113.AnimBindCalls == 1 &&
                       animRefreshStats.AnimReusedCalls >= reusedBefore + 4 &&
                       animRefreshStats.AmbiguousPreservedCalls == ambigBefore &&
                       FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", animCard._portrait) &&
                       object.ReferenceEquals(animCard._portrait.Texture, frame1Tex),
                    "Repeated realistic UpdateVisuals (writing Model.PortraitTex before Postfix) reuses anim binding with 0 false AmbiguousPreserved revocations");

                // Advance Tick again -> still alive & moves to frame 0!
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Tick(0.05);
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 frame0Tex = FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.LoadTexture("meteor_frame0.png");
                Assert(object.ReferenceEquals(animCard._portrait.Texture, frame0Tex), "Tick continues advancing animated frame after repeated UpdateVisuals");

                // 2c. Inspect SetPortraitTexture -> GuardPortraitUpdate(card, true) -> TryOverridePortraitTexture
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 inspectVanilla = new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "BigVanillaMeteor" };
                int blurBefore = animCard.UpdateBlurCalls;
                animCard.SetPortraitTexture(inspectVanilla);
                Assert(animCard.UpdateBlurCalls == blurBefore + 1 &&
                       FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", animCard._portrait) &&
                       object.ReferenceEquals(animCard._portrait.Texture, frame0Tex),
                    "SetPortraitTexture via GuardPortraitUpdate(card, true) keeps anim binding & frame and invokes UpdatePortraitBlurParams");

                // Finally return animCard to pool -> restores upgraded vanillaMeteor (NOT null) and StretchMode=5 and unbinds!
                animCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(animCard._portrait.Texture, vanillaMeteor) &&
                       animCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", animCard._portrait),
                    "Pooled animated card restores upgraded Model.PortraitTex, StretchMode=5, and unbinds cleanly");

                // 2d. [P1 Regression] Third-party mod writes a custom texture during UpdateVisuals on an active animated card:
                //     must NOT be mistaken for vanilla UpdatePortrait() writeback, must preserve third-party texture,
                //     revoke animation binding immediately, and preserve third-party texture on pool return while restoring StretchMode!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 externalRefreshTex =
                    new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "ThirdPartyDuringRefresh" };
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 takeoverAnimCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 602UL };
                takeoverAnimCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                takeoverAnimCard.Model = meteorModel;
                takeoverAnimCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", takeoverAnimCard._portrait),
                    "takeoverAnimCard initially bound to MeteorShower");

                long reusedBeforeTakeover = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().AnimReusedCalls;
                long ambigBeforeTakeover = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot().AmbiguousPreservedCalls;
                takeoverAnimCard.ExternalRefreshTexture = externalRefreshTex;
                takeoverAnimCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                takeoverAnimCard.ExternalRefreshTexture = null;
                RegentPortraitScopeStats afterTakeoverStats = RegentPortraitAdapter.GetPortraitScopeStatsSnapshot();
                Assert(object.ReferenceEquals(takeoverAnimCard._portrait.Texture, externalRefreshTex) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", takeoverAnimCard._portrait) &&
                       afterTakeoverStats.AnimReusedCalls == reusedBeforeTakeover &&
                       afterTakeoverStats.AmbiguousPreservedCalls >= ambigBeforeTakeover + 1,
                    "Third-party texture written during UpdateVisuals is preserved and revokes animation binding");

                // Subsequent Tick and pool return must also preserve externalRefreshTex while restoring StretchMode=5
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Tick(0.05);
                Assert(object.ReferenceEquals(takeoverAnimCard._portrait.Texture, externalRefreshTex),
                    "Tick after third-party UpdateVisuals takeover does not overwrite externalRefreshTex");
                takeoverAnimCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(takeoverAnimCard._portrait.Texture, externalRefreshTex) &&
                       takeoverAnimCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "Pool return after third-party UpdateVisuals takeover preserves externalRefreshTex and restores StretchMode=5");

                // 2e. [P1 Regression] _EnterTree (null snapshot) followed by UpdateVisuals where a third-party mod writes an unconfirmed texture:
                //     must NOT upgrade null OriginalTexture to the third-party texture, and must preserve the third-party texture!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 unverifiedRefreshTex =
                    new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "UnverifiedThirdPartyAfterEnterTree" };
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 unverifiedSnapCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 603UL };
                unverifiedSnapCard._portrait.Texture = null;
                unverifiedSnapCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                unverifiedSnapCard.SetRawModelWithoutPortraitForEnterTreeTest(sovModel);
                unverifiedSnapCard._EnterTree(); // Snapshots OriginalTexture = null, writes expectedSov
                Assert(object.ReferenceEquals(unverifiedSnapCard._portrait.Texture, expectedSov),
                    "unverifiedSnapCard replaced on _EnterTree");

                unverifiedSnapCard.ExternalRefreshTexture = unverifiedRefreshTex;
                unverifiedSnapCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                unverifiedSnapCard.ExternalRefreshTexture = null;
                Assert(object.ReferenceEquals(unverifiedSnapCard._portrait.Texture, unverifiedRefreshTex),
                    "Third-party texture written during UpdateVisuals after _EnterTree is preserved on static card");
                unverifiedSnapCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(unverifiedSnapCard._portrait.Texture, unverifiedRefreshTex) &&
                       unverifiedSnapCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "Pool return after unconfirmed UpdateVisuals write preserves third-party texture and restores StretchMode=5");

                // 2f. [P1 Regression] Animated card continuous third-party refreshes (same + distinct third-party textures,
                //     _EnterTree, SetPortraitTexture) must preserve third-party ownership without rebinding, until confirmed
                //     vanilla writeback or pool/context reset!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 externalRefreshTex2 =
                    new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "ThirdPartyDuringRefresh2" };
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 repeatCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 604UL };
                repeatCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                repeatCard.Model = meteorModel;
                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "repeatCard begins with active MeteorShower animation");

                repeatCard.ExternalRefreshTexture = externalRefreshTex;
                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, externalRefreshTex) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "repeatCard first third-party refresh preserves texture and unbinds animation");

                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, externalRefreshTex) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "repeatCard second consecutive third-party refresh preserves texture and does NOT rebind");

                repeatCard.ExternalRefreshTexture = externalRefreshTex2;
                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, externalRefreshTex2) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "repeatCard third refresh with distinct third-party texture preserves new texture and stays unbound");

                repeatCard.ExternalRefreshTexture = null;
                repeatCard._EnterTree();
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, externalRefreshTex2) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "_EnterTree while yielded preserves third-party texture and stays unbound");

                repeatCard.SetPortraitTexture(inspectVanilla);
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, inspectVanilla) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "SetPortraitTexture while yielded preserves inspect texture and does not reclaim animation");

                // Confirmed vanilla writeback (ExternalRefreshTexture == null -> UpdatePortrait writes vanillaMeteor) reclaims cleanly!
                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "Confirmed vanilla writeback on UpdateVisuals cleanly reclaims animated card");
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Tick(0.05);
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession repeatSess =
                    FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Sessions["MeteorShower"];
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 expectedRepeatFrame =
                    FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.LoadTexture(
                        repeatSess.Entry.Frames[repeatSess.FrameIndex].Image);
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, expectedRepeatFrame),
                    "Reclaimed repeatCard advances animation frame on Tick");

                // Re-trigger takeover, pool-return (preserves third-party & restores StretchMode), then context change re-binds!
                repeatCard.ExternalRefreshTexture = externalRefreshTex;
                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, externalRefreshTex) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "repeatCard yields again on subsequent third-party takeover");
                repeatCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(repeatCard._portrait.Texture, externalRefreshTex) &&
                       repeatCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "repeatCard pool return after takeover preserves third-party texture and restores StretchMode=5");
                repeatCard.ExternalRefreshTexture = null;
                repeatCard.Model = meteorModel;
                repeatCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatCard._portrait),
                    "repeatCard binds freshly after pool/model context reset");
                repeatCard.OnReturnedFromPool();

                // 2g. [P1 Regression] Static card continuous third-party refreshes + confirmed vanilla writeback recovery
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 repeatStaticCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 605UL };
                repeatStaticCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                repeatStaticCard.Model = sovModel;
                repeatStaticCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatStaticCard._portrait.Texture, expectedSov),
                    "repeatStaticCard initially applies Regent static replacement");

                repeatStaticCard.ExternalRefreshTexture = externalRefreshTex;
                repeatStaticCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatStaticCard._portrait.Texture, externalRefreshTex),
                    "repeatStaticCard first third-party refresh preserves third-party texture");
                repeatStaticCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatStaticCard._portrait.Texture, externalRefreshTex),
                    "repeatStaticCard second consecutive third-party refresh still preserves third-party texture");

                repeatStaticCard.ExternalRefreshTexture = null;
                repeatStaticCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatStaticCard._portrait.Texture, expectedSov),
                    "repeatStaticCard confirmed vanilla writeback reclaims static replacement");
                repeatStaticCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(repeatStaticCard._portrait.Texture, vanillaSov) &&
                       repeatStaticCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "repeatStaticCard pool return restores vanillaSov and StretchMode=5");

                // 2h. [P1 Regression] Tick takeover followed by repeated UpdateVisuals refresh preserves third-party texture until vanilla writeback
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 tickTakeoverCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 606UL };
                tickTakeoverCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                tickTakeoverCard.Model = meteorModel;
                tickTakeoverCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", tickTakeoverCard._portrait),
                    "tickTakeoverCard initially bound");

                tickTakeoverCard._portrait.Texture = externalRefreshTex;
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Tick(0.05);
                Assert(object.ReferenceEquals(tickTakeoverCard._portrait.Texture, externalRefreshTex) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", tickTakeoverCard._portrait),
                    "Tick takeover preserves externalRefreshTex and unbinds animation");

                tickTakeoverCard.ExternalRefreshTexture = externalRefreshTex;
                tickTakeoverCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(tickTakeoverCard._portrait.Texture, externalRefreshTex) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", tickTakeoverCard._portrait),
                    "UpdateVisuals after Tick takeover continues preserving third-party texture without rebinding");

                tickTakeoverCard.ExternalRefreshTexture = null;
                tickTakeoverCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", tickTakeoverCard._portrait),
                    "Confirmed vanilla writeback after Tick takeover cleanly reclaims animated card");
                tickTakeoverCard.OnReturnedFromPool();

                // 2i. [P1 Regression] Pre-bind snapshot capturing a third-party texture A:
                //     A must still be restored on pool return without takeover, while A -> B -> A and A -> A must NOT
                //     classify A as confirmed vanilla writeback until real model.PortraitTex is written!
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 firstExternal =
                    new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "ThirdPartyAtFirstRefresh" };
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 secondExternal =
                    new FakeRegentV113PortraitDefaultsNs.FakeTexture113 { Name = "ThirdPartyAfterBind" };

                FakeRegentV113PortraitDefaultsNs.FakeNCard113 poolSnapCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 607UL };
                poolSnapCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                poolSnapCard.Model = meteorModel;
                poolSnapCard.ExternalRefreshTexture = firstExternal;
                poolSnapCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", poolSnapCard._portrait),
                    "poolSnapCard binds MeteorShower on first refresh while snapshotting firstExternal");
                poolSnapCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(poolSnapCard._portrait.Texture, firstExternal) &&
                       poolSnapCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "poolSnapCard still restores pre-bind snapshot firstExternal and StretchMode=5 on pool return");

                FakeRegentV113PortraitDefaultsNs.FakeNCard113 snapshotCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 608UL };
                snapshotCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                snapshotCard.Model = meteorModel;
                snapshotCard.ExternalRefreshTexture = firstExternal;
                snapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", snapshotCard._portrait),
                    "snapshotCard initially binds after capturing firstExternal");

                snapshotCard.ExternalRefreshTexture = secondExternal;
                snapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(snapshotCard._portrait.Texture, secondExternal) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", snapshotCard._portrait),
                    "snapshotCard preserves secondExternal and unbinds animation");

                snapshotCard.ExternalRefreshTexture = firstExternal;
                snapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(snapshotCard._portrait.Texture, firstExternal) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", snapshotCard._portrait),
                    "Returning to previously captured third-party texture A must NOT be classified as vanilla writeback");

                snapshotCard.ExternalRefreshTexture = null;
                snapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", snapshotCard._portrait),
                    "snapshotCard reclaims animation only after real vanilla PortraitTex writeback");
                snapshotCard.OnReturnedFromPool();

                FakeRegentV113PortraitDefaultsNs.FakeNCard113 repeatFirstCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 609UL };
                repeatFirstCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                repeatFirstCard.Model = meteorModel;
                repeatFirstCard.ExternalRefreshTexture = firstExternal;
                repeatFirstCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatFirstCard._portrait),
                    "repeatFirstCard initially binds after capturing firstExternal");
                repeatFirstCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(repeatFirstCard._portrait.Texture, firstExternal) &&
                       !FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.IsTargetBound("MeteorShower", repeatFirstCard._portrait),
                    "Direct A -> A re-write preserves firstExternal and revokes animation instead of matching OriginalTexture");
                repeatFirstCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(repeatFirstCard._portrait.Texture, firstExternal) &&
                       repeatFirstCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "repeatFirstCard pool return preserves firstExternal and restores StretchMode=5");

                // 2j. [P1 Regression] Static card A -> B -> A -> vanilla writeback recovery
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 staticSnapshotCard =
                    new FakeRegentV113PortraitDefaultsNs.FakeNCard113 { InstanceId = 610UL };
                staticSnapshotCard._portrait.StretchMode = FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered;
                staticSnapshotCard.Model = sovModel;
                staticSnapshotCard.ExternalRefreshTexture = firstExternal;
                staticSnapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(staticSnapshotCard._portrait.Texture, expectedSov),
                    "staticSnapshotCard applies expectedSov on initial bind after capturing firstExternal");

                staticSnapshotCard.ExternalRefreshTexture = secondExternal;
                staticSnapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(staticSnapshotCard._portrait.Texture, secondExternal),
                    "staticSnapshotCard preserves secondExternal");

                staticSnapshotCard.ExternalRefreshTexture = firstExternal;
                staticSnapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(staticSnapshotCard._portrait.Texture, firstExternal),
                    "staticSnapshotCard returning to captured third-party texture A preserves A");

                staticSnapshotCard.ExternalRefreshTexture = null;
                staticSnapshotCard.UpdateVisuals(PileType.Hand, CardPreviewMode.Normal);
                Assert(object.ReferenceEquals(staticSnapshotCard._portrait.Texture, expectedSov),
                    "staticSnapshotCard reclaims static replacement after confirmed vanilla PortraitTex writeback");
                staticSnapshotCard.OnReturnedFromPool();
                Assert(object.ReferenceEquals(staticSnapshotCard._portrait.Texture, firstExternal) &&
                       staticSnapshotCard._portrait.StretchMode == FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113.KeepAspectCentered,
                    "staticSnapshotCard pool return restores pre-Regent snapshot firstExternal and StretchMode=5");
            } finally {
                h2.UnpatchAll(h2.Id);
                RegentPortraitAdapter.ResetForTests();
                CompatConfig.ResetDefaults();
            }

            Console.WriteLine("[INFO] Verified RegentCardsAnimeRework PortraitDefaults + GuardPortraitUpdate(NCard, bool) lifecycle and realistic UpdateVisuals anim reuse.");
        }

        private sealed class FakePortraitDefaultsAccessor : IRegentPortraitTestAccessor {
            public object GetModel(object cardNode) {
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 c = cardNode as FakeRegentV113PortraitDefaultsNs.FakeNCard113;
                return c != null ? c.Model : null;
            }
            public ulong GetCardInstanceId(object cardNode) {
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 c = cardNode as FakeRegentV113PortraitDefaultsNs.FakeNCard113;
                return c != null ? c.InstanceId : 0UL;
            }
            public int GetLogicalCardKey(object modelObj) {
                return RuntimeHelpers.GetHashCode(modelObj);
            }
            public void GetPortraitRects(object cardNode, out object portraitRect, out object ancientPortraitRect) {
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 c = cardNode as FakeRegentV113PortraitDefaultsNs.FakeNCard113;
                portraitRect = c != null ? c._portrait : null;
                ancientPortraitRect = c != null ? c._ancientPortrait : null;
            }
            public object GetRectTexture(object rectObj) {
                if (rectObj != null && !FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect113");
                FakeRegentV113PortraitDefaultsNs.FakeTextureRect113 r = rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113;
                return r != null ? r.Texture : null;
            }
            public void SetRectTexture(object rectObj, object textureObj) {
                if (rectObj != null && !FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect113");
                FakeRegentV113PortraitDefaultsNs.FakeTextureRect113 r = rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113;
                if (r != null) r.Texture = textureObj as FakeRegentV113PortraitDefaultsNs.FakeTexture113;
            }
            public bool GetRectVisible(object rectObj) {
                if (rectObj != null && !FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect113");
                FakeRegentV113PortraitDefaultsNs.FakeTextureRect113 r = rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113;
                return r != null && r.Visible;
            }
            public void SetRectVisible(object rectObj, bool visible) {
                if (rectObj != null && !FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect113");
                FakeRegentV113PortraitDefaultsNs.FakeTextureRect113 r = rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113;
                if (r != null) r.Visible = visible;
            }
            public int GetRectStretchMode(object rectObj) {
                if (rectObj != null && !FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect113");
                FakeRegentV113PortraitDefaultsNs.FakeTextureRect113 r = rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113;
                return r != null ? (int)r.StretchMode : 0;
            }
            public void SetRectStretchMode(object rectObj, int mode) {
                if (rectObj != null && !FakeRegentV113PortraitDefaultsNs.Harness113.IsFakeObjectValid(rectObj)) throw new ObjectDisposedException("FakeTextureRect113");
                FakeRegentV113PortraitDefaultsNs.FakeTextureRect113 r = rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113;
                if (r != null) r.StretchMode = (FakeRegentV113PortraitDefaultsNs.FakeStretchEnum113)mode;
            }
            public string ResolveCardId(object modelObj) {
                return FakeRegentV113PortraitDefaultsNs.CardReplacementRegistry.ResolveCardId(modelObj as FakeRegentV113PortraitDefaultsNs.FakeCardModel113);
            }
            public bool TryResolveReplacementTexture(object modelObj, string cardId, ulong instanceId, int logicalCardKey, out object textureObj) {
                FakeRegentV113PortraitDefaultsNs.FakeTexture113 tex;
                bool ok = FakeRegentV113PortraitDefaultsNs.PortraitPatch.TryResolveReplacementTexture(modelObj as FakeRegentV113PortraitDefaultsNs.FakeCardModel113, cardId, instanceId, logicalCardKey, out tex);
                textureObj = tex;
                return ok;
            }
            public bool HasAnimation(string cardId) {
                return FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.HasAnimation(cardId);
            }
            public void BindAnimation(string cardId, object rect1, object rect2) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Bind(
                    cardId,
                    rect1 as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113,
                    rect2 as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113
                );
            }
            public void UnbindAnimationTargets(object rect1, object rect2) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.UnbindTargets(
                    rect1 as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113,
                    rect2 as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113
                );
            }
            public void ApplyAnimationFrame(object sessionObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.ApplySessionObj(sessionObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession);
            }
            public IDictionary GetAnimSessions() { return FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.Sessions; }
            public object GetAnimSessionEntry(object sessionObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.Entry : null;
            }
            public string GetAnimSessionCardId(object sessionObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.CardId : null;
            }
            public int GetAnimSessionFrameIndex(object sessionObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.FrameIndex : 0;
            }
            public IList GetAnimSessionBindings(object sessionObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession s = sessionObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationSession;
                return s != null ? s.Bindings : null;
            }
            public int GetAnimEntryFrameCount(object entryObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationEntry e = entryObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationEntry;
                return (e != null && e.Frames != null) ? e.Frames.Count : 0;
            }
            public string GetAnimFrameImage(object entryObj, int frameIndex) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationEntry e = entryObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationEntry;
                if (e == null || e.Frames == null || frameIndex < 0 || frameIndex >= e.Frames.Count) return null;
                return e.Frames[frameIndex].Image;
            }
            public object LoadAnimTexture(string path) { return FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.LoadTexture(path); }
            public object GetAnimBindingTarget(object bindingObj) {
                FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationBinding b = bindingObj as FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationBinding;
                return b != null ? b.Target : null;
            }
            public object CreateAnimBinding(ulong targetId, object targetRect) {
                return new FakeRegentV113PortraitDefaultsNs.AnimationReplacementRegistry.AnimationBinding {
                    TargetId = targetId,
                    Target = targetRect as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113
                };
            }
            public void UpdatePortraitBlurParams(object cardNode) {
                FakeRegentV113PortraitDefaultsNs.FakeNCard113 c = cardNode as FakeRegentV113PortraitDefaultsNs.FakeNCard113;
                if (c != null) c.UpdateBlurCalls++;
            }
            public object ReadStateTexture(object portraitStateObj) { return null; }
            public int ReadStateStretchMode(object portraitStateObj) { return 0; }
            public void InvokeOriginalRemember(string cardId, object rectObj, object cacheObj) { }
            public void InvokeOriginalRestore(string cardId, object rectObj, object cacheObj) { }
            public void InvokeOriginalClearGenerated(string cardId, object rectObj, object cacheObj) { }
            public void InvokeOriginalApplyPortraitTexture(object rectObj, object texObj) {
                FakeRegentV113PortraitDefaultsNs.PortraitPatch.InvokeApplyTex(
                    rectObj as FakeRegentV113PortraitDefaultsNs.FakeTextureRect113,
                    texObj as FakeRegentV113PortraitDefaultsNs.FakeTexture113
                );
            }
        }
    }
}

namespace FakeRegentV113PortraitDefaultsNs {
    using System;
    using System.Collections.Generic;
    using System.Reflection;
    using System.Runtime.CompilerServices;
    using MegaCrit.Sts2.Core.Entities.Cards;

    internal enum FakeStretchEnum113 {
        Scale = 0,
        KeepAspectCentered = 5,
        KeepAspectCovered = 6
    }

    internal sealed class FakeTexture113 {
        public string Name;
    }

    internal sealed class FakeTextureRect113 {
        public FakeTexture113 Texture;
        public bool Visible = true;
        public FakeStretchEnum113 StretchMode { get; set; }
    }

    internal sealed class FakeCardModel113 {
        public string CardId;
        public FakeTexture113 PortraitTex;
        public bool IsUpgraded = false;

        public FakeCardModel113(string cardId) {
            CardId = cardId;
        }
    }

    internal sealed class FakeNCard113 {
        private FakeCardModel113 _model;
        public ulong InstanceId;
        public FakeTextureRect113 _portrait = new FakeTextureRect113();
        public FakeTextureRect113 _ancientPortrait = new FakeTextureRect113();
        public int UpdateBlurCalls;
        public FakeTexture113 ExternalRefreshTexture;

        public FakeCardModel113 Model {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get { return _model; }
            [MethodImpl(MethodImplOptions.NoInlining)]
            set {
                if (!object.ReferenceEquals(_model, value)) {
                    _model = value;
                    if (_model != null && _model.PortraitTex != null) {
                        _portrait.Texture = _model.PortraitTex;
                    }
                }
            }
        }

        public void SetRawModelWithoutPortraitForEnterTreeTest(FakeCardModel113 model) {
            _model = model;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UpdateVisuals(PileType pileType, CardPreviewMode previewMode) {
            // Mirrors real sts2.dll NCard.UpdateVisuals -> UpdatePortrait()
            if (_model != null) {
                _portrait.Texture = _model.PortraitTex;
            }
            if (ExternalRefreshTexture != null) {
                _portrait.Texture = ExternalRefreshTexture;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void _EnterTree() { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void _ExitTree() { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void UpdatePortraitBlurParams() {
            UpdateBlurCalls++;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void SetPortraitTexture(FakeTexture113 tex) {
            if (_model != null) {
                _portrait.Texture = tex;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void OnFreedToPool() {
            _portrait.Texture = null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void OnReturnedFromPool() {
            _model = null;
        }
    }

    internal static class CardReplacementRegistry {
        private static bool _loaded;
        private static readonly Dictionary<string, string> Entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> UpgradeEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, FakeTexture113> TextureCache = new Dictionary<string, FakeTexture113>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded) {
            _loaded = loaded;
            Entries.Clear();
            UpgradeEntries.Clear();
            TextureCache.Clear();
            Entries["SovereignBlade"] = "sov.png";
        }

        public static void SeedCache(string key, FakeTexture113 val) { TextureCache[key] = val; }

        public static string ResolveCardId(FakeCardModel113 model) {
            return model != null ? (model.CardId ?? string.Empty) : string.Empty;
        }

        public static bool TryGetTexture(string cardId, out FakeTexture113 texture) {
            texture = null;
            string img;
            if (string.IsNullOrWhiteSpace(cardId) || !Entries.TryGetValue(cardId.Trim(), out img)) return false;
            FakeTexture113 cached;
            if (TextureCache.TryGetValue(img, out cached)) {
                texture = cached;
                return texture != null;
            }
            texture = new FakeTexture113 { Name = "Rep113:" + img };
            TextureCache[img] = texture;
            return true;
        }

        public static bool TryGetUpgradeTexture(string cardId, bool isUpgraded, out FakeTexture113 texture) {
            texture = null;
            return false;
        }
    }

    internal static class AnimationReplacementRegistry {
        internal sealed class AnimationFrame {
            public string Image { get; set; }
            public int DurationMs { get; set; }
        }
        internal sealed class AnimationEntry {
            public string CardId { get; set; }
            public bool Loop { get; set; }
            public List<AnimationFrame> Frames { get; set; }
        }
        internal sealed class AnimationSession {
            public string CardId { get; set; }
            public AnimationEntry Entry { get; set; }
            public List<AnimationBinding> Bindings { get; set; }
            public int FrameIndex { get; set; }
            public double ElapsedMs { get; set; }
        }
        internal sealed class AnimationBinding {
            public ulong TargetId { get; set; }
            public FakeTextureRect113 Target { get; set; }
        }

        private static bool _loaded;
        private static readonly Dictionary<string, AnimationEntry> Entries = new Dictionary<string, AnimationEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, FakeTexture113> TextureCache = new Dictionary<string, FakeTexture113>(StringComparer.OrdinalIgnoreCase);
        internal static readonly Dictionary<string, AnimationSession> Sessions = new Dictionary<string, AnimationSession>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded) {
            _loaded = loaded;
            Entries.Clear();
            TextureCache.Clear();
            Sessions.Clear();
            Entries["MeteorShower"] = new AnimationEntry {
                CardId = "MeteorShower",
                Loop = true,
                Frames = new List<AnimationFrame> {
                    new AnimationFrame { Image = "meteor_frame0.png", DurationMs = 33 },
                    new AnimationFrame { Image = "meteor_frame1.png", DurationMs = 33 }
                }
            };
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static FakeTexture113 LoadTexture(string path) {
            FakeTexture113 cached;
            if (TextureCache.TryGetValue(path, out cached)) return cached;
            FakeTexture113 loaded = new FakeTexture113 { Name = "Anim113:" + path };
            TextureCache[path] = loaded;
            return loaded;
        }

        public static bool HasAnimation(string cardId) {
            return !string.IsNullOrWhiteSpace(cardId) && Entries.ContainsKey(cardId.Trim());
        }

        public static bool TryGetFallbackTexture(string cardId, out FakeTexture113 texture) {
            texture = null;
            AnimationEntry e;
            if (string.IsNullOrWhiteSpace(cardId) || !Entries.TryGetValue(cardId.Trim(), out e) || e.Frames.Count == 0) return false;
            texture = LoadTexture(e.Frames[0].Image);
            return texture != null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Bind(string cardId, params FakeTextureRect113[] targets) {
            Harness113.AnimBindCalls++;
            if (string.IsNullOrWhiteSpace(cardId) || !Entries.ContainsKey(cardId.Trim())) return false;
            string key = cardId.Trim();
            AnimationSession sess;
            if (!Sessions.TryGetValue(key, out sess)) {
                sess = new AnimationSession { CardId = key, Entry = Entries[key], Bindings = new List<AnimationBinding>() };
                Sessions[key] = sess;
            }
            for (int i = 0; i < targets.Length; i++) {
                FakeTextureRect113 t = targets[i];
                if (t == null) continue;
                bool dup = false;
                for (int j = 0; j < sess.Bindings.Count; j++) {
                    if (sess.Bindings[j].Target == t) { dup = true; break; }
                }
                if (!dup) {
                    sess.Bindings.Add(new AnimationBinding { TargetId = (ulong)RuntimeHelpers.GetHashCode(t), Target = t });
                    t.StretchMode = FakeStretchEnum113.KeepAspectCovered;
                }
            }
            ApplyCurrentFrame(sess);
            return true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Tick(double delta) {
            string[] keys = new string[Sessions.Count];
            Sessions.Keys.CopyTo(keys, 0);
            for (int i = 0; i < keys.Length; i++) {
                AnimationSession s = Sessions[keys[i]];
                if (s.Entry.Frames.Count > 1) {
                    s.ElapsedMs += delta * 1000.0;
                    if (s.ElapsedMs >= s.Entry.Frames[s.FrameIndex].DurationMs) {
                        s.ElapsedMs = 0.0;
                        s.FrameIndex = (s.FrameIndex + 1) % s.Entry.Frames.Count;
                    }
                }
                ApplyCurrentFrame(s);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyCurrentFrame(AnimationSession session) {
            if (session == null || session.Entry == null || session.Entry.Frames.Count == 0) return;
            FakeTexture113 f = LoadTexture(session.Entry.Frames[session.FrameIndex % session.Entry.Frames.Count].Image);
            foreach (AnimationBinding b in session.Bindings) {
                if (b.Target != null) {
                    b.Target.Texture = f;
                    b.Target.Visible = f != null;
                    b.Target.StretchMode = FakeStretchEnum113.KeepAspectCovered;
                }
            }
        }

        internal static void ApplySessionObj(AnimationSession sess) { ApplyCurrentFrame(sess); }

        public static void UnbindTargets(params FakeTextureRect113[] targets) {
            Harness113.AnimUnbindTargetCalls++;
        }

        public static void Unbind(string cardId) {
            Harness113.AnimUnbindCardIdCalls++;
        }

        public static bool IsTargetBound(string cardId, FakeTextureRect113 rect) {
            AnimationSession s;
            if (rect == null || !Sessions.TryGetValue(cardId, out s)) return false;
            for (int i = 0; i < s.Bindings.Count; i++) {
                if (s.Bindings[i].Target == rect) return true;
            }
            return false;
        }
    }

    internal static class RandomReplacementRegistry {
        private static bool _loaded;
        private static readonly Dictionary<string, object> Records = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, FakeTexture113> TextureCache = new Dictionary<string, FakeTexture113>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded) {
            _loaded = loaded;
            Records.Clear();
            TextureCache.Clear();
        }
        public static FakeTexture113 LoadTexture(string path) { return null; }
        public static bool TryGetTexture(string cardId, ulong instId, int logicalKey, out FakeTexture113 tex) {
            tex = null;
            return false;
        }
    }

    internal static class PortraitPatch {
        private sealed class PortraitDefaults {
            public FakeStretchEnum113 PortraitStretch { get; set; }
            public FakeStretchEnum113 AncientPortraitStretch { get; set; }
        }

        private static readonly FieldInfo PortraitField = typeof(FakeNCard113).GetField("_portrait");
        private static readonly FieldInfo AncientPortraitField = typeof(FakeNCard113).GetField("_ancientPortrait");
        private static readonly MethodInfo UpdatePortraitBlurParamsMethod = typeof(FakeNCard113).GetMethod("UpdatePortraitBlurParams", BindingFlags.NonPublic | BindingFlags.Instance);
        private static ConditionalWeakTable<FakeNCard113, PortraitDefaults> NodeDefaults = new ConditionalWeakTable<FakeNCard113, PortraitDefaults>();
        private static int _nodeDefaultsWrites;
        private static bool _failureLogged;

        public static bool FailureLogged { get { return _failureLogged; } }
        public static int GetNodeDefaultsCountForTest() { return _nodeDefaultsWrites; }

        public static void Reset() {
            NodeDefaults = new ConditionalWeakTable<FakeNCard113, PortraitDefaults>();
            _nodeDefaultsWrites = 0;
            _failureLogged = false;
        }

        private static void UpdateVisualsPostfix(FakeNCard113 __instance, PileType pileType, CardPreviewMode previewMode) { GuardPortraitUpdate(__instance, false); }
        private static void EnterTreePostfix(FakeNCard113 __instance) { GuardPortraitUpdate(__instance, false); }
        private static void SetPortraitTexturePostfix(FakeNCard113 __instance) { GuardPortraitUpdate(__instance, true); }

        private static void GuardPortraitUpdate(FakeNCard113 card, bool inspectOverride) {
            try {
                if (inspectOverride) {
                    TryOverridePortraitTexture(card);
                } else {
                    TryReplacePortrait(card);
                }
            } catch (Exception) {
                if (!_failureLogged) {
                    _failureLogged = true;
                }
            }
        }

        private static void MutatedGuardForNegativeTest(FakeNCard113 card, bool inspectOverride) {
            try {
                ExtraDisallowedHelper();
                if (inspectOverride) TryOverridePortraitTexture(card);
                else TryReplacePortrait(card);
            } catch (Exception) {
                _failureLogged = true;
            }
        }

        private static void ExtraDisallowedHelper() { }

        public static void InvokeApplyTex(FakeTextureRect113 rect, FakeTexture113 tex) { ApplyPortraitTexture(rect, tex); }

        private static void TryReplacePortrait(FakeNCard113 __instance) {
            if (__instance == null || __instance.Model == null) return;
            string cardId = CardReplacementRegistry.ResolveCardId(__instance.Model);
            FakeTextureRect113 val = __instance._portrait;
            FakeTextureRect113 val2 = __instance._ancientPortrait;
            FakeTexture113 tex;
            if (!TryResolveReplacementTexture(__instance.Model, cardId, __instance.InstanceId, RuntimeHelpers.GetHashCode(__instance.Model), out tex) || tex == null) {
                AnimationReplacementRegistry.UnbindTargets(val, val2);
                AnimationReplacementRegistry.Unbind(cardId);
                RestoreDefaultPortraits(__instance, val, val2, __instance.Model);
                return;
            }
            bool anim = AnimationReplacementRegistry.HasAnimation(cardId);
            ApplyPortraitTexture(val, tex);
            ApplyPortraitTexture(val2, tex);
            if (anim) AnimationReplacementRegistry.Bind(cardId, val, val2);
            else AnimationReplacementRegistry.UnbindTargets(val, val2);
        }

        private static void TryOverridePortraitTexture(FakeNCard113 __instance) {
            if (__instance == null || __instance.Model == null) return;
            string cardId = CardReplacementRegistry.ResolveCardId(__instance.Model);
            FakeTexture113 tex;
            if (TryResolveReplacementTexture(__instance.Model, cardId, __instance.InstanceId, RuntimeHelpers.GetHashCode(__instance.Model), out tex) && tex != null) {
                ApplyPortraitTexture(__instance._portrait, tex);
                ApplyPortraitTexture(__instance._ancientPortrait, tex);
                __instance.GetType().GetMethod("UpdatePortraitBlurParams", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(__instance, null);
            }
        }

        private static void RestoreDefaultPortraits(FakeNCard113 card, FakeTextureRect113 portrait, FakeTextureRect113 ancientPortrait, FakeCardModel113 model) {
            FakeTexture113 pTex = model.PortraitTex;
            PortraitDefaults defs = NodeDefaults.GetValue(card, delegate(FakeNCard113 c) {
                _nodeDefaultsWrites++;
                return new PortraitDefaults {
                    PortraitStretch = portrait != null ? portrait.StretchMode : FakeStretchEnum113.KeepAspectCentered,
                    AncientPortraitStretch = ancientPortrait != null ? ancientPortrait.StretchMode : FakeStretchEnum113.Scale
                };
            });
            RestoreDefaultPortrait(portrait, pTex, defs.PortraitStretch);
            RestoreDefaultPortrait(ancientPortrait, pTex, defs.AncientPortraitStretch);
        }

        private static void RestoreDefaultPortrait(FakeTextureRect113 rect, FakeTexture113 defaultTexture, FakeStretchEnum113 stretchMode) {
            if (rect != null && Harness113.IsFakeObjectValid(rect)) {
                if (defaultTexture != null && Harness113.IsFakeObjectValid(defaultTexture)) {
                    rect.Texture = defaultTexture;
                }
                rect.StretchMode = stretchMode;
            }
        }

        private static void ApplyPortraitTexture(FakeTextureRect113 rect, FakeTexture113 tex) {
            if (rect != null && Harness113.IsFakeObjectValid(rect)) {
                if (tex != null && !Harness113.IsFakeObjectValid(tex)) {
                    throw new ObjectDisposedException("Simulated unguarded disposed replacement texture!");
                }
                rect.Texture = tex;
                rect.StretchMode = FakeStretchEnum113.KeepAspectCovered;
            }
        }

        public static bool TryResolveReplacementTexture(FakeCardModel113 model, string cardId, ulong instanceId, int logicalKey, out FakeTexture113 tex) {
            if (CardReplacementRegistry.TryGetUpgradeTexture(cardId, model != null && model.IsUpgraded, out tex)) return true;
            return CardReplacementRegistry.TryGetTexture(cardId, out tex) ||
                   AnimationReplacementRegistry.TryGetFallbackTexture(cardId, out tex) ||
                   RandomReplacementRegistry.TryGetTexture(cardId, instanceId, logicalKey, out tex);
        }
    }

    internal static class Harness113 {
        private static readonly HashSet<object> DisposedObjects = new HashSet<object>();
        public static int AnimBindCalls;
        public static int AnimUnbindTargetCalls;
        public static int AnimUnbindCardIdCalls;

        public static void ResetAll(bool loaded) {
            DisposedObjects.Clear();
            AnimBindCalls = 0;
            AnimUnbindTargetCalls = 0;
            AnimUnbindCardIdCalls = 0;
            CardReplacementRegistry.Reset(loaded);
            AnimationReplacementRegistry.Reset(loaded);
            RandomReplacementRegistry.Reset(loaded);
            PortraitPatch.Reset();
        }

        public static void MarkDisposed(object obj) {
            if (obj != null) DisposedObjects.Add(obj);
        }

        public static bool IsFakeObjectValid(object obj) {
            return obj != null && !DisposedObjects.Contains(obj);
        }
    }
}

namespace FakeRegentV112Ns {
    using System;
    using System.Collections.Generic;
    using System.Runtime.CompilerServices;
    using HarmonyLib;
    using MegaCrit.Sts2.Core.Entities.Cards;

    internal sealed class FakeTexture {
        public string Name;
    }

    internal sealed class FakeMaterial {
        public string Name;
    }

    internal class FakeControl {
        public float Scale = 1f;
        public float Rotation = 0f;
        public bool Visible = true;
        public bool ClipContents = false;
        public FakeMaterial Material;
    }

    internal sealed class FakeTextureRect : FakeControl {
        public FakeTexture Texture;
        public int ExpandMode;
        public int StretchMode;
        public Action<FakeTextureRect> OnTextureAssigned;
    }

    internal sealed class FakeSurfaceNode {
        public bool Freed;
    }

    internal sealed class FakeCardPoolModel { }

    internal class FakeCardModel {
        public string CardId;
        public CardRarity RawRarity = CardRarity.Common;
        public FakeTexture PortraitTex;
        public bool IsUpgraded = false;

        public FakeCardModel(string cardId) {
            CardId = cardId;
        }

        public CardRarity Rarity {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get { return RawRarity; }
        }
    }

    internal sealed class LakeStrike : FakeCardModel {
        public LakeStrike(string cardId) : base(cardId) { }
    }

    internal sealed class SovereignBlade : FakeCardModel {
        public SovereignBlade(string cardId) : base(cardId) { }
    }

    internal sealed class FakeNCard {
        private FakeCardModel _model;
        public ulong InstanceId;
        public FakeTextureRect _portrait = new FakeTextureRect();
        public FakeTextureRect _ancientPortrait = new FakeTextureRect();
        public FakeControl CanvasGroup = new FakeControl();
        public bool VisibilityHidden = false;
        public int UpdateBlurCalls;

        public FakeCardModel Model {
            [MethodImpl(MethodImplOptions.NoInlining)]
            get { return _model; }
            [MethodImpl(MethodImplOptions.NoInlining)]
            set {
                if (!object.ReferenceEquals(_model, value)) {
                    _model = value;
                    if (_model != null && _model.PortraitTex != null) {
                        _portrait.Texture = _model.PortraitTex;
                    }
                }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void UpdateVisuals(PileType pileType, CardPreviewMode previewMode) { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void _EnterTree() { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void _ExitTree() { }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private void UpdatePortraitBlurParams() {
            UpdateBlurCalls++;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void SetPortraitTexture(FakeTexture tex) {
            if (_model != null) {
                _portrait.Texture = tex;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void OnFreedToPool() {
            _portrait.Texture = null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void OnReturnedFromPool() {
            _model = null;
        }
    }

    internal sealed class FakeTinyCard {
        public string LastBannerColor;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void SetCard(FakeCardModel card) {
            SetBannerColor(card.Rarity);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public void Set(FakeCardPoolModel pool, CardType type, CardRarity rarity) {
            SetBannerColor(rarity);
        }

        private void SetBannerColor(CardRarity rarity) {
            LastBannerColor = GetBannerColor(rarity);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private string GetBannerColor(CardRarity rarity) {
            return "vanilla:" + rarity;
        }
    }

    internal static class CardReplacementRegistry {
        private static bool _loaded;
        private static readonly Dictionary<string, string> Entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, string> UpgradeEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, FakeTexture> TextureCache = new Dictionary<string, FakeTexture>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded) {
            _loaded = loaded;
            Entries.Clear();
            UpgradeEntries.Clear();
            TextureCache.Clear();
            Entries["SovereignBlade"] = "sov.png";
            Entries["ExplicitNullCard"] = "explicit_null.png";
        }

        public static void SeedCache(string key, FakeTexture val) {
            TextureCache[key] = val;
        }

        public static FakeTexture GetCacheEntry(string key) {
            FakeTexture t;
            return TextureCache.TryGetValue(key, out t) ? t : null;
        }

        public static bool ContainsCacheKey(string key) {
            return TextureCache.ContainsKey(key);
        }

        public static string ResolveCardId(FakeCardModel model) {
            return model != null ? (model.CardId ?? string.Empty) : string.Empty;
        }

        public static bool TryGetTexture(string cardId, out FakeTexture texture) {
            texture = null;
            string img;
            if (string.IsNullOrWhiteSpace(cardId) || !Entries.TryGetValue(cardId.Trim(), out img)) {
                return false;
            }
            FakeTexture cached;
            if (TextureCache.TryGetValue(img, out cached)) {
                texture = cached;
                return texture != null;
            }
            texture = new FakeTexture { Name = "Reloaded:" + img };
            TextureCache[img] = texture;
            return true;
        }

        public static bool TryGetUpgradeTexture(string cardId, bool isUpgraded, out FakeTexture texture) {
            texture = null;
            if (UpgradeEntries.Count == 0 || string.IsNullOrWhiteSpace(cardId)) return false;
            string key = (cardId ?? "") + "|" + (isUpgraded ? "u" : "b");
            string img;
            if (!UpgradeEntries.TryGetValue(key, out img)) return false;
            FakeTexture cached;
            if (TextureCache.TryGetValue(img, out cached)) {
                texture = cached;
                return texture != null;
            }
            texture = new FakeTexture { Name = "Reloaded:" + img };
            TextureCache[img] = texture;
            return true;
        }

        public static bool IsReplacementTexture(FakeTexture tex) {
            return tex != null && tex.Name != null && (tex.Name.StartsWith("Reloaded:") || tex.Name.StartsWith("Sov"));
        }
    }

    internal static class AnimationReplacementRegistry {
        internal sealed class AnimationFrame {
            public string Image { get; set; }
            public int DurationMs { get; set; }
        }
        internal sealed class AnimationEntry {
            public string CardId { get; set; }
            public bool Loop { get; set; }
            public List<AnimationFrame> Frames { get; set; }
        }
        internal sealed class AnimationSession {
            public string CardId { get; set; }
            public AnimationEntry Entry { get; set; }
            public List<AnimationBinding> Bindings { get; set; }
            public int FrameIndex { get; set; }
            public double ElapsedMs { get; set; }
        }
        internal sealed class AnimationBinding {
            public ulong TargetId { get; set; }
            public FakeTextureRect Target { get; set; }
        }

        private static bool _loaded;
        private static readonly Dictionary<string, AnimationEntry> Entries = new Dictionary<string, AnimationEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, FakeTexture> TextureCache = new Dictionary<string, FakeTexture>(StringComparer.OrdinalIgnoreCase);
        internal static readonly Dictionary<string, AnimationSession> Sessions = new Dictionary<string, AnimationSession>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded) {
            _loaded = loaded;
            Entries.Clear();
            TextureCache.Clear();
            Sessions.Clear();
            Entries["MeteorShower"] = new AnimationEntry {
                CardId = "MeteorShower",
                Loop = true,
                Frames = new List<AnimationFrame> {
                    new AnimationFrame { Image = "meteor_frame0.png", DurationMs = 33 },
                    new AnimationFrame { Image = "meteor_frame1.png", DurationMs = 33 }
                }
            };
        }

        public static void SeedCache(string path, FakeTexture tex) { TextureCache[path] = tex; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static FakeTexture LoadTexture(string path) {
            FakeTexture cached;
            if (TextureCache.TryGetValue(path, out cached)) return cached;
            FakeTexture loaded = new FakeTexture { Name = "AnimLoaded:" + path };
            TextureCache[path] = loaded;
            return loaded;
        }

        public static bool HasAnimation(string cardId) {
            return !string.IsNullOrWhiteSpace(cardId) && Entries.ContainsKey(cardId.Trim());
        }

        public static bool TryGetFallbackTexture(string cardId, out FakeTexture texture) {
            texture = null;
            AnimationEntry e;
            if (string.IsNullOrWhiteSpace(cardId) || !Entries.TryGetValue(cardId.Trim(), out e) || e.Frames.Count == 0) return false;
            texture = LoadTexture(e.Frames[0].Image);
            return texture != null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool Bind(string cardId, params FakeTextureRect[] targets) {
            Harness.AnimBindCalls++;
            if (string.IsNullOrWhiteSpace(cardId) || !Entries.ContainsKey(cardId.Trim())) return false;
            string key = cardId.Trim();
            AnimationSession sess;
            if (!Sessions.TryGetValue(key, out sess)) {
                sess = new AnimationSession { CardId = key, Entry = Entries[key], Bindings = new List<AnimationBinding>() };
                Sessions[key] = sess;
            }
            for (int i = 0; i < targets.Length; i++) {
                FakeTextureRect t = targets[i];
                if (t == null) continue;
                bool dup = false;
                for (int j = 0; j < sess.Bindings.Count; j++) {
                    if (sess.Bindings[j].Target == t) { dup = true; break; }
                }
                if (!dup) {
                    sess.Bindings.Add(new AnimationBinding { TargetId = (ulong)RuntimeHelpers.GetHashCode(t), Target = t });
                    t.StretchMode = 6;
                }
            }
            ApplyCurrentFrame(sess);
            return true;
        }

        public static void ApplySessionCurrentFrame(string cardId) {
            AnimationSession sess;
            if (Sessions.TryGetValue(cardId.Trim(), out sess)) {
                ApplyCurrentFrame(sess);
            }
        }

        internal static void ApplySessionObj(AnimationSession sess) {
            ApplyCurrentFrame(sess);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Tick(double delta) {
            string[] keys = new string[Sessions.Count];
            Sessions.Keys.CopyTo(keys, 0);
            for (int i = 0; i < keys.Length; i++) {
                AnimationSession s = Sessions[keys[i]];
                if (s.Entry.Frames.Count > 1) {
                    s.ElapsedMs += delta * 1000.0;
                    if (s.ElapsedMs >= s.Entry.Frames[s.FrameIndex].DurationMs) {
                        s.ElapsedMs = 0.0;
                        s.FrameIndex = (s.FrameIndex + 1) % s.Entry.Frames.Count;
                    }
                }
                ApplyCurrentFrame(s);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ApplyCurrentFrame(AnimationSession session) {
            if (session == null || session.Entry == null || session.Entry.Frames.Count == 0) return;
            FakeTexture f = LoadTexture(session.Entry.Frames[session.FrameIndex % session.Entry.Frames.Count].Image);
            foreach (AnimationBinding b in session.Bindings) {
                if (b.Target != null) {
                    b.Target.Texture = f;
                    b.Target.Visible = f != null;
                    b.Target.StretchMode = 6;
                }
            }
        }

        public static void UnbindTargets(params FakeTextureRect[] targets) {
            Harness.AnimUnbindTargetCalls++;
            if (targets == null || targets.Length == 0) return;
            List<string> emptyKeys = new List<string>();
            foreach (KeyValuePair<string, AnimationSession> kv in Sessions) {
                kv.Value.Bindings.RemoveAll(delegate(AnimationBinding b) {
                    for (int i = 0; i < targets.Length; i++) {
                        if (targets[i] != null && b.Target == targets[i]) return true;
                    }
                    return false;
                });
                if (kv.Value.Bindings.Count == 0) emptyKeys.Add(kv.Key);
            }
            for (int i = 0; i < emptyKeys.Count; i++) Sessions.Remove(emptyKeys[i]);
        }

        public static void Unbind(string cardId) {
            Harness.AnimUnbindCardIdCalls++;
            if (!string.IsNullOrWhiteSpace(cardId)) Sessions.Remove(cardId.Trim());
        }

        public static bool IsTargetBound(string cardId, FakeTextureRect rect) {
            AnimationSession s;
            if (rect == null || !Sessions.TryGetValue(cardId, out s)) return false;
            for (int i = 0; i < s.Bindings.Count; i++) {
                if (s.Bindings[i].Target == rect) return true;
            }
            return false;
        }

        public static int GetBindingCount(string cardId) {
            AnimationSession s;
            return Sessions.TryGetValue(cardId, out s) ? s.Bindings.Count : 0;
        }

        public static AnimationBinding GetFirstBindingForTarget(string cardId, FakeTextureRect rect) {
            AnimationSession s;
            if (rect == null || !Sessions.TryGetValue(cardId, out s)) return null;
            for (int i = 0; i < s.Bindings.Count; i++) {
                if (s.Bindings[i].Target == rect) return s.Bindings[i];
            }
            return null;
        }
    }

    internal static class RandomReplacementRegistry {
        private static bool _loaded;
        private static readonly Dictionary<string, object> Records = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, FakeTexture> TextureCache = new Dictionary<string, FakeTexture>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded) {
            _loaded = loaded;
            Records.Clear();
            TextureCache.Clear();
        }
        public static void SeedCache(string path, FakeTexture tex) { TextureCache[path] = tex; }
        public static FakeTexture LoadTexture(string path) {
            FakeTexture cached;
            if (TextureCache.TryGetValue(path, out cached)) return cached;
            FakeTexture loaded = new FakeTexture { Name = "RandLoaded:" + path };
            TextureCache[path] = loaded;
            return loaded;
        }
        public static bool TryGetTexture(string cardId, ulong instId, int logicalKey, out FakeTexture tex) {
            tex = null;
            return false;
        }
    }

    internal static class PortraitPatch {
        internal sealed class PortraitState {
            public FakeTexture Texture { get; set; }
            public int StretchMode { get; set; }
        }

        private static readonly System.Reflection.FieldInfo PortraitField = typeof(FakeNCard).GetField("_portrait");
        private static readonly System.Reflection.FieldInfo AncientPortraitField = typeof(FakeNCard).GetField("_ancientPortrait");
        private static readonly System.Reflection.MethodInfo UpdatePortraitBlurParamsMethod = typeof(FakeNCard).GetMethod("UpdatePortraitBlurParams", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        private static readonly Dictionary<string, PortraitState> DefaultPortraitStates = new Dictionary<string, PortraitState>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, PortraitState> DefaultAncientPortraitStates = new Dictionary<string, PortraitState>(StringComparer.OrdinalIgnoreCase);

        public static void Reset() {
            DefaultPortraitStates.Clear();
            DefaultAncientPortraitStates.Clear();
        }

        public static void SeedLegacyDefaultState(string cardId, FakeTexture tex, int stretch) {
            DefaultPortraitStates[cardId] = new PortraitState { Texture = tex, StretchMode = stretch };
        }
        public static bool HasLegacyPortraitState(string cardId) {
            return DefaultPortraitStates.ContainsKey(cardId);
        }
        public static FakeTexture GetLegacyPortraitTex(string cardId) {
            PortraitState st;
            return DefaultPortraitStates.TryGetValue(cardId, out st) ? st.Texture : null;
        }

        private static void UpdateVisualsPostfix(FakeNCard __instance, PileType pileType, CardPreviewMode previewMode) { TryReplacePortrait(__instance); }
        private static void EnterTreePostfix(FakeNCard __instance) { TryReplacePortrait(__instance); }
        private static void SetPortraitTexturePostfix(FakeNCard __instance) { TryOverridePortraitTexture(__instance); }

        public static void InvokeTryReplacePortrait(FakeNCard card) { TryReplacePortrait(card); }
        public static void InvokeRemember(string cardId, FakeTextureRect rect, Dictionary<string, PortraitState> cache) { RememberDefaultState(cardId, rect, cache); }
        public static void InvokeRestore(string cardId, FakeTextureRect rect, Dictionary<string, PortraitState> cache) { RestoreDefaultState(cardId, rect, cache); }
        public static void InvokeClearGen(string cardId, FakeTextureRect rect, Dictionary<string, PortraitState> cache) { ClearGeneratedTextureIfUnrestored(cardId, rect, cache); }
        public static void InvokeApplyTex(FakeTextureRect rect, FakeTexture tex) { ApplyPortraitTexture(rect, tex); }

        private static void TryReplacePortrait(FakeNCard __instance) {
            if (__instance == null || __instance.Model == null) return;
            string cardId = CardReplacementRegistry.ResolveCardId(__instance.Model);
            FakeTextureRect val = __instance._portrait;
            FakeTextureRect val2 = __instance._ancientPortrait;
            RememberDefaultState(cardId, val, DefaultPortraitStates);
            RememberDefaultState(cardId, val2, DefaultAncientPortraitStates);
            FakeTexture tex;
            if (!TryResolveReplacementTexture(__instance.Model, cardId, __instance.InstanceId, RuntimeHelpers.GetHashCode(__instance.Model), out tex) || tex == null) {
                AnimationReplacementRegistry.UnbindTargets(val, val2);
                AnimationReplacementRegistry.Unbind(cardId);
                RestoreDefaultState(cardId, val, DefaultPortraitStates);
                RestoreDefaultState(cardId, val2, DefaultAncientPortraitStates);
                ClearGeneratedTextureIfUnrestored(cardId, val, DefaultPortraitStates);
                ClearGeneratedTextureIfUnrestored(cardId, val2, DefaultAncientPortraitStates);
                return;
            }
            bool anim = AnimationReplacementRegistry.HasAnimation(cardId);
            ApplyPortraitTexture(val, tex);
            ApplyPortraitTexture(val2, tex);
            if (anim) AnimationReplacementRegistry.Bind(cardId, val, val2);
            else AnimationReplacementRegistry.UnbindTargets(val, val2);
        }

        private static void TryOverridePortraitTexture(FakeNCard __instance) {
            if (__instance == null || __instance.Model == null) return;
            string cardId = CardReplacementRegistry.ResolveCardId(__instance.Model);
            FakeTexture tex;
            if (TryResolveReplacementTexture(__instance.Model, cardId, __instance.InstanceId, RuntimeHelpers.GetHashCode(__instance.Model), out tex) && tex != null) {
                ApplyPortraitTexture(__instance._portrait, tex);
                ApplyPortraitTexture(__instance._ancientPortrait, tex);
            }
        }

        private static void ApplyPortraitTexture(FakeTextureRect rect, FakeTexture tex) {
            if (rect != null) { rect.Texture = tex; rect.StretchMode = 6; }
        }

        public static bool TryResolveReplacementTexture(FakeCardModel model, string cardId, ulong instanceId, int logicalKey, out FakeTexture tex) {
            if (CardReplacementRegistry.TryGetUpgradeTexture(cardId, model != null && model.IsUpgraded, out tex)) return true;
            return CardReplacementRegistry.TryGetTexture(cardId, out tex) ||
                   AnimationReplacementRegistry.TryGetFallbackTexture(cardId, out tex) ||
                   RandomReplacementRegistry.TryGetTexture(cardId, instanceId, logicalKey, out tex);
        }

        private static void RememberDefaultState(string cardId, FakeTextureRect rect, Dictionary<string, PortraitState> cache) {
            if (!string.IsNullOrWhiteSpace(cardId) && rect != null && !cache.ContainsKey(cardId) && !CardReplacementRegistry.IsReplacementTexture(rect.Texture)) {
                cache[cardId] = new PortraitState { Texture = rect.Texture, StretchMode = rect.StretchMode };
            }
        }

        private static void RestoreDefaultState(string cardId, FakeTextureRect rect, Dictionary<string, PortraitState> cache) {
            PortraitState st;
            if (!string.IsNullOrWhiteSpace(cardId) && rect != null && cache.TryGetValue(cardId, out st)) {
                if (st.Texture != null && !Harness.IsFakeObjectValid(st.Texture)) {
                    throw new ObjectDisposedException("Simulated unguarded disposed texture!");
                }
                rect.Texture = st.Texture;
                rect.StretchMode = st.StretchMode;
            }
        }

        private static void ClearGeneratedTextureIfUnrestored(string cardId, FakeTextureRect rect, Dictionary<string, PortraitState> cache) {
            if (rect != null && !cache.ContainsKey(cardId) && CardReplacementRegistry.IsReplacementTexture(rect.Texture)) {
                rect.Texture = null;
            }
        }
    }

    internal static class CustomFrameRuntime {
        internal sealed class Snapshot {
            public FakeControl Control = null;
            public int Position = 0;
            public int Size = 0;
            public float Scale = 1f;
            public int Pivot = 0;
            public float Rotation = 0f;
            public bool Visible = true;
            public bool Clip = false;
            public FakeTexture Texture = null;
            public FakeMaterial Material = null;
            public int Modulate = 0;
            public int SelfModulate = 0;
            public int Expand = 0;
            public int Stretch = 0;
        }

        internal sealed class State {
            public readonly Dictionary<FakeControl, Snapshot> Originals = new Dictionary<FakeControl, Snapshot>();
            public readonly List<FakeSurfaceNode> Surfaces = new List<FakeSurfaceNode>();
        }

        private static readonly ConditionalWeakTable<FakeNCard, State> States = new ConditionalWeakTable<FakeNCard, State>();
        private static readonly Dictionary<string, FakeTexture> Textures = new Dictionary<string, FakeTexture>();

        public static void Reset() {
            Textures.Clear();
        }
        public static void SeedCache(string path, FakeTexture tex) { Textures[path] = tex; }

        public static void SeedStateForTest(FakeNCard card, Snapshot[] snaps, FakeSurfaceNode[] surfs) {
            State st = States.GetOrCreateValue(card);
            for (int i = 0; i < snaps.Length; i++) st.Originals[snaps[i].Control] = snaps[i];
            for (int i = 0; i < surfs.Length; i++) st.Surfaces.Add(surfs[i]);
        }

        public static bool TryGetStateForTest(FakeNCard card, out IList<object> snaps, out IList<object> surfs) {
            State st;
            if (card == null || !States.TryGetValue(card, out st)) {
                snaps = null; surfs = null; return false;
            }
            List<object> l1 = new List<object>();
            foreach (Snapshot s in st.Originals.Values) l1.Add(s);
            List<object> l2 = new List<object>();
            for (int i = 0; i < st.Surfaces.Count; i++) l2.Add(st.Surfaces[i]);
            snaps = l1; surfs = l2; return true;
        }
        public static void RemoveStateForTest(FakeNCard card) { if (card != null) States.Remove(card); }
        public static bool HasStateForTest(FakeNCard card) { State st; return card != null && States.TryGetValue(card, out st); }

        public static FakeTexture Load(string path) {
            if (string.IsNullOrWhiteSpace(path)) return null;
            FakeTexture val;
            if (Textures.TryGetValue(path, out val)) return val;
            FakeTexture loaded = new FakeTexture { Name = "CfLoaded:" + path };
            Textures[path] = loaded;
            return loaded;
        }

        public static void Restore(FakeNCard card) {
            State st;
            if (!States.TryGetValue(card, out st)) return;
            foreach (Snapshot s in st.Originals.Values) {
                FakeTextureRect tr = s.Control as FakeTextureRect;
                if (tr != null) {
                    if (s.Texture != null && !Harness.IsFakeObjectValid(s.Texture)) throw new ObjectDisposedException("Unguarded cf tex");
                    tr.Texture = s.Texture;
                }
            }
            States.Remove(card);
        }
    }

    internal static class FramePatch {
        internal sealed class MaskState {
            public FakeMaterial Before;
            public FakeMaterial Applied;
        }

        private static readonly ConditionalWeakTable<FakeNCard, MaskState> MaskStates = new ConditionalWeakTable<FakeNCard, MaskState>();
        public static FakeMaterial MaskLoadResult = new FakeMaterial { Name = "MaskMat" };

        public static void SetMaskForTest(FakeNCard card, FakeMaterial applied, FakeMaterial before) {
            MaskState ms = MaskStates.GetOrCreateValue(card);
            ms.Applied = applied;
            ms.Before = before;
        }
        public static bool TryGetMaskForTest(FakeNCard card, out object applied, out object before) {
            MaskState ms;
            if (card != null && MaskStates.TryGetValue(card, out ms)) {
                applied = ms.Applied; before = ms.Before; return true;
            }
            applied = null; before = null; return false;
        }
        public static void RemoveMaskForTest(FakeNCard card) { if (card != null) MaskStates.Remove(card); }
        public static bool HasMaskForTest(FakeNCard card) { MaskState ms; return card != null && MaskStates.TryGetValue(card, out ms); }
        public static void InvokeApplyPortraitMask(FakeNCard card, bool ancient) { ApplyPortraitMask(card, ancient); }

        private static void ApplyPortraitMask(FakeNCard card, bool ancient) {
            MaskState ms;
            if (!ancient && MaskStates.TryGetValue(card, out ms)) {
                if (ms.Before != null && !Harness.IsFakeObjectValid(ms.Before)) throw new ObjectDisposedException("Unguarded mask before");
                card.CanvasGroup.Material = ms.Before;
                MaskStates.Remove(card);
            }
        }
    }

    internal sealed class FormattedTextDocument {
        public bool HasFormatting { get; set; }
    }

    internal static class CardTextPresentation {
        internal sealed class State {
            public FakeCardModel Model;
        }
        private static readonly ConditionalWeakTable<FakeNCard, State> States = new ConditionalWeakTable<FakeNCard, State>();

        public static void ClearAllForTest() { }
        public static bool HasStateForTest(FakeNCard card) { State st; return card != null && States.TryGetValue(card, out st); }

        internal static void Apply(
            FakeNCard card, string layer, string title, string description, string type,
            FormattedTextDocument titleFormat, FormattedTextDocument descriptionFormat, FormattedTextDocument typeFormat, bool? descriptionVisible
        ) {
            Harness.TextOriginalApplyBodies++;
            State st = States.GetOrCreateValue(card);
            st.Model = card.Model;
        }

        internal static void ClearAll(FakeNCard card) {
            string[] layers = new string[] { "variant", "upgrade", "common" };
            for (int i = 0; i < layers.Length; i++) {
                if (layers[i].Length > 0 && i == 0) {
                    Harness.TextOriginalClearAllBodies++;
                }
            }
            States.Remove(card);
        }
    }

    internal static class TextPatch {
        private static void ExitTreePrefix(FakeNCard __instance) {
            CardTextPresentation.ClearAll(__instance);
        }

        private static void FreedToPoolPrefix(FakeNCard __instance) {
            CardTextPresentation.ClearAll(__instance);
        }
    }

    internal static class FrameReplacementRegistry {
        internal sealed class FrameReplacementEntry {
            public string CardId { get; set; }
            public string UiMode { get; set; }
        }

        private static bool _loaded;
        private static readonly Dictionary<string, FrameReplacementEntry> Entries = new Dictionary<string, FrameReplacementEntry>(StringComparer.OrdinalIgnoreCase);

        public static void Reset(bool loaded, int ancientCount) {
            _loaded = loaded;
            Entries.Clear();
            string[] ids = new string[] {
                "MegaCrit.Sts2.Core.Models.Cards.MeteorShower",
                typeof(SovereignBlade).FullName,
                "MegaCrit.Sts2.Core.Models.Cards.TheSealedThrone"
            };
            for (int i = 0; i < ancientCount && i < ids.Length; i++) {
                Entries[ids[i]] = new FrameReplacementEntry { CardId = ids[i], UiMode = "Ancient" };
            }
        }

        public static bool ShouldSpoofAncientUi(string cardId) {
            Harness.FrameTryGetEntryAllocCount++;
            FrameReplacementEntry e;
            return !string.IsNullOrWhiteSpace(cardId) && Entries.TryGetValue(cardId.Trim(), out e) &&
                   string.Equals(e.UiMode, "Ancient", StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static class CardUiModeSpoofPatch {
        private static void Postfix(FakeCardModel __instance, ref CardRarity __result) {
            if ((int)__result != 5 && FrameReplacementRegistry.ShouldSpoofAncientUi(__instance != null ? __instance.CardId : "") && ShouldSpoofForUi()) {
                __result = CardRarity.Ancient;
            }
        }
        internal static bool ShouldSpoofForUi() {
            Harness.TinyShouldSpoofCalls++;
            return true;
        }
    }

    internal static class TinyCardBannerColorPatch {
        private static void Postfix(ref string __result, CardRarity rarity) {
            Harness.TinyBannerPostfixCalls++;
            if ((int)rarity != 5 && CardUiModeSpoofPatch.ShouldSpoofForUi()) {
                __result = "regent:" + rarity;
            }
        }
    }

    internal static class Harness {
        private static readonly HashSet<object> DisposedObjects = new HashSet<object>();
        public static int AnimBindCalls;
        public static int AnimUnbindTargetCalls;
        public static int AnimUnbindCardIdCalls;
        public static int TextOriginalApplyBodies;
        public static int TextOriginalClearAllBodies;
        public static int FrameTryGetEntryAllocCount;
        public static int TinyShouldSpoofCalls;
        public static int TinyBannerPostfixCalls;
        public static int SiblingTinyCalls;

        public static void ResetAll(bool loaded) {
            DisposedObjects.Clear();
            AnimBindCalls = 0;
            AnimUnbindTargetCalls = 0;
            AnimUnbindCardIdCalls = 0;
            TextOriginalApplyBodies = 0;
            TextOriginalClearAllBodies = 0;
            FrameTryGetEntryAllocCount = 0;
            TinyShouldSpoofCalls = 0;
            TinyBannerPostfixCalls = 0;
            SiblingTinyCalls = 0;
            CardReplacementRegistry.Reset(loaded);
            AnimationReplacementRegistry.Reset(loaded);
            RandomReplacementRegistry.Reset(loaded);
            PortraitPatch.Reset();
            CustomFrameRuntime.Reset();
            FrameReplacementRegistry.Reset(loaded, 3);
        }

        public static void MarkDisposed(object obj) {
            if (obj != null) DisposedObjects.Add(obj);
        }

        public static bool IsFakeObjectValid(object obj) {
            return obj != null && !DisposedObjects.Contains(obj);
        }

        public static void SiblingTinyBannerPostfix(ref string __result, CardRarity rarity) {
            Harness.SiblingTinyCalls++;
            __result = "sibling:" + rarity;
        }
    }
}
