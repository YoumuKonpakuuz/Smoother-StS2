using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.Cards;

namespace Sts2PerfCompatFix {
    // Only during the game's run-loading phase, before room input is enabled.
    // Keep extra references in our own container. Mods can continue to use
    // the very same resource after returning to the menu.
    internal static class RunAssets {
        private const string Key = "RunAssets";
        private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static Godot.Collections.Array _held, _shortHeld;
        private static int _generation;

        // Release only our references. In particular, never call Dispose on a
        // font or a scene the resource loader may also have handed to a mod.
        internal static void Release() {
            if (System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId) return;
            ++_generation;
            OwnerCache.Cancel();
            EndFirstCombat();
            CacheDiscovery.Flush(_learning && _played ? _history : null);
            ClosePlan();
            CombatTextureReuse.Release();
            var held = _held;
            _held = null;
            if (held == null) return;
            try {
                int count = held.Count;
                held.Dispose();
                Diagnostics.EnqueueNote("RunAssets released references=" + count);
            } catch (Exception e) { Diagnostics.EnqueueNote("RunAssets release skipped " + e.GetType().Name); }
        }

        internal static void Install(PatchRegistry registry) {
            if (!CompatConfig.EnableSharedVisualPreload || registry == null || registry.IsAdapterCompleted(Key)) return;
            Type[] args = { typeof(IEnumerable<CharacterModel>), typeof(bool) };
            string error;
            var method = MethodLookup.ResolveNonGenericMethodExact(typeof(PreloadManager), "GetRunAssetPaths",
                BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, true,
                typeof(IEnumerable<string>), args, out error);
            if (method == null) {
                registry.Record(Key,"PreloadManager.GetRunAssetPaths", HookInstallStatus.Unsupported, error);
                return;
            }
            var menu = MethodLookup.ResolveNonGenericMethodExact(typeof(PreloadManager), "LoadCommonAndMainMenuAssets",
                BindingFlags.Static | BindingFlags.Public | BindingFlags.DeclaredOnly, true,
                typeof(Task), Type.EmptyTypes, out error);
            if (menu == null) {
                registry.Record(Key,"PreloadManager.LoadCommonAndMainMenuAssets", HookInstallStatus.Unsupported, error);
                return;
            }
            var drop = typeof(RunAssets).GetMethod("Release", Members);
            var add = typeof(RunAssets).GetMethod("AfterPaths", Members);
            registry.InstallAdapter(Key, delegate(List<AppliedHarmonyPatch> applied) {
                if (!registry.TryPatchExact(Key, "PreloadManager.LoadCommonAndMainMenuAssets", menu, true,
                    typeof(Task), Type.EmptyTypes, drop, null, null, applied)) return AdapterInstallResult.Failed;
                return registry.TryPatchExact(Key, "PreloadManager.GetRunAssetPaths", method, true, typeof(IEnumerable<string>),
                    args, null, add, null, applied) ? AdapterInstallResult.Completed : AdapterInstallResult.Failed;
            });
        }

        private static ResourcePlan _plan;
        private static ResourceHistory _history;
        private static GlyphWarmup _glyphs;
        private static GlyphSample _observedGlyphs;
        private static bool _learning, _played;
        private static int _submitted;

        internal static bool Managed(string path) {
            return _plan != null && _plan.IsManaged(path);
        }

        internal static bool Reserved(string path) {
            return _plan != null && _plan.Reserved(path);
        }

        internal static void BeginCombat() {
            OwnerCache.BeginCombat();
            CacheDiscovery.Begin();
            if (!_learning) return;
            try { if(_glyphs!=null)_glyphs.Begin(); }
            catch(Exception) { _glyphs=null; }
            try { _history.BeginCombat(); _played=true; }
            catch (Exception) { _learning=false; }
        }

        internal static void EndGlyphSurvey() {
            var watch=_glyphs;
            _glyphs=null;
            if(watch==null || !_played || !_learning)return;
            try { _observedGlyphs=watch.Finish(); }
            catch(Exception) { _observedGlyphs=null; }
        }

