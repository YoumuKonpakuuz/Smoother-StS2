using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    internal enum ResourceSource { Sheet, Learned, Declared, Font, LegacyStage }

    // A submitted path is not proof of a hit. Keep the outcome local to the
    // run, so every claimant sees the same result even if selection rejects it.
    internal enum PrepareResult { Pending, Budget, Submitted, Held, Cached, Busy, Failed }

    internal sealed class ResourceHint {
        internal PrepareResult Result;
        internal string Path;
        internal int Priority, KiB;
        internal ResourceSource Source;
        internal SheetStatus Sheet;
        // A declared texture can also have a measured AssetCache miss. In that
        // case keep the author's priority, but use the game's own load queue.
        internal bool Observed;
    }

    // A per-run plan. No references to mod instances, delegates or Godot objects.
    // First-party cache misses and opt-in requests compete for the same slots.
    internal sealed class ResourcePlan {
        internal const int MaxPaths = 96, MaxNew = 24, MaxLearned = 8, BudgetKiB = 24576;
        private const int MaxCandidates = 256;
        private readonly Dictionary<string,ResourceHint> _candidates =
            new Dictionary<string,ResourceHint>(StringComparer.Ordinal);
        private readonly HashSet<string> _managed = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _claimed = new HashSet<string>(StringComparer.Ordinal);
        private struct SheetOffer {
            internal ResourceHint Hint;
            internal SheetStatus Owner;
        }
        private readonly List<SheetOffer> _receipts = new List<SheetOffer>();
        private readonly List<ResourceHint> _sheet = new List<ResourceHint>();
        private readonly HashSet<string> _short = new HashSet<string>(StringComparer.Ordinal);
        internal readonly List<SheetStatus> Sheets=new List<SheetStatus>();
        private HashSet<string> _joined;
        internal int Joined { get { return _joined==null ? 0 : _joined.Count; } }
        internal int Busy, Cached;
        private void Join(string path) {
            if (_joined==null) _joined=new HashSet<string>(StringComparer.Ordinal);
            _joined.Add(path);
        }
        internal void Claim(string path) { _claimed.Add(path); }
        internal void ClaimShort(string path) {
            _short.Add(path);
            Claim(path);
        }
        internal void EndFirstCombat() {
            foreach (string path in _short) _claimed.Remove(path);
            _short.Clear();
        }
        internal bool HasPriorRequest(string path) {
            return Reserved(path) || _candidates.ContainsKey(path) || _sheet.Exists(x=>x.Path==path);
        }
        internal void OfferSheet(string path,int size,SheetStatus report) {
            if (!TextureSheet.Allowed(path) || size<1 || size>4096) { report.Invalid++;return; }
            report.Valid++;
            if (IsManaged(path)) { report.Managed++;return; }
            ResourceHint hint;
            if (!_candidates.TryGetValue(path,out hint)) {
                hint=_sheet.Find(x=>x.Path==path);
                if (hint==null) {
                    hint=new ResourceHint {Path=path,KiB=size,Source=ResourceSource.Sheet,Sheet=report};
                    // Keep a receipt even at the admission cap. The game may
                    // already own the path, which is different from a rejection.
                    if (_sheet.Count<32) _sheet.Add(hint);
                } else hint.KiB=Math.Max(size,hint.KiB);
            }
            _receipts.Add(new SheetOffer {Hint=hint,Owner=report});
        }

        // Resolve aliases only after selection AND execution. A shadowed hint
        // must not resubmit a busy or rejected request under a different quota.
        internal void FinishSheets(HashSet<string> planned) {
            foreach (SheetOffer offer in _receipts) {
                SheetStatus report=offer.Owner;
                string path=offer.Hint.Path;
                if (IsManaged(path)) { report.Managed++;continue; }
                if (planned!=null && planned.Contains(path)) { report.Joined++;Join(path);continue; }
                ResourceHint hint;
                if (!_candidates.TryGetValue(path,out hint)) hint=offer.Hint;
                switch (hint.Result) {
                    case PrepareResult.Held:
                        if (hint.Sheet==report) report.Held++;
                        else { report.Joined++; Join(path); }
                        break;
                    case PrepareResult.Submitted: report.Joined++; Join(path);break;
                    case PrepareResult.Cached: report.Cached++;break;
                    case PrepareResult.Busy: report.Busy++;break;
                    case PrepareResult.Failed: report.Failed++;break;
                    // No work ran. SheetStatus.Budget accounts for the remainder.
                }
            }
            _receipts.Clear();
        }

        internal PrepareResult TrialResult(string path) {
            ResourceHint item;
            return _candidates.TryGetValue(path,out item) && item.Observed
                ? item.Result : PrepareResult.Pending;
        }
        internal bool Reserved(string path) { return IsManaged(path) || _claimed.Contains(path); }
        internal bool ReplacesStages;
        internal int Rejected;
        internal int Count { get { return _candidates.Count; } }
        internal bool IsManaged(string path) { return path != null && _managed.Contains(path); }

        internal static bool Texture(string path) {
            return path != null && (path.EndsWith(".png", StringComparison.Ordinal) ||
                path.EndsWith(".webp", StringComparison.Ordinal) || path.EndsWith(".ctex", StringComparison.Ordinal) ||
                path.EndsWith(".jpg", StringComparison.Ordinal) || path.EndsWith(".jpeg", StringComparison.Ordinal) || path.EndsWith(".exr", StringComparison.Ordinal));
        }
        internal static bool Allowed(string path) {
            return Texture(path) || (path != null && (path.EndsWith(".tscn",StringComparison.Ordinal) ||
                path.EndsWith(".tres",StringComparison.Ordinal) || path.EndsWith(".res",StringComparison.Ordinal) ||
                path.EndsWith(".ttf",StringComparison.Ordinal) || path.EndsWith(".otf",StringComparison.Ordinal)));
        }

        internal bool Add(string path, ResourceSource source, int priority, int kiB, bool managed) {
            if (!RunAssets.IsPath(path,"res://") || !Allowed(path) || priority < 0 || priority > 100 ||
                kiB <= 0 || kiB > BudgetKiB || (source == ResourceSource.Learned && !Texture(path))) return false;
            if (_managed.Contains(path)) return true;
            ResourceHint old;
            bool found = _candidates.TryGetValue(path,out old);
            if (!found && _candidates.Count + _managed.Count >= MaxCandidates) return false;
            if (managed) {
                _managed.Add(path);
                _candidates.Remove(path);
                return true;
            }
            // An explicit request overrides speculation, never the reverse.
            if (found && source == ResourceSource.Learned && old.Source == ResourceSource.Declared) {
                old.Observed = true;
                old.KiB = Math.Max(old.KiB,kiB);
                return true;
            }
            if (found && (old.Source == ResourceSource.Declared && source != ResourceSource.Declared ||
                          old.Source != ResourceSource.Learned && source == ResourceSource.Learned)) return true;
            if (found && old.Source == source) {
                old.Priority = Math.Max(priority,old.Priority);
                old.KiB = Math.Max(old.KiB,kiB);
                return true;
            }
            bool observed = source==ResourceSource.Learned ||
                (found && source==ResourceSource.Declared && old.Observed);
            if (found && observed) kiB=Math.Max(old.KiB,kiB);
            _candidates[path] = new ResourceHint {Path=path,Source=source,Priority=priority,KiB=kiB,Observed=observed};
            return true;
        }

        // Additional consumers share what the existing run plan leaves unused.
        internal static void Remaining(List<ResourceHint> selected,out int slots,out int kib) {
            slots=Math.Min(ResourcePlan.MaxPaths-selected.Count,ResourcePlan.MaxNew);
            kib=ResourcePlan.BudgetKiB;
            int used=0;
            foreach (var hint in selected) {
                if (hint.Source!=ResourceSource.Declared && hint.Source!=ResourceSource.Learned &&
                    hint.Source!=ResourceSource.Sheet) continue;
                ++used;kib-=hint.KiB;
            }
            slots=Math.Min(slots,ResourcePlan.MaxNew-used);
        }

        internal List<ResourceHint> Select() { return Select(null); }
        internal List<ResourceHint> Select(HashSet<string> planned) {
            if (_joined!=null) _joined.Clear();
            var sorted = new List<ResourceHint>(_candidates.Values);
            sorted.Sort(delegate(ResourceHint a,ResourceHint b) {
                int rank = b.Priority.CompareTo(a.Priority);
                if (rank == 0) rank = b.Source.CompareTo(a.Source);
                return rank != 0 ? rank : StringComparer.Ordinal.Compare(a.Path,b.Path);
            });
            int learned = 0, learnedKiB = 0, extra = 0, totalKiB = 0;
            var result = new List<ResourceHint>();
            foreach (ResourceHint item in sorted) {
                item.Result=PrepareResult.Pending;
                if (planned!=null && planned.Contains(item.Path)) { Join(item.Path);continue; }
                // Evidence selects the load route. Only pure speculation
                // spends the smaller learning allowance.
                item.Result=PrepareResult.Budget;
                if (result.Count>=MaxPaths) continue;
                bool auto = item.Source==ResourceSource.Learned;
                if (auto || item.Source == ResourceSource.Declared) {
                    if (extra >= MaxNew || totalKiB + item.KiB > BudgetKiB) continue;
                    if (auto) {
                        if (learned >= MaxLearned || learnedKiB + item.KiB > 8192) continue;
                        learned++;
                        learnedKiB += item.KiB;
                    }
                    extra++;
                    totalKiB += item.KiB;
                }
                item.Result=PrepareResult.Pending;
                result.Add(item);
            }
            // Additive only. A simple text file can never displace a prior
            // declaration, learned miss, font or legacy stage.
            int sheetCount=0, sheetKiB=0;
            foreach (var item in _sheet) {
                if (_managed.Contains(item.Path) || _candidates.ContainsKey(item.Path)) continue;
                if (planned!=null && planned.Contains(item.Path)) { Join(item.Path);continue; }
                if (result.Count>=MaxPaths || extra>=MaxNew || sheetCount>=TextureSheet.MaxPaths) continue;
                if (totalKiB+item.KiB>BudgetKiB || sheetKiB+item.KiB>8192) continue;
                totalKiB+=item.KiB;
                sheetKiB+=item.KiB;
                extra++;
                sheetCount++;
                result.Add(item);
            }
            return result;
        }
    }

    internal static class ResourceHints {
        internal const string AttributeKey = "Smoother.Resources.v1";
        internal const int MaxBytes = 32768, MaxEntries = 64;
        private const int MaxSources = 128;
        internal static string Root(string id) {
            if (string.IsNullOrEmpty(id) || id.Length > 96 || id[0] == '.' || id.Contains("..")) return null;
            foreach (char c in id)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '-' || c == '.')) return null;
            return "res://" + id + "/";
        }

        internal static void Collect(ResourcePlan plan, Assembly heroAssembly, string hero, Func<bool> expired) {
            int sources = 0;
            // Do not starve the selected hero in a long load order.
            for (int pass=0;pass<2;pass++)
            foreach (var mod in ModManager.Mods) {
                if (mod == null || mod.state != ModLoadState.Loaded || mod.manifest == null) continue;
                bool own = mod.assemblies != null && mod.assemblies.Contains(heroAssembly);
                if (own != (pass==0)) continue;
                if (++sources > MaxSources || expired()) return;
                string root = Root(mod.manifest.id);
                if (root == null) continue;
                // The common one-line declaration is read only on the selected
                // character's assembly. Static metadata cannot call a mod entry point.
                if (own) {
                    try {
                        ReadAttributes(plan,root,heroAssembly.GetCustomAttributes<AssemblyMetadataAttribute>(),
                            Exists,expired);
                    } catch (Exception) { plan.Rejected++; }
                }
                try {
                    string path = root + "smoother.json";
                    if (!Godot.FileAccess.FileExists(path)) continue;
                    using (var stream = Godot.FileAccess.Open(path,Godot.FileAccess.ModeFlags.Read)) {
                        ulong length = stream == null ? 0 : stream.GetLength();
                        if (length == 0 || length > MaxBytes) { plan.Rejected++; continue; }
                        byte[] bytes = stream.GetBuffer((long)length);
                        Parse(plan,root,hero,own,bytes,Exists,expired);
                    }
                } catch (Exception) { plan.Rejected++; }
            }
        }

        internal static void ReadAttributes(ResourcePlan plan,string root,IEnumerable<AssemblyMetadataAttribute> attributes,
                                            Func<string,bool> exists,Func<bool> expired) {
            int n=0;
            foreach (var attr in attributes) {
                if (attr.Key!=AttributeKey) continue;
                if (++n>MaxEntries || expired()) break;
                if (!Declare(plan,root,attr.Value,50,0,false,exists)) plan.Rejected++;
            }
        }

        private static bool Exists(string path) { return ResourceLoader.Exists(path); }

        private static bool Declare(ResourcePlan plan,string root,string path,int priority,int kiB,
                                    bool managed,Func<string,bool> exists) {
            if (!RunAssets.IsPath(path,root) || !ResourcePlan.Allowed(path) ||
                priority < 0 || priority > 100 || kiB < 0 || kiB > ResourcePlan.BudgetKiB) return false;
            if (!managed && !exists(path)) return false;
            int minimum = ResourcePlan.Texture(path) ? 512 : 2048;
            return plan.Add(path,ResourceSource.Declared,priority,Math.Max(minimum,kiB),managed);
        }

        // Bounded, declarative JSON. A malformed optional entry cannot disable
        // the legacy provider or interrupt discovery of other loaded mods.
        internal static void Parse(ResourcePlan plan,string root,string hero,bool own,byte[] bytes,
                                   Func<string,bool> exists,Func<bool> expired) {
            if (bytes == null || bytes.Length > MaxBytes) { plan.Rejected++; return; }
            try {
                int offset = bytes.Length >= 3 && bytes[0] == 239 && bytes[1] == 187 && bytes[2] == 191 ? 3 : 0;
                using (var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(bytes,offset,bytes.Length-offset),
                                                     new JsonDocumentOptions {MaxDepth=6})) {
                    var obj = doc.RootElement;
                    JsonElement entries, field;
                    if (obj.ValueKind != JsonValueKind.Object ||
                        !obj.TryGetProperty("version",out field) || field.GetInt32()!=1 ||
                        !obj.TryGetProperty("resources",out entries) || entries.ValueKind!=JsonValueKind.Array ||
                        entries.GetArrayLength()>MaxEntries) { plan.Rejected++;return; }
                    bool replace = own && obj.TryGetProperty("handlesStages",out field) && field.ValueKind==JsonValueKind.True;
                    int before = plan.Rejected;
                    bool stage=false;
                    foreach (var e in entries.EnumerateArray()) {
                        if (expired()) { plan.Rejected++;break; }
                        try {
                            string path;
                            int priority=50, size=0;
                            bool matches=own, managed=false;
                            if (e.ValueKind==JsonValueKind.String) path=e.GetString();
                            else {
                                path=e.GetProperty("path").GetString();
                                if (e.TryGetProperty("characters",out field)) {
                                    matches=false;
                                    if (field.GetArrayLength()>32) { plan.Rejected++;continue; }
                                    foreach (var c in field.EnumerateArray())
                                        if (string.Equals(c.GetString(),hero,StringComparison.Ordinal)) matches=true;
                                }
                                if (e.TryGetProperty("priority",out field)) priority=field.GetInt32();
                                if (e.TryGetProperty("kiB",out field)) size=field.GetInt32();
                                if (e.TryGetProperty("managed",out field)) managed=field.GetBoolean();
                            }
                            if (!matches) continue;
                            if (!Declare(plan,root,path,priority,size,managed,exists)) { plan.Rejected++;continue; }
                            // Self-managed paths may be dynamic. Only a verifiable
                            // stage owned by the selected mod can opt out globally.
                            if (replace && !stage && path.EndsWith(".tscn",StringComparison.Ordinal) &&
                                (!managed || exists(path))) stage=true;
                        } catch (Exception) { plan.Rejected++; }
                    }
                    if (stage && plan.Rejected==before) plan.ReplacesStages=true;
                }
            } catch (Exception) { plan.Rejected++; }
        }
    }
}
