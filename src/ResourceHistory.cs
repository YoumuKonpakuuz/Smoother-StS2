using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MegaCrit.Sts2.Core.Assets;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;

namespace Sts2PerfCompatFix {
    // Timed only at AssetCache.LoadAsset (a synchronous miss). No card, input,
    // player, save, or stack tracking. A "repeat" must be in a different fight.
    internal sealed class ResourceHistory {
        // Even 8 x 24 full-length paths escaped as six bytes per UTF-16
        // unit fit, including the numeric fields and profile keys.
        internal const int MaxProfiles=8, MaxEntries=24, MaxBytes=320*1024, MaxAge=4;
        internal const int SlowUs=750;
        // Absence of a signal is neutral. A later synchronous
        // miss is stronger evidence than a getter returning a wrapper.
        private enum Evidence { Unknown, Deferred, Returned, Missed }
        private sealed class Entry {
            internal string Path;
            // Small hints get one trial. A fresh second-room load may earn one more.
            // A large-image hint can earn a bounded extension from observed demand.
            // Never route these paths into the game's AssetCache miss queue.
            internal string LateOwner;
            internal int KiB, Peak, Battles, Age, Last;
            // A first trial deferred by budget or read back in combat can
            // earn at most one extra run. No endless lifetime on return.
            internal Evidence Feedback;
            internal bool Submitted, Seen, NoRoom;
            // A single stall buys one trial. Repeated misses earn a longer
            // period before rechecking demand. Prefer small, expensive hits.
            internal int Window { get { return Battles>1 ? MaxAge : (Feedback==Evidence.Deferred || Feedback==Evidence.Returned ? 2 : 1); } }
            internal int Score {
                get {
                    int cost=Math.Min(8,KiB/512);
                    int bonus=Feedback==Evidence.Returned ? 4 : (Feedback==Evidence.Missed ? -6 : 0);
                    return Math.Min(Peak/100,30)+Math.Min(Battles,6)*5-2*Age-cost+bonus;
                }
            }
        }
        private sealed class Profile {
            internal string Key;
            internal GlyphSample Glyphs;
            internal readonly Dictionary<string,Entry> Entries = new Dictionary<string,Entry>(StringComparer.Ordinal);
        }
        private readonly List<Profile> _profiles = new List<Profile>();
        private Profile _active;
        internal GlyphSample Glyphs { get { return _active==null ? null : _active.Glyphs; } }
        // Called after the ordinary texture observers have finished. Never
        // displace another profile or consume a reserved texture slot.
        internal bool RememberGlyphs(GlyphSample sample) {
            if(_active==null || _battle==0 || sample==null || _active.Entries.Count>=MaxEntries)return false;
            if(!_profiles.Contains(_active)) {
                if(_profiles.Count>=MaxProfiles)return false;
                _profiles.Insert(0,_active);
            }
            _active.Glyphs=_active.Glyphs==null ? sample : _active.Glyphs.Include(sample);
            Changed=true;
            return true;
        }
        private int _battle;
        private ResourcePlan _pending;
        private Dictionary<string,string> _heldSmall;
        internal int Deferred { get; private set; }
        internal int Pending { get; private set; }
        internal int Returned { get; private set; }
        internal int MissedAfterSubmit { get; private set; }
        internal const int MaxLate=6;
        internal IEnumerable<KeyValuePair<string,string>> LateTrials() {
            if (_active==null) yield break;
            int n=0;
            foreach (var item in _active.Entries.Values) {
                if (item.LateOwner!=null && item.KiB==0 && ++n<=MaxLate)
                    yield return new KeyValuePair<string,string>(item.LateOwner,item.Path);
            }
        }

