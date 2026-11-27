using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;

namespace Sts2PerfCompatFix {
    internal enum CombatWindowPhase {
        Unknown = 0,
        Menu = 1,
        CombatSetup = 2,
        CombatPlay = 3,
        CombatTransition = 4
    }

    internal struct RenderingPipelineSnapshot {
        public long Canvas;
        public long Mesh;
        public long Surface;
        public long Draw;
        public long Specialization;
        public long TextureMemBytes;
        public long BufferMemBytes;
        public long VideoMemBytes;

        public RenderingPipelineSnapshot DeltaFrom(RenderingPipelineSnapshot prev) {
            RenderingPipelineSnapshot d = new RenderingPipelineSnapshot();
            d.Canvas = Canvas >= prev.Canvas ? (Canvas - prev.Canvas) : 0L;
            d.Mesh = Mesh >= prev.Mesh ? (Mesh - prev.Mesh) : 0L;
            d.Surface = Surface >= prev.Surface ? (Surface - prev.Surface) : 0L;
            d.Draw = Draw >= prev.Draw ? (Draw - prev.Draw) : 0L;
            d.Specialization = Specialization >= prev.Specialization ? (Specialization - prev.Specialization) : 0L;
            d.TextureMemBytes = TextureMemBytes - prev.TextureMemBytes;
            d.BufferMemBytes = BufferMemBytes - prev.BufferMemBytes;
            d.VideoMemBytes = VideoMemBytes - prev.VideoMemBytes;
            return d;
        }

        public bool HasAnyPipelineCompilations() {
            return Canvas > 0L || Mesh > 0L || Surface > 0L || Draw > 0L || Specialization > 0L;
        }
    }

    internal interface IRenderingInfoProvider {
        bool TryCapture(out RenderingPipelineSnapshot snapshot);
    }