        internal static bool WantsConsumption { get { return _learning && _played && _history.Pending!=0; } }
        internal static void ReturnedTexture(string path) {
            if (WantsConsumption) _history.ReturnedAsset(path);
        }

        internal static void ObserveTexture(string path, int width, int height, int us) {
            if (!_learning || !_played || us<0 || width<1 || height<1 || width>2048 || height>2048) return;
            int charge=(width*height*6+1023)/1024;
            if (charge>4096) return;
            try { _history.Miss(path,charge,us); }
            catch (Exception) { _learning=false; }
        }

        private static void ClosePlan() {
            _plan=null;
            if (_history!=null) _history.ForgetPlan();
            try {
                if (_learning && _played) {
                    if(_observedGlyphs!=null)_history.RememberGlyphs(_observedGlyphs);
                    bool saved=_history.Changed && ModFiles.Current!=null &&
                        ModFiles.Current.Write(ModFiles.Resources,_history.Save());
                    Diagnostics.EnqueueNote("ResourceHints learned samples="+_history.Samples+" submitted="+_submitted+
                        " changed="+_history.Changed+" saved="+saved+" deferred="+_history.Deferred+
                        " returned="+_history.Returned+" missedAfterSubmit="+_history.MissedAfterSubmit+
                        " unobserved="+Math.Max(0,_submitted-_history.Returned-_history.MissedAfterSubmit));
                }
            } catch (Exception ex) { Diagnostics.EnqueueNote("ResourceHints save skipped "+ex.GetType().Name); }
            finally { _learning=_played=false; _submitted=0; _glyphs=null; _observedGlyphs=null; }
        }

        internal static bool Eligible(bool multiplayer, bool enabled, int partySize) {
            return !multiplayer && enabled && partySize==1;
        }

        [HarmonyPriority(Priority.Last)]
        private static void AfterPaths(IEnumerable<CharacterModel> __0, bool __1, ref IEnumerable<string> __result, bool __runOriginal) {
            if (System.Environment.CurrentManagedThreadId != Diagnostics.MainThreadId || OwnerCache.Calling) return;
            Release();
            var party = __0 as IList<CharacterModel>;
            if (!__runOriginal || __result == null || party == null || !Eligible(__1,PreloadManager.Enabled &&
                CompatConfig.EnableSharedVisualPreload,party.Count) || party[0] == null) return;
            var hero=party[0];
            int generation=_generation;
            __result=AppendOnce(__result,delegate(HashSet<string> planned) {
                if (generation!=_generation || System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId)
                    return null;
                try { return Prepare(hero,planned); }
                catch (Exception ex) {
                    Diagnostics.EnqueueNote("RunAssets skipped "+ex.GetType().Name);
                    Release();
                    return null;
                }
            });
        }

        // Consume the lazy game/mod sequence exactly as the caller does. Do not
        // enumerate it once to probe for duplicates and then a second time for real.
        internal static IEnumerable<string> AppendOnce(IEnumerable<string> original,
                                                       Func<HashSet<string>,List<string>> prepare) {
            var additions=new LazyAdditions { Prepare=prepare };
            return additions.Enumerate(original);
        }

        private sealed class LazyAdditions {
            internal Func<HashSet<string>,List<string>> Prepare;
            private List<string> _result;
            internal IEnumerable<string> Enumerate(IEnumerable<string> original) {
                var planned=new HashSet<string>(StringComparer.Ordinal);
                foreach (string path in original) {
                    planned.Add(path);
                    yield return path;
                }
                var prepare=Prepare;
                if (prepare!=null) {
                    Prepare=null;
                    _result=prepare(planned);
                }
                var extra=_result;
                if (extra!=null) foreach (string path in extra)
                    if (planned.Add(path)) yield return path;
            }
        }