        // Only the automatic sheet reports a successful, verified first hold.
        // Keep the owner, not the object. Never renew an extension.
        internal void HeldSmall(string path) {
            Entry item;
            if (_active==null || _battle!=0 || !_active.Entries.TryGetValue(path,out item) ||
                item.LateOwner==null || item.KiB!=0 || item.Age!=0)return;
            if (_heldSmall==null)_heldSmall=new Dictionary<string,string>(StringComparer.Ordinal);
            if (_heldSmall.Count<MaxLate)_heldSmall[path]=item.LateOwner;
        }

        // The first hold has ended. Only a fresh arrival in the second fight
        // can extend a trial. Never infer demand from the first hold itself.
        internal int RenewSmall(CacheDiscovery.Item[] items,Func<string,bool> reserved) {
            var held=_heldSmall;
            _heldSmall=null;
            if (held==null || _battle<2)return 0;
            int count=0;
            foreach (var item in items) {
                string owner;
                if (!item.NewInSecond || item.AtEnd!=1 || item.ImpactKiB!=0 ||
                    !held.TryGetValue(item.Path,out owner) || owner!=item.Owner || reserved(item.Path))continue;
                // Always leave room for a possible glyph observation.
                if (_active.Entries.Count>=MaxEntries-1)break;
                if (AddSmall(owner,item.Path,1))count++;
            }
            return count;
        }

        // A late texture never evicts a measured miss or another profile.
        internal bool RememberLate(string owner,string path,int battles) {
            return battles>=2 && AddSmall(owner,path,0);
        }
        private bool AddSmall(string owner,string path,int age) {
            if (_active==null || _battle<2 || !CacheDiscovery.Owned(owner,path) ||
                !TextureSheet.Allowed(path) || path.Length+owner.Length>256 ||
                _active.Entries.Count>=MaxEntries || _active.Entries.ContainsKey(path)) return false;
            int n=0;
            foreach (var item in _active.Entries.Values) if (item.LateOwner!=null && item.KiB==0 && ++n>=MaxLate) return false;
            if (_active.Entries.Count==0 && !_profiles.Contains(_active)) {
                if (_profiles.Count>=MaxProfiles) return false;
                _profiles.Insert(0,_active);
            }
            _active.Entries.Add(path,new Entry {Path=path,LateOwner=owner,Battles=2,Age=age});
            Changed=true;
            return true;
        }

        internal sealed class ImpactTrial {
            internal string Path, Owner;
            internal int KiB;
            internal int Age;
            internal bool Queued;
            private ulong _id;
            private int _baseline;
            internal int Observed {get; private set;}
            internal bool Renew { get {return Queued && Observed>=2 && Age<MaxAge-1;} }
            internal void Note(ulong id,int references,bool opening) {
                if(id==0 || references<1 || Observed>=2)return;
                if(opening) { _id=id;_baseline=references;return; }
                if (_id==id && references>_baseline)Observed++;
            }
        }
        internal IEnumerable<ImpactTrial> Impacts() {
            if (_active==null)yield break;
            int count=0;
            foreach(var e in _active.Entries.Values)
                if(e.LateOwner!=null && e.KiB!=0 && ++count<=CacheDiscovery.MaxImpact)
                    yield return new ImpactTrial { Path=e.Path, Owner=e.LateOwner, KiB=e.KiB, Age=e.Age };
        }
        internal bool RememberImpact(string owner,string path,int kib,int age=0) {
            if (_active==null || _battle<1 || age<0 || age>=MaxAge || !CacheDiscovery.ImpactSize(kib) || !CacheDiscovery.Owned(owner,path) ||
                !TextureSheet.Allowed(path) || path.Length+owner.Length>256 ||
                _active.Entries.Count>=MaxEntries || _active.Entries.ContainsKey(path))return false;
            int n=0, size=kib;
            foreach(var e in _active.Entries.Values) {
                if (e.LateOwner==null || e.KiB==0)continue;
                if (++n>=CacheDiscovery.MaxImpact || (size+=e.KiB)>CacheDiscovery.MaxImpactKiB)return false;
            }
            if (_active.Entries.Count==0 && !_profiles.Contains(_active)) {
                if (_profiles.Count>=MaxProfiles)return false;
                _profiles.Insert(0,_active);
            }
            _active.Entries.Add(path,new Entry {Path=path,LateOwner=owner,Battles=1,KiB=kib,Age=age});
            Changed=true;
            return true;
        }
        internal void ForgetPlan() { _pending=null;_heldSmall=null; }
        internal int Samples { get; private set; }
        internal bool Changed { get; private set; }

