using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    // Work on copied names, never on Godot or ModManager objects, off thread.
    internal static partial class CacheDiscovery {
        internal sealed class Pack {
            internal string Id, File;
            internal int Rank;
        }
        internal sealed class Item {
            internal string Owner, Path;
            internal bool Absent, Saw, Priority, Inspected, NewInSecond;
            internal int ImpactKiB;
            internal int Battles, AtEnd;
        }
        private sealed class Index {
            internal volatile bool Cancelled;
            internal volatile Item[] Ready;
            internal ImpactCheck Checks;
            internal int SourceCount, Partial;
            internal long ScanUs;
        }

        internal static bool Owned(string id,string path) {
            if (ResourceHints.Root(id)==null || !RunAssets.IsPath(path,"res://") || path.Length>252 ||
                path[6]=='.' || !(TextureSheet.Allowed(path) || path.EndsWith(".tres",StringComparison.Ordinal) ||
                path.EndsWith(".tscn",StringComparison.Ordinal))) return false;
            int stop=path.IndexOf('/',6);
            if (stop<=6 || stop>102) return false;
            for(int i=6;i<path.Length;i++)
                if (path[i]=='"' || path[i]=='<' || path[i]=='>' || path[i]=='|' || char.IsSurrogate(path[i])) return false;
            string folder=path.Substring(6,stop-6);
            // Some packs use snake_case on disk and PascalCase in the manifest.
            // Alias matching never authorizes a path outside the physical pack.
            return folder==id || (ResourceHints.Root(folder)!=null &&
                string.Equals(folder.Replace("_","").Replace("-",""),id.Replace("_","").Replace("-",""),StringComparison.OrdinalIgnoreCase) &&
                id.Any(char.IsLetterOrDigit));
        }

        internal static List<Pack> Capture(Assembly owner) {
            var mods=new List<Mod>();
            var own=new HashSet<string>(StringComparer.Ordinal);
            var related=new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in ModManager.Mods) {
                if (m==null || m.state!=ModLoadState.Loaded || m.manifest==null || ResourceHints.Root(m.manifest.id)==null) continue;
                if (m.assemblies!=null && m.assemblies.Contains(owner)) {
                    own.Add(m.manifest.id);
                    if (m.manifest.dependencies!=null) foreach(var d in m.manifest.dependencies)
                        if (d!=null && d.id!=null) related.Add(d.id);
                }
                if (m.manifest.hasPck && mods.Count<128) mods.Add(m);
            }
            var packs=new List<Pack>();
            foreach(var m in mods) {
                string id=m.manifest.id;
                int rank=own.Contains(id)?0:related.Contains(id)?1:2;
                try {
                    string path=TextureSheet.MainPack(m,id);
                    if(path!=null)packs.Add(new Pack {Id=id,File=path,Rank=rank});
                } catch(Exception) { }
            }
            packs.Sort(delegate(Pack a,Pack b) {
                int c=a.Rank.CompareTo(b.Rank);
                return c==0 ? string.CompareOrdinal(a.Id,b.Id) : c;
            });
            return packs;
        }

        // The main pack is verified again before a load. If two active
        // manifests could plausibly claim the namespace, skip the trial.
        internal static bool UniqueOwner(List<Pack> packs,string id,string path) {
            if (!Owned(id,path))return false;
            int n=0;
            foreach(var pack in packs) {
                if (!Owned(pack.Id,path)) continue;
                if (pack.Id!=id || ++n>1)return false;
            }
            return n==1;
        }

        private static bool UsableFile(string file) {
            var pack=new FileInfo(file);
            return pack.Exists && (pack.Attributes&FileAttributes.ReparsePoint)==0 &&
                pack.Directory!=null && (pack.Directory.Attributes&FileAttributes.ReparsePoint)==0;
        }
        private static FileStream Open(string path) {
            return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete,65536);
        }
        internal static List<string> ListPack(Stream stream,string id,Func<bool> stop) {
            var paths=new List<string>();
            using (var br=new BinaryReader(stream,new UTF8Encoding(false,true),true)) {
                bool ok=TextureIndex.DirectoryEntries(br,stop,
                    p=>p.EndsWith(".import",StringComparison.Ordinal) || p.EndsWith(".tres",StringComparison.Ordinal) || p.EndsWith(".tscn",StringComparison.Ordinal),
                    delegate(string p,long offset,long size) {
                        if (p.EndsWith(".import",StringComparison.Ordinal)) p=p.Substring(0,p.Length-7);
                        if (paths.Count<4096 && Owned(id,p)) paths.Add(p);
                        return true;
                    });
                if (!ok)paths.Clear();
            }
            return paths;
        }

        // Interleave contributors of equal priority. A large pack cannot
        // crowd a small direct dependency out of a whole rank.
        internal static Item[] Choose(List<KeyValuePair<Pack,List<string>>> sources,int cap) {
            var unique=new Dictionary<string,string>(StringComparer.Ordinal);
            foreach(var source in sources)foreach(string p in source.Value) {
                if (unique.ContainsKey(p))unique[p]=null;
                else unique[p]=source.Key.Id;
            }
            var result=new List<Item>(cap);
            // A skin can apply to a built-in character without declaring
            // a dependency. Reserve some slots for independent packs as well.
            // Unused shares immediately return to the highest active rank.
            var queues=new List<Item>[] { new List<Item>(),new List<Item>(),new List<Item>() };
            for(int i=0;;++i) {
                bool any=false;
                foreach(var source in sources) {
                    var q=queues[source.Key.Rank];
                    if (q.Count>=cap || i>=source.Value.Count)continue;
                    any=true;
                    string p=source.Value[i];
                    if(unique[p]!=null)q.Add(new Item {Owner=source.Key.Id,Path=p,Priority=source.Key.Rank<2});
                }
                if (!any)break;
            }
            int available=cap;
            var counts=new int[3];
            for(int i=0;i<3;i++) {
                counts[i]=Math.Min(queues[i].Count,i==0 ? cap/2 : cap/4);
                available-=counts[i];
            }
            for(int i=0;i<3;i++) {
                int add=Math.Min(available,queues[i].Count-counts[i]);
                available-=add;
                for(int j=0;j<counts[i]+add;j++)result.Add(queues[i][j]);
            }
            return result.ToArray();
        }

        private static void Build(Index handoff,List<Pack> inputs,bool detail) {
            try {
                if(handoff.Checks!=null)
                    Validate(handoff.Checks,inputs,delegate {return handoff.Cancelled;});
                if(handoff.Cancelled)return;
                long start=Stopwatch.GetTimestamp();
                Func<bool> stop=delegate {return handoff.Cancelled || Stopwatch.GetElapsedTime(start).TotalMilliseconds>150;};
                var parts=new List<KeyValuePair<Pack,List<string>>>();
                int n=0;
                foreach(var pack in inputs) {
                    if (stop() || n>=8192) { handoff.Partial++;break; }
                    try {
                        if (!UsableFile(pack.File)) continue;
                        List<string> next;
                        using (var input=Open(pack.File))next=ListPack(input,pack.Id,stop);
                        if (!detail)next.RemoveAll(p=>!TextureSheet.Allowed(p));
                        if(next.Count==0)continue;
                        parts.Add(new KeyValuePair<Pack,List<string>>(pack,next));n+=next.Count;
                    } catch(Exception) { handoff.Partial++; }
                }
                if(handoff.Cancelled)return;
                var output=Choose(parts,detail ? 3072 : 640);
                handoff.SourceCount=parts.Count;
                handoff.ScanUs=(long)Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                handoff.Ready=output;
            } catch(Exception) { handoff.Partial++; handoff.Ready=new Item[0]; }
        }
    }
}