        // Never join, drain or steal a threaded request initiated by another
        // loader. Missing and failed optional work remains the original owner's.
        internal static bool Busy(string path) {
            return SharedVisualPreloadManager.IsScheduled(path) ||
                ResourceLoader.LoadThreadedGetStatus(path)!=ResourceLoader.ThreadLoadStatus.InvalidResource;
        }

        internal static void EndFirstCombat() {
            if (System.Environment.CurrentManagedThreadId!=Diagnostics.MainThreadId || _shortHeld==null) return;
            var refs=_shortHeld;
            _shortHeld=null;
            if (_plan!=null) _plan.EndFirstCombat();
            try {
                int count=refs.Count;
                refs.Dispose();
                Diagnostics.EnqueueNote("TextureSheet released="+count);
            } catch (Exception e) { Diagnostics.EnqueueNote("TextureSheet release skipped "+e.GetType().Name); }
        }

        private static List<string> Prepare(CharacterModel hero, HashSet<string> planned) {
            long totalStart=System.Diagnostics.Stopwatch.GetTimestamp(), start=totalStart;
            Func<bool> expired=delegate { return System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds>=2000; };
            var plan=_plan=new ResourcePlan();
            var assembly=hero.GetType().Assembly;
            bool external=assembly!=typeof(CharacterModel).Assembly;
            try {
                ResourceHints.Collect(plan,assembly,hero.Id.Entry,delegate {
                    return System.Diagnostics.Stopwatch.GetElapsedTime(start).TotalMilliseconds>=100;
                });
            } catch (Exception e) { Diagnostics.EnqueueNote("ResourceHints skip "+e.GetType().Name); }

            var paths=new HashSet<string>(StringComparer.Ordinal);
            try {
                if (external && System.Environment.GetEnvironmentVariable("STS2_RUN_FONTS")!="0") AddFonts(assembly,paths);
            } catch (Exception e) { Diagnostics.EnqueueNote("RunFonts skip "+e.GetType().Name); }
            int fonts=paths.Count;
            foreach (string path in paths) plan.Add(path,ResourceSource.Font,100,1,false);
            paths.Clear();
            try {
                if (external && !plan.ReplacesStages && !expired() &&
                    System.Environment.GetEnvironmentVariable("STS2_RUN_STAGES")!="0")
                    LegacyStageHints.Collect(hero,paths,plan,expired);
            } catch (Exception e) { Diagnostics.EnqueueNote("RunStages skip "+e.GetType().Name); }
            foreach (string path in paths) plan.Add(path,ResourceSource.LegacyStage,40,1,false);
            try {
                if (_history==null) _history=ResourceHistory.Read(ModFiles.Current==null ? null :
                    ModFiles.Current.Read(ModFiles.Resources,ResourceHistory.MaxBytes));
                _history.Start(ResourceHistory.Fingerprint(hero), plan, delegate(string path) {
                    return ResourceLoader.Exists(path,"Texture2D");
                },expired,planned);
                _learning=true;
            } catch (Exception ex) { Diagnostics.EnqueueNote("ResourceHistory skipped "+ex.GetType().Name); }

            // Resolve loose hints after all existing providers. Their own
            // discovery and loading allowances cannot consume the old budget.
            long sheetStart=System.Diagnostics.Stopwatch.GetTimestamp();
            try {
                TextureSheet.Collect(plan,assembly,hero.Id.Entry,delegate {
                    return System.Diagnostics.Stopwatch.GetElapsedTime(sheetStart).TotalMilliseconds>=60;
                });
            } catch (Exception ex) { Diagnostics.EnqueueNote("TextureSheet skipped "+ex.GetType().Name); }
            SheetStatus late=null;
            try {
                if (_learning && !expired())
                    late=CacheDiscovery.Offer(_history,assembly,plan,planned,expired);
            } catch(Exception ex) { Diagnostics.EnqueueNote("FirstUse trial skipped "+ex.GetType().Name); }
            long scanTicks=System.Diagnostics.Stopwatch.GetTimestamp()-sheetStart;
            start+=scanTicks;

            int ready=0,declared=0;
            double extraMs=0,sheetMs=0;
            var extra=new List<string>();
            var selected=plan.Select(planned);
            foreach (ResourceHint item in selected) {
                if (expired()) { item.Result=PrepareResult.Budget;continue; }
                bool sheet=item.Source==ResourceSource.Sheet;
                bool authored=item.Source==ResourceSource.Declared;
                if ((sheet && sheetMs>=16) || (authored && !item.Observed && extraMs>=80)) {
                    item.Result=PrepareResult.Budget;
                    continue;
                }
                long before=System.Diagnostics.Stopwatch.GetTimestamp();
                try {
                    // The built-in loader, active card-art queues and foreign
                    // loads retain full control of their own requests.
                    if (Busy(item.Path)) { plan.Busy++; item.Result=PrepareResult.Busy;continue; }
                    if (item.Observed) {
                        // A currently resident texture may otherwise be dropped
                        // when the game unloads everything outside the run set.
                        extra.Add(item.Path);
                        plan.Claim(item.Path);
                        item.Result=PrepareResult.Submitted;
                        continue;
                    }
                    if (PreloadManager.Cache.ContainsKey(item.Path)) { plan.Cached++; item.Result=PrepareResult.Cached;continue; }
                    Resource resource=null;
                    if (ResourceLoader.HasCached(item.Path)) {
                        plan.Cached++;
                        if (sheet) { item.Result=PrepareResult.Cached;continue; }
                        // Preserve retention promised by legacy/advanced hints
                        // without a second load or disposal of another wrapper.
                        resource=ResourceLoader.GetCachedRef(item.Path);
                    } else {
                        resource=ResourceLoader.Load<Resource>(item.Path);
                    }
                    if (resource==null || !GodotObject.IsInstanceValid(resource)) {
                        item.Result=PrepareResult.Failed;
                        continue;
                    }
                    if (sheet) {
                        var texture=resource as CompressedTexture2D;
                        int actual=texture==null ? 0 : TextureIndex.Estimate(texture.GetWidth(),texture.GetHeight());
                        if (actual==0 || actual>item.KiB || resource.ResourceLocalToScene || resource.ResourcePath!=item.Path) {
                            item.Result=PrepareResult.Failed;
                            continue;
                        }
                        if (_shortHeld==null) _shortHeld=new Godot.Collections.Array();
                        using (var value=Variant.From(resource)) _shortHeld.Add(value);
                        plan.ClaimShort(item.Path);
                        if (late!=null && item.Sheet==late)_history.HeldSmall(item.Path);
                    } else {
                        if (_held==null) _held=new Godot.Collections.Array();
                        using (var value=Variant.From(resource)) _held.Add(value);
                        plan.Claim(item.Path);
                    }
                    item.Result=PrepareResult.Held;
                    if (authored) declared++;
                    ready++;
                } catch (Exception e) {
                    item.Result=PrepareResult.Failed;
                    Diagnostics.EnqueueNote("RunAssets skip "+e.GetType().Name);
                }
                finally {
                    if (authored && !item.Observed) extraMs+=System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                    if (sheet) sheetMs+=System.Diagnostics.Stopwatch.GetElapsedTime(before).TotalMilliseconds;
                }
            }
            plan.FinishSheets(planned);
            try { if (!expired()) OwnerCache.Plan(assembly,hero.Id.Entry,selected); }
            catch (Exception ex) { Diagnostics.EnqueueNote("OwnerCache skipped "+ex.GetType().Name); }
            try {
                if (_learning && !expired()) {
                    var checks=CacheDiscovery.SelectChecks(_history,plan,planned,selected);
                    CacheDiscovery.Start(assembly,hero.Id.Entry,checks);
                }
                if (late!=null) GD.Print("[Sts2PerfCompatFix] Auto"+late.Describe(hero.Id.Entry));
            } catch (Exception ex) { Diagnostics.EnqueueNote("FirstUse index skipped "+ex.GetType().Name); }
            try {
                if(_learning && !expired())_glyphs=GlyphWarmup.Prepare(_history.Glyphs,expired);
            } catch(Exception ex) { Diagnostics.EnqueueNote("GlyphSample skipped "+ex.GetType().Name); }
            _submitted=extra.Count;
            string counters=" joined="+plan.Joined+" busy="+plan.Busy+" cached="+plan.Cached;
            foreach (var report in plan.Sheets) {
                try { GD.Print("[Sts2PerfCompatFix] "+report.Describe(hero.Id.Entry)); }
                catch (Exception) { }
            }
            Diagnostics.EnqueueNote("RunAssets hero="+hero.Id.Entry+" fonts="+fonts+" scenes="+paths.Count+
                " ready="+ready+" ms="+(int)System.Diagnostics.Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds+
                " sheetScanUs="+(long)(scanTicks*1000000d/System.Diagnostics.Stopwatch.Frequency)+
                " sheetLoadUs="+(long)(sheetMs*1000)+
                " declared="+declared+" learned="+_submitted+" rejected="+plan.Rejected+" handlesStages="+plan.ReplacesStages+counters);
            return extra;
        }