        internal static string Fingerprint(CharacterModel hero) {
            var text = new StringBuilder();
            text.Append(typeof(PreloadManager).Module.ModuleVersionId).Append('|')
                .Append(hero.GetType().Module.ModuleVersionId).Append('|').Append(hero.Id.Entry);
            foreach (var mod in ModManager.Mods) {
                if (mod == null || mod.state != ModLoadState.Loaded || mod.manifest == null) continue;
                text.Append('\n').Append(mod.manifest.id).Append('=').Append(mod.manifest.version);
                if (mod.assemblies == null) continue;
                foreach (var asm in mod.assemblies) {
                    if (asm != null && !asm.IsDynamic && asm != typeof(ResourceHistory).Assembly)
                        text.Append(':').Append(asm.ManifestModule.ModuleVersionId);
                }
            }
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
        }

        internal void Start(string key, ResourcePlan plan, Func<string,bool> exists,
                            Func<bool> expired=null, HashSet<string> queued=null) {
            _battle = Samples = Deferred = Pending = Returned = MissedAfterSubmit = 0;
            _pending=plan;
            _heldSmall=null;
            Changed=false;
            _active = _profiles.Find(delegate(Profile p) { return p.Key == key; }) ?? new Profile {Key=key};
            foreach (var item in _active.Entries.Values) {
                if (item.LateOwner!=null) continue;
                item.Last=0;
                item.Submitted=item.Seen=item.NoRoom=false;
                if (item.Age>=item.Window || (item.Battles<2 && item.Peak<SlowUs) || plan.IsManaged(item.Path)) continue;
                // Do not confuse an exhausted discovery clock with a missing
                // file. Originally queued paths never need a second chance.
                bool late=expired!=null && expired();
                if (!late && !exists(item.Path)) continue;
                if (late || !plan.Add(item.Path,ResourceSource.Learned,Math.Min(80,30+item.Score),item.KiB,false))
                    item.NoRoom=queued==null || !queued.Contains(item.Path);
            }
        }

        internal void BeginCombat() {
            ResourcePlan plan=_pending;
            _pending=null;
            if (_active == null || ++_battle != 1 || (_active.Entries.Count==0 && _active.Glyphs==null)) return;
            if(_active.Glyphs!=null && ++_active.Glyphs.Age>=MaxAge)_active.Glyphs=null;
            Changed=true;
            _profiles.Remove(_active);
            // Assets submitted to the game bypass our miss hook, so occasionally
            // recheck demand instead of pinning yesterday's choices forever.
            var expired = new List<string>();
            foreach (var e in _active.Entries.Values) {
                if (e.LateOwner!=null) { expired.Add(e.Path);continue; }
                PrepareResult outcome=plan==null ? PrepareResult.Pending : plan.TrialResult(e.Path);
                if (plan!=null && e.NoRoom && !plan.IsManaged(e.Path) && outcome==PrepareResult.Pending)
                    outcome=PrepareResult.Budget;
                e.Submitted=outcome==PrepareResult.Submitted;
                if (e.Submitted) Pending++;
                e.Feedback=Evidence.Unknown;
                if (e.Battles==1 && e.Age==0 && e.Peak>=SlowUs && outcome==PrepareResult.Budget) {
                    e.Feedback=Evidence.Deferred;
                    Deferred++;
                }
                if (++e.Age > MaxAge) expired.Add(e.Path);
            }
            foreach (string p in expired) _active.Entries.Remove(p);
            if (_active.Entries.Count!=0 || _active.Glyphs!=null) _profiles.Insert(0,_active);
        }