    internal sealed class GodotRenderingInfoProvider : IRenderingInfoProvider {
        public bool TryCapture(out RenderingPipelineSnapshot snapshot) {
            snapshot = default(RenderingPipelineSnapshot);
            try {
                snapshot.Canvas = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsCanvas);
                snapshot.Mesh = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsMesh);
                snapshot.Surface = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsSurface);
                snapshot.Draw = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsDraw);
                snapshot.Specialization = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.PipelineCompilationsSpecialization);
                snapshot.TextureMemBytes = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed);
                snapshot.BufferMemBytes = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed);
                snapshot.VideoMemBytes = (long)RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.VideoMemUsed);
                return true;
            } catch {
                return false;
            }
        }
    }

    internal struct CandidateLoadRecord {
        public string Path;
        public double Ms;
        public bool WasCached;
        public bool PreloadHeld;
        public bool LoadSucceeded;
        public bool ValidReuseCacheMode;
        public bool InCombat;
    }

    internal struct CombatPerfFrameSample {
        public CombatWindowPhase Phase;
        public int ActiveCombatToken;
        public int CardPlayCount;
        public int CardDrawCount;
        public string FirstCardPlayId;
        public int UpdatePortraitCount;
        public long UpdatePortraitTicks;
        public int PortraitGetterCount;
        public long PortraitGetterTicks;
        public int PlayFxTopCount;
        public long PlayFxTopTicks;
        public string LastPlayFxPick;
        public bool HasPipelineSnapshot;
        public RenderingPipelineSnapshot PipeDelta;
        public RenderingPipelineSnapshot PipeCurrent;
        public int CandidateCount;
        public CandidateLoadRecord Cand0;
        public CandidateLoadRecord Cand1;
        public CandidateLoadRecord Cand2;
        public CandidateLoadRecord Cand3;
    }

    internal sealed class CombatPerfTracker {
        private struct PendingCombatEndCompletion {
            public int Token;
            public bool Succeeded;
        }

        private readonly IRenderingInfoProvider _renderingInfo;
        private readonly double _ticksToMs;
        private readonly object _asyncLock = new object();
        private readonly Queue<PendingCombatEndCompletion> _completedEndQueue = new Queue<PendingCombatEndCompletion>(8);
        private int _pendingEndCount;

        private CombatWindowPhase _phase = CombatWindowPhase.Unknown;
        private int _activeCombatToken;
        private bool _currentCombatEndStarted;
        private string _lastCombatId;

        private int _frameCardPlayCount;
        private int _frameCardDrawCount;
        private string _frameFirstCardPlayId;
        private int _frameUpdatePortraitCount;
        private long _frameUpdatePortraitTicks;
        private int _framePortraitGetterCount;
        private long _framePortraitGetterTicks;
        private int _framePlayFxTopCount;
        private long _framePlayFxTopTicks;
        private string _frameLastPlayFxPick;

        private readonly CandidateLoadRecord[] _frameCands = new CandidateLoadRecord[4];
        private int _frameCandCount;

        private bool _hasFirstPipeSnap;
        private bool _hasPrevPipeSnap;
        private RenderingPipelineSnapshot _firstPipeSnap;
        private RenderingPipelineSnapshot _prevPipeSnap;

        // Bounded uncached combat breakdown so summary reports real categories instead of top-3 extrapolations.
        private readonly Dictionary<string, int> _uncachedCombatPaths = new Dictionary<string, int>(24, StringComparer.Ordinal);
        private int _uncachedCombatPathOverflow;
        private long _uncachedCatCardPortrait;
        private long _uncachedCatShaderOrMat;
        private long _uncachedCatAudio;
        private long _uncachedCatVfxOrScene;
        private long _uncachedCatOtherTex;
        private long _uncachedCatOther;

        // Session aggregates.
        private long _sessCombatSetups;
        private long _sessCombatEndStarts;
        private long _sessCombatEndsCompleted;
        private long _sessCombatResets;
        private long _sessStaleAsyncEndsIgnored;
        private long _sessCardPlays;
        private long _sessCardDraws;
        private long _sessRawLoadCalls;
        private long _sessRawLoadUncachedInCombat;
        private long _sessRawLoadUncachedNonCombat;
        private long _sessRawLoadHeldValidInCombat;
        private long _sessRawLoadHeldMismatchInCombat;
        private long _sessRawLoadHeldNonCombat;
        private long _sessUpdatePortraitCalls;
        private long _sessUpdatePortraitTicks;
        private long _sessPortraitGetterCalls;
        private long _sessPortraitGetterTicks;
        private long _sessPlayFxTopCalls;
        private long _sessPlayFxTopTicks;

        public CombatPerfTracker(IRenderingInfoProvider renderingInfo, double ticksToMs) {
            if (renderingInfo == null) throw new ArgumentNullException("renderingInfo");
            _renderingInfo = renderingInfo;
            _ticksToMs = ticksToMs > 0.0 ? ticksToMs : (1000.0 / Stopwatch.Frequency);
        }

        public CombatWindowPhase CurrentPhase {
            get { return _phase; }
        }

        public int ActiveCombatToken {
            get { return _activeCombatToken; }
        }

        public bool HasPendingCompletions {
            get { return Volatile.Read(ref _pendingEndCount) > 0; }
        }

        internal object AsyncLockForTest {
            get { return _asyncLock; }
        }

        public bool IsCombatWindowActive {
            get {
                return _phase == CombatWindowPhase.CombatSetup
                    || _phase == CombatWindowPhase.CombatPlay
                    || _phase == CombatWindowPhase.CombatTransition;
            }
        }

        public void Reset() {
            _phase = CombatWindowPhase.Unknown;
            _activeCombatToken = 0;
            _currentCombatEndStarted = false;
            _lastCombatId = null;
            lock (_asyncLock) {
                _completedEndQueue.Clear();
                Volatile.Write(ref _pendingEndCount, 0);
            }
            ResetFrameAccumulators();
            _hasFirstPipeSnap = false;
            _hasPrevPipeSnap = false;
            _firstPipeSnap = default(RenderingPipelineSnapshot);
            _prevPipeSnap = default(RenderingPipelineSnapshot);
            _uncachedCombatPaths.Clear();
            _uncachedCombatPathOverflow = 0;
            _uncachedCatCardPortrait = 0L;
            _uncachedCatShaderOrMat = 0L;
            _uncachedCatAudio = 0L;
            _uncachedCatVfxOrScene = 0L;
            _uncachedCatOtherTex = 0L;
            _uncachedCatOther = 0L;
            _sessCombatSetups = 0L;
            _sessCombatEndStarts = 0L;
            _sessCombatEndsCompleted = 0L;
            _sessCombatResets = 0L;
            _sessStaleAsyncEndsIgnored = 0L;
            _sessCardPlays = 0L;
            _sessCardDraws = 0L;
            _sessRawLoadCalls = 0L;
            _sessRawLoadUncachedInCombat = 0L;
            _sessRawLoadUncachedNonCombat = 0L;
            _sessRawLoadHeldValidInCombat = 0L;
            _sessRawLoadHeldMismatchInCombat = 0L;
            _sessRawLoadHeldNonCombat = 0L;
            _sessUpdatePortraitCalls = 0L;
            _sessUpdatePortraitTicks = 0L;
            _sessPortraitGetterCalls = 0L;
            _sessPortraitGetterTicks = 0L;
            _sessPlayFxTopCalls = 0L;
            _sessPlayFxTopTicks = 0L;
        }

        public void OnMenuEntered() {
            if (IsCombatWindowActive) {
                _activeCombatToken++;
                _currentCombatEndStarted = false;
                _sessCombatResets++;
            }
            _phase = CombatWindowPhase.Menu;
        }

        public void OnCombatReset() {
            if (!IsCombatWindowActive) return;
            _activeCombatToken++;
            _currentCombatEndStarted = false;
            _phase = CombatWindowPhase.Unknown;
            _sessCombatResets++;
        }

        public int OnCombatSetupStart(string combatIdLabel) {
            _activeCombatToken++;
            _currentCombatEndStarted = false;
            _lastCombatId = combatIdLabel;
            _phase = CombatWindowPhase.CombatSetup;
            _sessCombatSetups++;
            return _activeCombatToken;
        }

        public void OnCombatSetupEnd(int token) {
            if (token == _activeCombatToken && _phase == CombatWindowPhase.CombatSetup) {
                _phase = CombatWindowPhase.CombatPlay;
            }
        }

        public int BeginCombatEndTransition() {
            if (_activeCombatToken <= 0 || _currentCombatEndStarted) {
                return 0;
            }
            _currentCombatEndStarted = true;
            _phase = CombatWindowPhase.CombatTransition;
            _sessCombatEndStarts++;
            return _activeCombatToken;
        }

        public void ObserveEndCombatTask(Task task, int combatToken, Action scheduleMainThreadDrain) {
            if (combatToken <= 0) return;
            if (task == null) {
                CompleteCombatEndOnMainThread(combatToken, true);
                return;
            }
            if (task.IsCompleted) {
                CompleteCombatEndOnMainThread(combatToken, !task.IsFaulted && !task.IsCanceled);
                return;
            }
            task.ContinueWith(delegate(Task completed) {
                EnqueueCompletedEndFromAnyThread(combatToken, !completed.IsFaulted && !completed.IsCanceled);
                if (scheduleMainThreadDrain != null) {
                    try { scheduleMainThreadDrain(); } catch {}
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public void EnqueueCompletedEndFromAnyThread(int token, bool succeeded) {
            lock (_asyncLock) {
                if (_completedEndQueue.Count < 32) {
                    _completedEndQueue.Enqueue(new PendingCombatEndCompletion {
                        Token = token,
                        Succeeded = succeeded
                    });
                    Volatile.Write(ref _pendingEndCount, _completedEndQueue.Count);
                }
            }
        }

        public void DrainPendingCompletionsOnMainThread() {
            if (Volatile.Read(ref _pendingEndCount) == 0) return;
            for (;;) {
                PendingCombatEndCompletion item;
                lock (_asyncLock) {
                    if (_completedEndQueue.Count == 0) {
                        Volatile.Write(ref _pendingEndCount, 0);
                        break;
                    }
                    item = _completedEndQueue.Dequeue();
                    Volatile.Write(ref _pendingEndCount, _completedEndQueue.Count);
                }
                CompleteCombatEndOnMainThread(item.Token, item.Succeeded);
            }
        }

        private void CompleteCombatEndOnMainThread(int token, bool succeeded) {
            if (token != _activeCombatToken || _phase != CombatWindowPhase.CombatTransition) {
                _sessStaleAsyncEndsIgnored++;
                return;
            }
            if (succeeded) {
                _sessCombatEndsCompleted++;
            }
            _phase = CombatWindowPhase.Unknown;
        }

        public void RecordCardPlay() {
            RecordCardPlay(null);
        }

        public void RecordCardPlay(string cardId) {
            _frameCardPlayCount++;
            _sessCardPlays++;
            if (string.IsNullOrEmpty(_frameFirstCardPlayId) && !string.IsNullOrEmpty(cardId)) {
                _frameFirstCardPlayId = cardId;
            }
        }

        public void RecordCardDraw() {
            _frameCardDrawCount++;
            _sessCardDraws++;
        }

        public void RecordUpdatePortrait(long ticks) {
            if (ticks < 0L) ticks = 0L;
            _frameUpdatePortraitCount++;
            _frameUpdatePortraitTicks += ticks;
            _sessUpdatePortraitCalls++;
            _sessUpdatePortraitTicks += ticks;
        }

        public void RecordPortraitGetter(long ticks) {
            if (ticks < 0L) ticks = 0L;
            _framePortraitGetterCount++;
            _framePortraitGetterTicks += ticks;
            _sessPortraitGetterCalls++;
            _sessPortraitGetterTicks += ticks;
        }

        public void RecordPlayFxTop(string pickLabel, long ticks) {
            if (ticks < 0L) ticks = 0L;
            _framePlayFxTopCount++;
            _framePlayFxTopTicks += ticks;
            _sessPlayFxTopCalls++;
            _sessPlayFxTopTicks += ticks;
            if (!string.IsNullOrEmpty(pickLabel)) {
                _frameLastPlayFxPick = pickLabel;
            }
        }

        public void RecordRawResLoad(string path, long ticks, bool wasCached, bool preloadHeld, bool loadSucceeded, bool validReuseCacheMode) {
            if (string.IsNullOrEmpty(path)) return;
            if (ticks < 0L) ticks = 0L;
            _sessRawLoadCalls++;
            bool inCombat = IsCombatWindowActive;

            if (preloadHeld) {
                if (!inCombat) {
                    _sessRawLoadHeldNonCombat++;
                } else if (loadSucceeded && validReuseCacheMode) {
                    _sessRawLoadHeldValidInCombat++;
                } else {
                    _sessRawLoadHeldMismatchInCombat++;
                }
            } else if (!wasCached) {
                if (inCombat) {
                    _sessRawLoadUncachedInCombat++;
                    ClassifyUncachedCombatPath(path);
                } else {
                    _sessRawLoadUncachedNonCombat++;
                }
            }

            double ms = ticks * _ticksToMs;
            bool shouldTrack = ms >= 2.0 || (!wasCached && inCombat) || preloadHeld;
            if (!shouldTrack) return;

            CandidateLoadRecord rec = new CandidateLoadRecord {
                Path = path,
                Ms = ms,
                WasCached = wasCached,
                PreloadHeld = preloadHeld,
                LoadSucceeded = loadSucceeded,
                ValidReuseCacheMode = validReuseCacheMode,
                InCombat = inCombat
            };

            if (_frameCandCount < 4) {
                _frameCands[_frameCandCount] = rec;
                _frameCandCount++;
                return;
            }

            int minIdx = 0;
            for (int i = 1; i < 4; i++) {
                if (_frameCands[i].Ms < _frameCands[minIdx].Ms) {
                    minIdx = i;
                }
            }
            if (rec.Ms > _frameCands[minIdx].Ms) {
                _frameCands[minIdx] = rec;
            }
        }

        private void ClassifyUncachedCombatPath(string path) {
            if (path.IndexOf("card_portrait", StringComparison.OrdinalIgnoreCase) >= 0
                    || path.IndexOf("/card_art/", StringComparison.OrdinalIgnoreCase) >= 0
                    || path.IndexOf("_card_art.", StringComparison.OrdinalIgnoreCase) >= 0) {
                _uncachedCatCardPortrait++;
            } else if (path.EndsWith(".gdshader", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".tres", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".material", StringComparison.OrdinalIgnoreCase)) {
                _uncachedCatShaderOrMat++;
            } else if (path.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".ogg", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) {
                _uncachedCatAudio++;
            } else if (path.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase)
                    || path.IndexOf("/vfx/", StringComparison.OrdinalIgnoreCase) >= 0) {
                _uncachedCatVfxOrScene++;
            } else if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                    || path.EndsWith(".svg", StringComparison.OrdinalIgnoreCase)) {
                _uncachedCatOtherTex++;
            } else {
                _uncachedCatOther++;
            }

            int existing;
            if (_uncachedCombatPaths.TryGetValue(path, out existing)) {
                _uncachedCombatPaths[path] = existing + 1;
            } else if (_uncachedCombatPaths.Count < 24) {
                _uncachedCombatPaths[path] = 1;
            } else {
                _uncachedCombatPathOverflow++;
            }
        }

        public void CaptureFrameSample(out CombatPerfFrameSample sample) {
            DrainPendingCompletionsOnMainThread();
            sample = new CombatPerfFrameSample();
            sample.Phase = _phase;
            sample.ActiveCombatToken = _activeCombatToken;
            sample.CardPlayCount = _frameCardPlayCount;
            sample.CardDrawCount = _frameCardDrawCount;
            sample.FirstCardPlayId = _frameFirstCardPlayId;
            sample.UpdatePortraitCount = _frameUpdatePortraitCount;
            sample.UpdatePortraitTicks = _frameUpdatePortraitTicks;
            sample.PortraitGetterCount = _framePortraitGetterCount;
            sample.PortraitGetterTicks = _framePortraitGetterTicks;
            sample.PlayFxTopCount = _framePlayFxTopCount;
            sample.PlayFxTopTicks = _framePlayFxTopTicks;
            sample.LastPlayFxPick = _frameLastPlayFxPick;
            sample.CandidateCount = _frameCandCount;
            sample.Cand0 = _frameCands[0];
            sample.Cand1 = _frameCands[1];
            sample.Cand2 = _frameCands[2];
            sample.Cand3 = _frameCands[3];

            RenderingPipelineSnapshot snap;
            if (_renderingInfo.TryCapture(out snap)) {
                sample.HasPipelineSnapshot = true;
                sample.PipeCurrent = snap;
                if (!_hasFirstPipeSnap) {
                    _firstPipeSnap = snap;
                    _hasFirstPipeSnap = true;
                }
                if (_hasPrevPipeSnap) {
                    sample.PipeDelta = snap.DeltaFrom(_prevPipeSnap);
                }
                _prevPipeSnap = snap;
                _hasPrevPipeSnap = true;
            }

            ResetFrameAccumulators();
        }

        public string FormatHitchTelemetrySuffix(ref CombatPerfFrameSample sample) {
            StringBuilder sb = new StringBuilder(256);
            sb.Append(" Win=").Append(sample.Phase.ToString());
            if (sample.ActiveCombatToken > 0) {
                sb.Append("#").Append(sample.ActiveCombatToken);
            }
            if (sample.CardPlayCount > 0 || sample.CardDrawCount > 0) {
                sb.Append(" Cards[play=").Append(sample.CardPlayCount)
                  .Append(",draw=").Append(sample.CardDrawCount).Append("]");
            }
            if (sample.UpdatePortraitCount > 0 || sample.PortraitGetterCount > 0) {
                sb.Append(" CardPort[upd=").Append((sample.UpdatePortraitTicks * _ticksToMs).ToString("F2")).Append("ms(x").Append(sample.UpdatePortraitCount)
                  .Append("),get=").Append((sample.PortraitGetterTicks * _ticksToMs).ToString("F2")).Append("ms(x").Append(sample.PortraitGetterCount).Append(")]");
            }
            if (sample.HasPipelineSnapshot) {
                if (sample.PipeDelta.HasAnyPipelineCompilations()) {
                    sb.Append(" PipeDelta[c=").Append(sample.PipeDelta.Canvas)
                      .Append(",m=").Append(sample.PipeDelta.Mesh)
                      .Append(",s=").Append(sample.PipeDelta.Surface)
                      .Append(",d=").Append(sample.PipeDelta.Draw)
                      .Append(",sp=").Append(sample.PipeDelta.Specialization).Append("]");
                }
                if (sample.PipeCurrent.VideoMemBytes > 0L || sample.PipeCurrent.TextureMemBytes > 0L) {
                    sb.Append(" Vram[tex=").Append((sample.PipeCurrent.TextureMemBytes / (1024L * 1024L))).Append("MB")
                      .Append(",vid=").Append((sample.PipeCurrent.VideoMemBytes / (1024L * 1024L))).Append("MB]");
                }
            }
            if (sample.PlayFxTopCount > 0) {
                sb.Append(" PlayFx[pick=").Append(string.IsNullOrEmpty(sample.LastPlayFxPick) ? "none" : sample.LastPlayFxPick)
                  .Append(",top=").Append((sample.PlayFxTopTicks * _ticksToMs).ToString("F2")).Append("ms(x").Append(sample.PlayFxTopCount).Append(")]");
            }
            if (sample.CandidateCount > 0) {
                sb.Append(" CandRes[");
                for (int i = 0; i < sample.CandidateCount; i++) {
                    if (i > 0) sb.Append("; ");
                    CandidateLoadRecord r = GetCandidateFromSample(ref sample, i);
                    sb.Append(ShortResourceName(r.Path))
                      .Append("=").Append(r.Ms.ToString("F2")).Append("ms")
                      .Append("(cached=").Append(r.WasCached ? "Y" : "N")
                      .Append(",held=").Append(r.PreloadHeld ? "Y" : "N")
                      .Append(",ok=").Append(r.LoadSucceeded ? "Y" : "N")
                      .Append(",reuse=").Append(r.ValidReuseCacheMode ? "Y" : "N").Append(")");
                }
                sb.Append("]");
            }
            return sb.ToString();
        }

        public string BuildSessionSummaryLine() {
            DrainPendingCompletionsOnMainThread();
            StringBuilder sb = new StringBuilder(384);
            sb.Append("CombatTel[setups=").Append(_sessCombatSetups)
              .Append(",endStart=").Append(_sessCombatEndStarts)
              .Append(",endDone=").Append(_sessCombatEndsCompleted)
              .Append(",resets=").Append(_sessCombatResets)
              .Append(",staleEndIgn=").Append(_sessStaleAsyncEndsIgnored)
              .Append(",lastId=").Append(string.IsNullOrEmpty(_lastCombatId) ? "none" : _lastCombatId)
              .Append(",plays=").Append(_sessCardPlays)
              .Append(",draws=").Append(_sessCardDraws)
              .Append(",resCalls=").Append(_sessRawLoadCalls)
              .Append(",uncachedCombat=").Append(_sessRawLoadUncachedInCombat)
              .Append(",uncachedOther=").Append(_sessRawLoadUncachedNonCombat)
              .Append(",heldValid=").Append(_sessRawLoadHeldValidInCombat)
              .Append(",heldMismatch=").Append(_sessRawLoadHeldMismatchInCombat)
              .Append(",heldNonCombat=").Append(_sessRawLoadHeldNonCombat)
              .Append(",updPort=").Append((_sessUpdatePortraitTicks * _ticksToMs).ToString("F1")).Append("ms(x").Append(_sessUpdatePortraitCalls).Append(")")
              .Append(",getPort=").Append((_sessPortraitGetterTicks * _ticksToMs).ToString("F1")).Append("ms(x").Append(_sessPortraitGetterCalls).Append(")")
              .Append(",playFx=").Append((_sessPlayFxTopTicks * _ticksToMs).ToString("F1")).Append("ms(x").Append(_sessPlayFxTopCalls).Append(")");

            sb.Append(" UncachedCat[card=").Append(_uncachedCatCardPortrait)
              .Append(",tex=").Append(_uncachedCatOtherTex)
              .Append(",shader=").Append(_uncachedCatShaderOrMat)
              .Append(",audio=").Append(_uncachedCatAudio)
              .Append(",vfx=").Append(_uncachedCatVfxOrScene)
              .Append(",other=").Append(_uncachedCatOther)
              .Append(",ovf=").Append(_uncachedCombatPathOverflow).Append("]");

            if (_uncachedCombatPaths.Count > 0) {
                sb.Append(" UncachedList[");
                int idx = 0;
                foreach (KeyValuePair<string, int> kv in _uncachedCombatPaths) {
                    if (idx > 0) sb.Append(";");
                    sb.Append(ShortResourceName(kv.Key)).Append("x").Append(kv.Value);
                    idx++;
                }
                sb.Append("]");
            }

            RenderingPipelineSnapshot latest;
            if (_hasFirstPipeSnap && _renderingInfo.TryCapture(out latest)) {
                RenderingPipelineSnapshot totalDelta = latest.DeltaFrom(_firstPipeSnap);
                sb.Append(" PipeTotal[c=").Append(totalDelta.Canvas)
                  .Append(",m=").Append(totalDelta.Mesh)
                  .Append(",s=").Append(totalDelta.Surface)
                  .Append(",d=").Append(totalDelta.Draw)
                  .Append(",sp=").Append(totalDelta.Specialization).Append("]");
            }
            sb.Append("]");
            return sb.ToString();
        }

        private void ResetFrameAccumulators() {
            _frameCardPlayCount = 0;
            _frameCardDrawCount = 0;
            _frameFirstCardPlayId = null;
            _frameUpdatePortraitCount = 0;
            _frameUpdatePortraitTicks = 0L;
            _framePortraitGetterCount = 0;
            _framePortraitGetterTicks = 0L;
            _framePlayFxTopCount = 0;
            _framePlayFxTopTicks = 0L;
            _frameLastPlayFxPick = null;
            _frameCandCount = 0;
            _frameCands[0] = default(CandidateLoadRecord);
            _frameCands[1] = default(CandidateLoadRecord);
            _frameCands[2] = default(CandidateLoadRecord);
            _frameCands[3] = default(CandidateLoadRecord);
        }

        private static CandidateLoadRecord GetCandidateFromSample(ref CombatPerfFrameSample sample, int idx) {
            if (idx == 0) return sample.Cand0;
            if (idx == 1) return sample.Cand1;
            if (idx == 2) return sample.Cand2;
            return sample.Cand3;
        }

        private static string ShortResourceName(string path) {
            if (string.IsNullOrEmpty(path)) return "";
            int slash = path.LastIndexOf('/');
            return slash >= 0 && slash + 1 < path.Length ? path.Substring(slash + 1) : path;
        }
    }

    internal static class CombatPerfTelemetry {
        private static readonly CombatPerfTracker Tracker = new CombatPerfTracker(new GodotRenderingInfoProvider(), Diagnostics.TicksToMs);
        private static readonly object P2AsyncLock = new object();
        private static readonly Queue<PendingGeneratedCard> P2CompletedCardGenQueue = new Queue<PendingGeneratedCard>(16);
        private static int _p2PendingCompletedCount;

        internal static object P1AsyncLockForTest { get { return Tracker.AsyncLockForTest; } }
        internal static object P2AsyncLockForTest { get { return P2AsyncLock; } }

        private struct PendingGeneratedCard {
            public int GenToken;
            public CardModel Card;
            public bool Succeeded;
        }

        private static int _p2CombatGenToken;
        private static bool _p2CombatActive;
        private static long _p2AsyncGenDeferred;
        private static long _p2AsyncGenEnqueued;
        private static long _p2AsyncGenStaleSkipped;

        public static CombatWindowPhase CurrentPhase {
            get { return Tracker.CurrentPhase; }
        }

        public static int P2CombatGenToken {
            get { return _p2CombatGenToken; }
        }

        public static long P2AsyncGenDeferredCount {
            get { return _p2AsyncGenDeferred; }
        }

        public static long P2AsyncGenEnqueuedCount {
            get { return _p2AsyncGenEnqueued; }
        }

        public static long P2AsyncGenStaleSkippedCount {
            get { return _p2AsyncGenStaleSkipped; }
        }

        internal static void ResetP2ForTests() {
            lock (P2AsyncLock) {
                P2CompletedCardGenQueue.Clear();
                Volatile.Write(ref _p2PendingCompletedCount, 0);
            }
            _p2CombatGenToken = 0;
            _p2CombatActive = false;
            _p2AsyncGenDeferred = 0L;
            _p2AsyncGenEnqueued = 0L;
            _p2AsyncGenStaleSkipped = 0L;
        }

        public static void ScheduleMainThreadAsyncDrain() {
            if (!MainThreadFrameClock.IsAttached) return;
            try {
                Callable.From(new Action(DrainPendingAsyncCompletions)).CallDeferred();
            } catch {}
        }

        public static void DrainPendingAsyncCompletions() {
            if (CompatConfig.EnableCombatPerfTelemetry || Tracker.HasPendingCompletions) {
                Tracker.DrainPendingCompletionsOnMainThread();
            }
            if (Volatile.Read(ref _p2PendingCompletedCount) == 0) {
                return;
            }
            for (;;) {
                PendingGeneratedCard item;
                lock (P2AsyncLock) {
                    if (P2CompletedCardGenQueue.Count == 0) {
                        Volatile.Write(ref _p2PendingCompletedCount, 0);
                        break;
                    }
                    item = P2CompletedCardGenQueue.Dequeue();
                    Volatile.Write(ref _p2PendingCompletedCount, P2CompletedCardGenQueue.Count);
                }
                if (!item.Succeeded || !_p2CombatActive || item.GenToken != _p2CombatGenToken || !SharedVisualPreloadManager.IsActive) {
                    _p2AsyncGenStaleSkipped++;
                    continue;
                }
                if (item.Card != null) {
                    SharedVisualPreloadManager.OnCardGeneratedForCombat(item.Card);
                    _p2AsyncGenEnqueued++;
                }
            }
        }

        public static void OnMenuEntered() {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                Tracker.OnMenuEntered();
            }
        }

        public static int OnP1CombatSetupStart(string combatIdLabel) {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                return Tracker.OnCombatSetupStart(combatIdLabel);
            }
            return 0;
        }

        public static void OnP1CombatSetupEnd(int token) {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                Tracker.OnCombatSetupEnd(token);
            }
        }

        public static int OnP1CombatEndBegin() {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                return Tracker.BeginCombatEndTransition();
            }
            return 0;
        }

        public static void ObserveP1CombatEndTask(Task task, int token) {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                Tracker.ObserveEndCombatTask(task, token, ScheduleMainThreadAsyncDrain);
            }
        }

        public static void OnP1CombatReset() {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                Tracker.OnCombatReset();
            }
        }

        public static void OnP2CombatSetUp(CombatState state) {
            if (!SharedVisualPreloadManager.IsActive || state == null) return;
            _p2CombatGenToken++;
            _p2CombatActive = true;
            SharedVisualPreloadManager.OnCombatSetup(state);
        }

        public static void OnP2CombatEndTransitionBegin() {
            if (!_p2CombatActive) return;
            _p2CombatActive = false;
            _p2CombatGenToken++;
            if (SharedVisualPreloadManager.IsActive) {
                SharedVisualPreloadManager.OnCombatEnded();
            }
        }

        public static void OnP2CombatReset() {
            OnP2CombatEndTransitionBegin();
        }

        public static void OnP2CardGeneratedTask(CardModel card, Task task, Exception syncException) {
            if (!SharedVisualPreloadManager.IsActive || card == null || !_p2CombatActive) return;
            if (syncException != null) return;

            int capturedToken = _p2CombatGenToken;
            if (task == null || task.IsCompleted) {
                if (task == null || (!task.IsFaulted && !task.IsCanceled)) {
                    SharedVisualPreloadManager.OnCardGeneratedForCombat(card);
                    _p2AsyncGenEnqueued++;
                }
                return;
            }

            _p2AsyncGenDeferred++;
            task.ContinueWith(delegate(Task t) {
                lock (P2AsyncLock) {
                    if (P2CompletedCardGenQueue.Count < 64) {
                        P2CompletedCardGenQueue.Enqueue(new PendingGeneratedCard {
                            GenToken = capturedToken,
                            Card = card,
                            Succeeded = !t.IsFaulted && !t.IsCanceled
                        });
                        Volatile.Write(ref _p2PendingCompletedCount, P2CompletedCardGenQueue.Count);
                    }
                }
                ScheduleMainThreadAsyncDrain();
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        public static void RecordCardPlay() {
            RecordCardPlay(null);
        }

        public static void RecordCardPlay(string cardId) {
            if (CompatConfig.EnableCombatPerfTelemetry) Tracker.RecordCardPlay(cardId);
        }

        public static void RecordCardDraw() {
            if (CompatConfig.EnableCombatPerfTelemetry) Tracker.RecordCardDraw();
        }

        public static void RecordUpdatePortrait(long ticks) {
            if (CompatConfig.EnableCombatPerfTelemetry) Tracker.RecordUpdatePortrait(ticks);
        }

        public static void RecordPortraitGetter(long ticks) {
            if (CompatConfig.EnableCombatPerfTelemetry) Tracker.RecordPortraitGetter(ticks);
        }

        public static void RecordPlayFxTop(string pickLabel, long ticks) {
            if (CompatConfig.EnableCombatPerfTelemetry) Tracker.RecordPlayFxTop(pickLabel, ticks);
        }

        public static void RecordRawResLoad(string path, long ticks, bool wasCached, bool preloadHeld, bool loadSucceeded, bool validReuseCacheMode) {
            if (CompatConfig.EnableCombatPerfTelemetry) {
                Tracker.RecordRawResLoad(path, ticks, wasCached, preloadHeld, loadSucceeded, validReuseCacheMode);
            }
        }

        public static bool CaptureFrameSampleIfEnabled(out CombatPerfFrameSample sample) {
            if (!CompatConfig.EnableCombatPerfTelemetry) {
                sample = default(CombatPerfFrameSample);
                return false;
            }
            Tracker.CaptureFrameSample(out sample);
            return true;
        }

        public static string FormatHitchSuffix(ref CombatPerfFrameSample sample) {
            if (!CompatConfig.EnableCombatPerfTelemetry) return "";
            return Tracker.FormatHitchTelemetrySuffix(ref sample);
        }

        public static string CaptureHitchSuffixIfEnabled() {
            CombatPerfFrameSample sample;
            Tracker.CaptureFrameSample(out sample);
            if (!CompatConfig.EnableCombatPerfTelemetry) return "";
            return Tracker.FormatHitchTelemetrySuffix(ref sample);
        }

        public static void CaptureFrameAdvanceOnlyIfEnabled() {
            if (!CompatConfig.EnableCombatPerfTelemetry) return;
            CombatPerfFrameSample unused;
            Tracker.CaptureFrameSample(out unused);
        }

        public static string BuildSessionSummaryLineIfEnabled() {
            if (!CompatConfig.EnableCombatPerfTelemetry) return null;
            return Tracker.BuildSessionSummaryLine();
        }
    }

    internal static class SharedPreloadAndCombatHooks {
        private struct SetupScope {
            public int Token;
        }

        private struct EndScope {
            public bool IsOutermost;
            public int Token;
        }

        private static int _p1EndSyncDepth;
        private static int _p2EndSyncDepth;
        private static int _depthUpdatePortrait;
        private static int _depthPortraitGetter;
        private static int _depthPlayFxPlay;

        public static void TryInstall(PatchRegistry registry) {
            if (registry == null) return;
            if (CompatConfig.EnableSharedVisualPreload) {
                TryInstallP2LifecycleTransactional(registry);
            }
            if (CompatConfig.EnableCombatPerfTelemetry) {
                TryInstallP1CombatTelemetry(registry);
            }
        }

        // P2 lifecycle adapter: strictly transactional — any missing required lifecycle hook rolls back ALL P2 hooks and disables P2.
        public static bool TryInstallP2LifecycleTransactional(PatchRegistry registry) {
            if (registry == null) return false;
            const string adapterKey = "SharedPreloadLifecycle";
            if (registry.IsAdapterCompleted(adapterKey)) return true;

            bool ok = registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                string err;
                MethodInfo mSetUp = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(CombatManager),
                    "SetUpCombat",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(void),
                    new Type[] { typeof(CombatState) },
                    out err
                );
                if (mSetUp == null) {
                    registry.Record(adapterKey, "CombatManager.SetUpCombat(CombatState)", HookInstallStatus.Unsupported, err ?? "Not found");
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Missing SetUpCombat");
                    return AdapterInstallResult.Failed;
                }
                if (!registry.TryPatchExact(adapterKey, "CombatManager.SetUpCombat(CombatState)[P2]", mSetUp, false, typeof(void), new Type[] { typeof(CombatState) },
                    null, null, typeof(SharedPreloadAndCombatHooks).GetMethod("P2FinalizerCombatSetUp", BindingFlags.NonPublic | BindingFlags.Static), applied)) {
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Patch SetUpCombat failed");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mEnd0 = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(CombatManager),
                    "EndCombatInternal",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(Task),
                    Type.EmptyTypes,
                    out err
                );
                if (mEnd0 == null) {
                    registry.Record(adapterKey, "CombatManager.EndCombatInternal()", HookInstallStatus.Unsupported, err ?? "Not found");
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Missing EndCombatInternal()");
                    return AdapterInstallResult.Failed;
                }
                Type tTurnState = typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", false);
                MethodInfo mEnd1 = tTurnState != null
                    ? MethodLookup.ResolveNonGenericMethodExact(
                        typeof(CombatManager),
                        "EndCombatInternal",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                        false,
                        typeof(Task),
                        new Type[] { tTurnState },
                        out err
                    )
                    : null;
                if (mEnd1 == null) {
                    registry.Record(adapterKey, "CombatManager.EndCombatInternal(CombatTurnState)", HookInstallStatus.Unsupported, tTurnState == null ? "CombatTurnState type missing" : (err ?? "Not found"));
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Missing EndCombatInternal(CombatTurnState)");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo p2BeforeEnd = typeof(SharedPreloadAndCombatHooks).GetMethod("P2BeforeEndCombat", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo p2FinEnd = typeof(SharedPreloadAndCombatHooks).GetMethod("P2FinalizerEndCombat", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "CombatManager.EndCombatInternal()[P2]", mEnd0, false, typeof(Task), Type.EmptyTypes, p2BeforeEnd, null, p2FinEnd, applied) ||
                    !registry.TryPatchExact(adapterKey, "CombatManager.EndCombatInternal(CombatTurnState)[P2]", mEnd1, false, typeof(Task), new Type[] { tTurnState }, p2BeforeEnd, null, p2FinEnd, applied)) {
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Patch EndCombatInternal failed");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mAfterGen = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(Hook),
                    "AfterCardGeneratedForCombat",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                    true,
                    typeof(Task),
                    new Type[] { typeof(ICombatState), typeof(CardModel), typeof(Player) },
                    out err
                );
                if (mAfterGen == null) {
                    registry.Record(adapterKey, "Hook.AfterCardGeneratedForCombat", HookInstallStatus.Unsupported, err ?? "Not found");
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Missing AfterCardGeneratedForCombat");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo p2FinGen = typeof(SharedPreloadAndCombatHooks).GetMethod("P2FinalizerAfterCardGenerated", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "Hook.AfterCardGeneratedForCombat[P2]", mAfterGen, true, typeof(Task), new Type[] { typeof(ICombatState), typeof(CardModel), typeof(Player) },
                    null, null, p2FinGen, applied)) {
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Patch AfterCardGeneratedForCombat failed");
                    return AdapterInstallResult.Failed;
                }

                MethodInfo mReset = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(CombatManager),
                    "Reset",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false,
                    typeof(void),
                    new Type[] { typeof(bool) },
                    out err
                );
                if (mReset == null) {
                    registry.Record(adapterKey, "CombatManager.Reset(bool)", HookInstallStatus.Unsupported, err ?? "Not found");
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Missing Reset(bool)");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo p2BeforeReset = typeof(SharedPreloadAndCombatHooks).GetMethod("P2BeforeCombatReset", BindingFlags.NonPublic | BindingFlags.Static);
                if (!registry.TryPatchExact(adapterKey, "CombatManager.Reset(bool)[P2]", mReset, false, typeof(void), new Type[] { typeof(bool) },
                    p2BeforeReset, null, null, applied)) {
                    SharedVisualPreloadManager.MarkDisabledByLifecycleHookFailure("Patch Reset(bool) failed");
                    return AdapterInstallResult.Failed;
                }

                return AdapterInstallResult.Completed;
            });
            return ok;
        }

        // P1 telemetry adapter: completely independent from P2; may degrade gracefully if optional game UI signatures change.
        private static void TryInstallP1CombatTelemetry(PatchRegistry registry) {
            const string adapterKey = "SharedCombatTelemetry";
            if (registry.IsAdapterCompleted(adapterKey)) return;

            registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                int installed = 0;
                bool degraded = false;
                string err;

                MethodInfo mSetUp = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(CombatManager), "SetUpCombat",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(void), new Type[] { typeof(CombatState) }, out err
                );
                if (mSetUp != null && registry.TryPatchExact(adapterKey, "CombatManager.SetUpCombat(CombatState)[P1]", mSetUp, false, typeof(void), new Type[] { typeof(CombatState) },
                    typeof(SharedPreloadAndCombatHooks).GetMethod("P1BeforeCombatSetUp", BindingFlags.NonPublic | BindingFlags.Static),
                    null,
                    typeof(SharedPreloadAndCombatHooks).GetMethod("P1FinalizerCombatSetUp", BindingFlags.NonPublic | BindingFlags.Static), applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                MethodInfo mEnd0 = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(CombatManager), "EndCombatInternal",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(Task), Type.EmptyTypes, out err
                );
                Type tTurnState = typeof(CombatManager).Assembly.GetType("MegaCrit.Sts2.Core.Combat.CombatTurnState", false);
                MethodInfo mEnd1 = tTurnState != null
                    ? MethodLookup.ResolveNonGenericMethodExact(
                        typeof(CombatManager), "EndCombatInternal",
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                        false, typeof(Task), new Type[] { tTurnState }, out err
                    )
                    : null;
                MethodInfo p1BeforeEnd = typeof(SharedPreloadAndCombatHooks).GetMethod("P1BeforeEndCombat", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo p1FinEnd = typeof(SharedPreloadAndCombatHooks).GetMethod("P1FinalizerEndCombat", BindingFlags.NonPublic | BindingFlags.Static);
                if (mEnd0 != null && registry.TryPatchExact(adapterKey, "CombatManager.EndCombatInternal()[P1]", mEnd0, false, typeof(Task), Type.EmptyTypes, p1BeforeEnd, null, p1FinEnd, applied)) {
                    installed++;
                } else {
                    degraded = true;
                }
                if (mEnd1 != null && registry.TryPatchExact(adapterKey, "CombatManager.EndCombatInternal(CombatTurnState)[P1]", mEnd1, false, typeof(Task), new Type[] { tTurnState }, p1BeforeEnd, null, p1FinEnd, applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                MethodInfo mMenu = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(NMainMenu), "_Ready", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(void), Type.EmptyTypes, out err
                );
                if (mMenu != null && registry.TryPatchExact(adapterKey, "NMainMenu._Ready()", mMenu, false, typeof(void), Type.EmptyTypes, null, typeof(SharedPreloadAndCombatHooks).GetMethod("PostfixMenuReady", BindingFlags.NonPublic | BindingFlags.Static), null, applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                MethodInfo mResetP1 = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(CombatManager), "Reset", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(void), new Type[] { typeof(bool) }, out err
                );
                if (mResetP1 != null && registry.TryPatchExact(adapterKey, "CombatManager.Reset(bool)[P1]", mResetP1, false, typeof(void), new Type[] { typeof(bool) },
                    typeof(SharedPreloadAndCombatHooks).GetMethod("P1BeforeCombatReset", BindingFlags.NonPublic | BindingFlags.Static), null, null, applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                MethodInfo[] cardMethods = typeof(CardModel).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                MethodInfo mOnPlay = null;
                MethodInfo mInvokeDrawn = null;
                MethodInfo mGetPortrait = null;
                for (int i = 0; i < cardMethods.Length; i++) {
                    MethodInfo m = cardMethods[i];
                    if (m.IsGenericMethodDefinition) continue;
                    if (m.Name == "OnPlayWrapper") mOnPlay = m;
                    else if (m.Name == "InvokeDrawn" && m.GetParameters().Length == 0) mInvokeDrawn = m;
                    else if (m.Name == "get_Portrait" && m.GetParameters().Length == 0) mGetPortrait = m;
                }

                if (mOnPlay != null && registry.TryPatch(adapterKey, "CardModel.OnPlayWrapper", mOnPlay, typeof(SharedPreloadAndCombatHooks).GetMethod("BeforeCardPlay", BindingFlags.NonPublic | BindingFlags.Static), null, null, applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                if (mInvokeDrawn != null && registry.TryPatchExact(adapterKey, "CardModel.InvokeDrawn()", mInvokeDrawn, false, typeof(void), Type.EmptyTypes, typeof(SharedPreloadAndCombatHooks).GetMethod("BeforeCardDrawn", BindingFlags.NonPublic | BindingFlags.Static), null, null, applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                if (mGetPortrait != null && registry.TryPatch(adapterKey, "CardModel.get_Portrait()", mGetPortrait, typeof(SharedPreloadAndCombatHooks).GetMethod("BeforePortraitGetter", BindingFlags.NonPublic | BindingFlags.Static), null, typeof(SharedPreloadAndCombatHooks).GetMethod("FinalizerPortraitGetter", BindingFlags.NonPublic | BindingFlags.Static), applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                MethodInfo mUpdatePortrait = MethodLookup.ResolveNonGenericMethodExact(
                    typeof(NCard), "UpdatePortrait", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    false, typeof(void), Type.EmptyTypes, out err
                );
                if (mUpdatePortrait != null && registry.TryPatchExact(adapterKey, "NCard.UpdatePortrait()", mUpdatePortrait, false, typeof(void), Type.EmptyTypes, typeof(SharedPreloadAndCombatHooks).GetMethod("BeforeUpdatePortrait", BindingFlags.NonPublic | BindingFlags.Static), null, typeof(SharedPreloadAndCombatHooks).GetMethod("FinalizerUpdatePortrait", BindingFlags.NonPublic | BindingFlags.Static), applied)) {
                    installed++;
                } else {
                    degraded = true;
                }

                if (installed == 0) return AdapterInstallResult.Failed;
                return degraded ? AdapterInstallResult.Degraded : AdapterInstallResult.Completed;
            });
        }

        public static void TryInstallSpirePokerPlayFxTelemetry(Assembly spAsm, PatchRegistry registry) {
            if (!CompatConfig.EnableCombatPerfTelemetry || spAsm == null || registry == null) return;
            string adapterKey = PatchRegistry.BuildModuleKey("SpirePoker.PlayFxTel", spAsm);
            if (registry.IsAdapterCompleted(adapterKey)) return;

            registry.InstallAdapter(adapterKey, delegate(List<AppliedHarmonyPatch> applied) {
                Type pfType = spAsm.GetType("SpirePoker.Ui.PlayFx", false);
                if (pfType == null) {
                    registry.Record(adapterKey, "SpirePoker.Ui.PlayFx", HookInstallStatus.Unsupported, "Type missing");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo mPlay = null;
                MethodInfo[] ms = pfType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                for (int i = 0; i < ms.Length; i++) {
                    if (ms[i].Name == "Play" && !ms[i].IsGenericMethodDefinition && ms[i].GetParameters().Length == 5) {
                        mPlay = ms[i];
                        break;
                    }
                }
                if (mPlay == null) {
                    registry.Record(adapterKey, "SpirePoker.Ui.PlayFx.Play(5)", HookInstallStatus.Unsupported, "Method missing");
                    return AdapterInstallResult.Failed;
                }
                MethodInfo pre = typeof(SharedPreloadAndCombatHooks).GetMethod("BeforePlayFxPlay", BindingFlags.NonPublic | BindingFlags.Static);
                MethodInfo fin = typeof(SharedPreloadAndCombatHooks).GetMethod("FinalizerPlayFxPlay", BindingFlags.NonPublic | BindingFlags.Static);
                return registry.TryPatch(adapterKey, "PlayFx.Play(5)[CombatTel]", mPlay, pre, null, fin, applied)
                    ? AdapterInstallResult.Completed
                    : AdapterInstallResult.Failed;
            });
        }

        private static string TryReadCombatIdLabel(object combatManagerObj) {
            CombatManager cm = combatManagerObj as CombatManager;
            if (cm == null) return null;
            try {
                if (cm.CurrentCombatId.HasValue) {
                    return cm.CurrentCombatId.Value.ToString();
                }
            } catch {}
            return null;
        }

        // --- P2 lifecycle handlers ---
        private static Exception P2FinalizerCombatSetUp(CombatState __0, Exception __exception) {
            if (__exception == null && Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && __0 != null) {
                CombatPerfTelemetry.OnP2CombatSetUp(__0);
            }
            return __exception;
        }

        private static void P2BeforeEndCombat(out EndScope __state) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                bool outer = _p2EndSyncDepth == 0;
                _p2EndSyncDepth++;
                __state = new EndScope { IsOutermost = outer, Token = CombatPerfTelemetry.P2CombatGenToken };
                if (outer) {
                    CombatPerfTelemetry.OnP2CombatEndTransitionBegin();
                }
            } else {
                __state = default(EndScope);
            }
        }

        private static Exception P2FinalizerEndCombat(ref EndScope __state, Exception __exception) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && _p2EndSyncDepth > 0) {
                _p2EndSyncDepth--;
            }
            return __exception;
        }

        private static Exception P2FinalizerAfterCardGenerated(CardModel __1, Task __result, Exception __exception) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && __1 != null) {
                CombatPerfTelemetry.OnP2CardGeneratedTask(__1, __result, __exception);
            }
            return __exception;
        }

        private static void P2BeforeCombatReset() {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                CombatPerfTelemetry.OnP2CombatReset();
            }
        }

        // --- P1 telemetry handlers ---
        private static void P1BeforeCombatSetUp(object __instance, out SetupScope __state) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                __state = new SetupScope { Token = CombatPerfTelemetry.OnP1CombatSetupStart(TryReadCombatIdLabel(__instance)) };
            } else {
                __state = default(SetupScope);
            }
        }

        private static Exception P1FinalizerCombatSetUp(ref SetupScope __state, Exception __exception) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId && __state.Token > 0) {
                CombatPerfTelemetry.OnP1CombatSetupEnd(__state.Token);
            }
            return __exception;
        }

        private static void P1BeforeEndCombat(out EndScope __state) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                bool outer = _p1EndSyncDepth == 0;
                _p1EndSyncDepth++;
                int tok = outer ? CombatPerfTelemetry.OnP1CombatEndBegin() : 0;
                __state = new EndScope { IsOutermost = outer, Token = tok };
            } else {
                __state = default(EndScope);
            }
        }

        private static Exception P1FinalizerEndCombat(ref EndScope __state, Task __result, Exception __exception) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                if (_p1EndSyncDepth > 0) _p1EndSyncDepth--;
                if (__state.IsOutermost && __state.Token > 0) {
                    if (__exception != null) {
                        CombatPerfTelemetry.ObserveP1CombatEndTask(null, __state.Token);
                    } else {
                        CombatPerfTelemetry.ObserveP1CombatEndTask(__result, __state.Token);
                    }
                }
            }
            return __exception;
        }

        private static void PostfixMenuReady() {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                CombatPerfTelemetry.OnMenuEntered();
            }
        }

        private static void P1BeforeCombatReset() {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                CombatPerfTelemetry.OnP1CombatReset();
            }
        }

        private static void BeforeCardPlay(CardModel __instance) {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                string cardId = null;
                try {
                    if (__instance != null && __instance.Id != null) {
                        cardId = __instance.Id.Entry;
                    }
                } catch {}
                CombatPerfTelemetry.RecordCardPlay(cardId);
            }
        }

        private static void BeforeCardDrawn() {
            if (Thread.CurrentThread.ManagedThreadId == Diagnostics.MainThreadId) {
                CombatPerfTelemetry.RecordCardDraw();
            }
        }

        private static void BeforeUpdatePortrait(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref _depthUpdatePortrait, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerUpdatePortrait(ref CallScope __state, Exception __exception) {
            long dt, unused;
            if (DepthTracker.ExitInFinalizer(ref __state, ref _depthUpdatePortrait, false, out dt, out unused)) {
                CombatPerfTelemetry.RecordUpdatePortrait(dt);
            }
            return __exception;
        }

        private static void BeforePortraitGetter(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref _depthPortraitGetter, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerPortraitGetter(ref CallScope __state, Exception __exception) {
            long dt, unused;
            if (DepthTracker.ExitInFinalizer(ref __state, ref _depthPortraitGetter, false, out dt, out unused)) {
                CombatPerfTelemetry.RecordPortraitGetter(dt);
            }
            return __exception;
        }

        private static void BeforePlayFxPlay(out CallScope __state) {
            __state = DepthTracker.EnterMainThread(ref _depthPlayFxPlay, Diagnostics.MainThreadId, false);
        }

        private static Exception FinalizerPlayFxPlay(ref CallScope __state, object __0, Exception __exception) {
            long dt, unused;
            if (DepthTracker.ExitInFinalizer(ref __state, ref _depthPlayFxPlay, false, out dt, out unused)) {
                string pickLabel = null;
                if (__0 != null) {
                    try { pickLabel = __0.ToString(); } catch {}
                }
                CombatPerfTelemetry.RecordPlayFxTop(pickLabel, dt);
            }
            return __exception;
        }
    }
}