        internal static bool IsPath(string value, string root) {
            if (value == null || value.Length>256) return false;
            for (int i=6; i<value.Length; i++)
                if (char.IsControl(value[i]) || value[i]=='?' || value[i]=='#') return false;
            return root != null && root.StartsWith("res://",StringComparison.Ordinal)
                && root.EndsWith("/",StringComparison.Ordinal) && value.Length > root.Length && !value.EndsWith("/",StringComparison.Ordinal)
                && value.StartsWith(root, StringComparison.Ordinal) && value.IndexOf('\0') < 0 &&
                !value.Contains("..") && !value.Contains('\\') && value.IndexOf(':',6) < 0 &&
                !value.Contains("/./") && value[6] != '/' && value.IndexOf("//",6,StringComparison.Ordinal) < 0;
        }

        // Inspect only postfixes from the selected character's own mod, at
        // the card refresh boundary. Do not call the postfix, a card or a getter.
        private static void AddFonts(Assembly owner, HashSet<string> paths) {
            foreach (var target in typeof(NCard).GetMethods(Members | BindingFlags.DeclaredOnly)) {
                if (target.Name != "UpdateVisuals") continue;
                var info = Harmony.GetPatchInfo(target);
                if (info == null) continue;
                foreach (var patch in info.Postfixes) {
                    MethodInfo method = patch.PatchMethod;
                    if (method == null || method.Module.Assembly != owner) continue;
                    var code = PatchProcessor.GetOriginalInstructions(method);
                    for (int i = 3; i < code.Count; ++i) {
                        var call = code[i].operand as MethodInfo;
                        int end = code[i-1].opcode == OpCodes.Conv_I8 ? i-1 : i;
                        if (end < 3) continue;
                        var path = code[end-3].operand as string;
                        if (code[i].opcode != OpCodes.Call || call == null ||
                            call.DeclaringType != typeof(ResourceLoader) || call.Name != "Load" ||
                            !typeof(Font).IsAssignableFrom(call.ReturnType) ||
                            code[end-1].opcode != OpCodes.Ldc_I4_1 || code[end-2].opcode != OpCodes.Ldnull ||
                            code[end-3].opcode != OpCodes.Ldstr || path == null) continue;
                        if (paths.Count < 4 && IsPath(path, "res://") &&
                            (path.EndsWith(".tres",StringComparison.Ordinal) || path.EndsWith(".ttf",StringComparison.Ordinal) ||
                             path.EndsWith(".otf",StringComparison.Ordinal)) &&
                            ResourceLoader.Exists(path)) paths.Add(path);
                    }
                }
            }
        }
    }
}