        // Sample each submitted path at most once. Direct ResourceLoader
        // clients and unobserved calls stay unknown, never negative hits.
        internal void ReturnedAsset(string path) {
            Entry e;
            if (Pending==0 || path==null || _battle==0 || _active==null ||
                !_active.Entries.TryGetValue(path,out e) || !e.Submitted || e.Seen) return;
            e.Seen=true;
            Pending--;
            Returned++;
            e.Feedback=Evidence.Returned;
        }

        internal static bool ValidTexture(string path) {
            return RunAssets.IsPath(path,"res://") && path.IndexOf('/',6)>6 &&
                ResourcePlan.Texture(path) && !path.StartsWith("res://.godot/",StringComparison.Ordinal);
        }
        internal void Miss(string path,int kiB,int micros) {
            if (_active == null || _battle == 0 || kiB < 1 || kiB > 4096 || !ValidTexture(path)) return;
            Entry e;
            var items = _active.Entries;
            if (!items.TryGetValue(path,out e)) {
                if (items.Count >= MaxEntries) {
                    Entry weakest = null;
                    foreach (var other in items.Values)
                        if (weakest == null || other.Score < weakest.Score) weakest = other;
                    if (weakest.Score >= Math.Min(30,micros/100)+5-Math.Min(8,kiB/512)) return;
                    if (weakest.Submitted && !weakest.Seen) Pending--;
                    items.Remove(weakest.Path);
                }
                // A hero with no eligible misses cannot evict another profile.
                if (items.Count==0 && !_profiles.Contains(_active)) {
                    _profiles.Insert(0,_active);
                    if (_profiles.Count>MaxProfiles) _profiles.RemoveAt(MaxProfiles);
                }
                e=new Entry { Path=path };
                items.Add(path,e);
            }
            if (e.Last != _battle) {
                e.Last=_battle;
                e.Battles=Math.Min(32,e.Battles+1);
            }
            if (e.Submitted) {
                if (!e.Seen) Pending--;
                else if (e.Feedback==Evidence.Returned) Returned--;
                if (e.Feedback!=Evidence.Missed) MissedAfterSubmit++;
                e.Seen=true;
                e.Feedback=Evidence.Missed;
            } else e.Feedback=Evidence.Unknown;
            e.Age=0;
            e.KiB=kiB;
            e.Peak=Math.Max(e.Peak,Math.Min(50000,micros));
            Changed=true;
            Samples++;
        }

        internal byte[] Save() {
            using (var buffer = new MemoryStream()) {
                using (var writer = new Utf8JsonWriter(buffer)) {
                    writer.WriteStartObject();
                    foreach (var p in _profiles) {
                        if (p.Entries.Count==0 && p.Glyphs==null) continue;
                        writer.WriteStartArray(p.Key);
                        foreach (var e in p.Entries.Values) {
                            writer.WriteStartArray();
                            writer.WriteStringValue(e.Path);
                            writer.WriteNumberValue(e.KiB);
                            writer.WriteNumberValue(e.Peak);
                            writer.WriteNumberValue(e.Battles);
                            writer.WriteNumberValue(e.Age);
                            // Unmarked rows retain the original five fields.
                            // Pre-feedback readers skip the optional tagged rows.
                            if (e.LateOwner!=null) {
                                writer.WriteNumberValue(e.KiB==0?4:5);
                                writer.WriteStringValue(e.LateOwner);
                            } else if (e.Feedback!=Evidence.Unknown) writer.WriteNumberValue((int)e.Feedback);
                            writer.WriteEndArray();
                        }
                        if(p.Glyphs!=null && p.Entries.Count<MaxEntries)p.Glyphs.Write(writer);
                        writer.WriteEndArray();
                    }
                    writer.WriteEndObject();
                }
                return buffer.Length <= MaxBytes ? buffer.ToArray() : null;
            }
        }

        internal static ResourceHistory Read(byte[] bytes) {
            var history=new ResourceHistory();
            if (bytes==null || bytes.Length>MaxBytes) return history;
            try {
                using (var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions {MaxDepth=4})) {
                    var keys=new HashSet<string>(StringComparer.Ordinal);
                    foreach (var p in doc.RootElement.EnumerateObject()) {
                        if (history._profiles.Count >= MaxProfiles || p.Name.Length!=64 ||
                            !keys.Add(p.Name) || p.Value.GetArrayLength()>MaxEntries) throw new FormatException();
                        var profile=new Profile { Key=p.Name };
                        foreach (var row in p.Value.EnumerateArray()) {
                            if (row.ValueKind!=JsonValueKind.Array) continue;
                            int length=row.GetArrayLength();
                            if(length==4) {
                                if(profile.Glyphs==null)profile.Glyphs=GlyphSample.Read(row);
                                continue;
                            }
                            if (length==7) {
                                // The old reader ignores this entire row. Invalid optional
                                // rows cannot invalidate ordinary measured history.
                                if (row[0].ValueKind!=JsonValueKind.String || row[6].ValueKind!=JsonValueKind.String ||
                                    row[2].GetRawText()!="0")continue;
                                int size=0,age=0;
                                if(row[5].GetRawText()=="5") {
                                    if(row[3].GetRawText()!="1" || row[1].ValueKind!=JsonValueKind.Number ||
                                        row[4].ValueKind!=JsonValueKind.Number || !row[4].TryGetInt32(out age) || age<0 || age>=MaxAge ||
                                        !row[1].TryGetInt32(out size) || !CacheDiscovery.ImpactSize(size))continue;
                                } else {
                                    if(row[5].GetRawText()!="4" || row[1].GetRawText()!="0" ||
                                        row[3].GetRawText()!="2")continue;
                                    if(row[4].GetRawText()=="1")age=1;
                                    else if(row[4].GetRawText()!="0")continue;
                                }
                                string path=row[0].GetString(),owner=row[6].GetString();
                                if (!CacheDiscovery.Owned(owner,path) || !TextureSheet.Allowed(path) ||
                                    path.Length+owner.Length>256 || profile.Entries.ContainsKey(path)) continue;
                                profile.Entries.Add(path,new Entry {Path=path,LateOwner=owner,Battles=size!=0?1:2,KiB=size,Age=age});
                                continue;
                            }
                            if (length!=5 && length!=6) continue;
                            var e=new Entry {Path=row[0].GetString(), KiB=row[1].GetInt32(),
                                Peak=row[2].GetInt32(), Battles=row[3].GetInt32(), Age=row[4].GetInt32()};
                            if (!ValidTexture(e.Path) || e.KiB<1 || e.KiB>4096 || e.Peak<0 || e.Peak>50000 ||
                                e.Battles<1 || e.Battles>32 || e.Age<0 || e.Age>MaxAge) continue;
                            if (length==6) {
                                int tag;
                                if (row[5].ValueKind!=JsonValueKind.Number || !row[5].TryGetInt32(out tag) ||
                                    tag<1 || tag>3) continue;
                                e.Feedback=(Evidence)tag;
                                if (e.Feedback==Evidence.Deferred && (e.Age!=1 || e.Battles!=1 || e.Peak<SlowUs) ||
                                    e.Feedback==Evidence.Returned && e.Age==0 ||
                                    e.Feedback==Evidence.Missed && e.Age!=0) continue;
                            }
                            Entry previous;
                            if (profile.Entries.TryGetValue(e.Path,out previous) && previous.LateOwner!=null)
                                profile.Entries[e.Path]=e;
                            else profile.Entries.Add(e.Path,e);
                        }
                        history._profiles.Add(profile);
                    }
                }
                return history;
            } catch (Exception) { return new ResourceHistory(); }
        }
    }
}
