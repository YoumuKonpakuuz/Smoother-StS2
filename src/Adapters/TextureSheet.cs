using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using MegaCrit.Sts2.Core.Modding;

namespace Sts2PerfCompatFix {
    internal sealed class SheetStatus {
        internal readonly string Owner;
        internal bool Active;
        internal int Invalid, Valid, Duplicate, Joined, Held, Managed, Busy, Cached, Failed, TimedOut;
        internal SheetStatus(string owner) { Owner=owner; }
        internal int Budget { get { return TimedOut+Math.Max(0,Valid-Joined-Held-Managed-Busy-Cached-Failed); } }
        internal string Describe(string hero) {
            return "TextureSheet mod="+Owner+" hero="+hero+" active="+Active+" valid="+Valid+
                " held="+Held+" joined="+Joined+" cached="+Cached+" busy="+Busy+" budget="+Budget+
                " duplicate="+Duplicate+" invalid="+Invalid+" failed="+Failed+" managed="+Managed;
        }
    }

    // The loader recursively treats loose *.json files as manifests. This
    // deliberately tiny sidecar is plain UTF-8 and has no disabling directives.
    internal static class TextureSheet {
        internal const string Name="smoother.txt";
        internal const int MaxBytes=4096, MaxPaths=8;
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);

        internal static bool Allowed(string path) {
            return RunAssets.IsPath(path,"res://") && path.IndexOf('/',6)>6 &&
                !path.StartsWith("res://.",StringComparison.Ordinal) &&
                (path.EndsWith(".png",StringComparison.Ordinal) || path.EndsWith(".webp",StringComparison.Ordinal) ||
                 path.EndsWith(".jpg",StringComparison.Ordinal) || path.EndsWith(".jpeg",StringComparison.Ordinal));
        }

        internal static List<string> Parse(byte[] bytes,string root,string hero,bool own,SheetStatus report) {
            report.Active=own;
            var result=new List<string>(MaxPaths);
            if (bytes==null || bytes.Length>MaxBytes || root==null) { report.Invalid++;return result; }
            string text;
            try { text=Utf8.GetString(bytes).TrimStart('\uFEFF'); }
            catch (DecoderFallbackException) { report.Invalid++;return result; }
            bool applicable=own, started=false;
            using (var reader=new StringReader(text)) {
                string line;
                while ((line=reader.ReadLine())!=null) {
                    line=line.Trim();
                    if (line.Length==0 || line[0]=='#') continue;
                    if (line[0]=='@') {
                        if (started || line.Length<=1 || line.Length>97) { report.Invalid++;result.Clear();return result; }
                        string selected=line.Substring(1);
                        foreach (char c in selected) {
                            if (char.IsLetterOrDigit(c) || c=='_' || c=='-' || c=='.') continue;
                            report.Invalid++;
                            return result;
                        }
                        applicable=report.Active=string.Equals(selected,hero,StringComparison.OrdinalIgnoreCase);
                        started=true;
                        continue;
                    }
                    started=true;
                    if (!applicable) continue;
                    line=line.Replace('\\','/');
                    string path=line.StartsWith("res://",StringComparison.Ordinal) ? line : root+line;
                    if (!Allowed(path)) { report.Invalid++;continue; }
                    if (result.Contains(path)) { report.Duplicate++;continue; }
                    if (result.Count>=MaxPaths) { report.Invalid++;continue; }
                    result.Add(path);
                }
            }
            return result;
        }

        // The immutable directory chosen by the game is the only path source.
        // Never resolve a filesystem path supplied by the text file.
        private static readonly PropertyInfo Folder=typeof(Mod).GetProperty("DiscoveredPath",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly Type Api=typeof(ModManager).Assembly.GetType("MegaCrit.Sts2.Core.Modding.ModStorage");
        internal static string MainPack(Mod mod,string id) {
            if (Folder==null || ResourceHints.Root(id)==null) return null;
            string dir=Folder.GetValue(mod,null) as string;
            if (string.IsNullOrEmpty(dir) || !Path.IsPathFullyQualified(dir) ||
                dir.StartsWith(@"\\",StringComparison.Ordinal)) return null;
            return Path.Combine(dir,id+".pck");
        }
        internal static void Collect(ResourcePlan plan,Assembly selected,string hero,Func<bool> expired) {
            if (Api==null || Folder==null) return;
            int visited=0;
            for (int pass=0;pass<2;pass++)
            foreach (var mod in ModManager.Mods) {
                if (mod==null || mod.state!=ModLoadState.Loaded || mod.manifest==null || !mod.manifest.hasPck) continue;
                bool own=mod.assemblies!=null && mod.assemblies.Contains(selected);
                if (own!=(pass==0)) continue;
                if (++visited>128 || expired()) return;
                string id=mod.manifest.id, root=ResourceHints.Root(id);
                if (root==null) continue;
                SheetStatus report=null;
                try {
                    string dir=Folder.GetValue(mod,null) as string;
                    if (string.IsNullOrEmpty(dir) || !Path.IsPathFullyQualified(dir)) continue;
                    var file=new FileInfo(Path.Combine(dir,Name));
                    if (!file.Exists) continue;
                    report=new SheetStatus(id);
                    plan.Sheets.Add(report);
                    if (file.Length>MaxBytes || (file.Attributes & FileAttributes.ReparsePoint)!=0 ||
                        (file.Directory.Attributes & FileAttributes.ReparsePoint)!=0) { report.Invalid++;continue; }
                    object storage=Api.GetMethod("For",new[]{typeof(string)}).Invoke(null,new object[]{id});
                    var read=Api.GetMethod("ReadModFolderBytes",new[]{typeof(string)});
                    byte[] bytes=read.Invoke(storage,new object[]{Name}) as byte[];
                    var wanted=Parse(bytes,root,hero,own,report);
                    if (wanted.Count==0) continue;
                    if (expired()) { report.TimedOut+=wanted.Count;return; }
                    var pack=new FileInfo(Path.Combine(dir,id+".pck"));
                    if (!pack.Exists || (pack.Attributes & FileAttributes.ReparsePoint)!=0) { report.Invalid++;continue; }
                    // ModStorage's whole-file read would allocate the entire PCK.
                    // Read only its bounded index and small texture headers, never
                    // mount it, open a second mod's files or execute anything.
                    Dictionary<string,int> textures;
                    using (var stream=new FileStream(pack.FullName,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete)) {
                        textures=TextureIndex.Match(stream,wanted,expired);
                    }
                    foreach (string path in wanted) {
                        if (expired()) { report.TimedOut++;continue; }
                        int cost;
                        if (textures.TryGetValue(path,out cost) && Godot.ResourceLoader.Exists(path,"Texture2D"))
                            plan.OfferSheet(path,cost,report);
                        else report.Invalid++;
                    }
                } catch (Exception) { if (report!=null) report.Failed++; }
            }
        }
    }

    // Only accept imported, two-dimensional textures referenced by this
    // already enabled mod's own main pack. Never interpret scripts or scenes.
    internal static class TextureIndex {
        private const int MaxDirectory=4194304, MaxFiles=32768;
        private static readonly UTF8Encoding Utf8=new UTF8Encoding(false,true);
        private struct Slice {
            internal long Offset, Length;
        }
        private static int EstimatedKiB(int w,int h) {
            if (w<1 || h<1 || w>2048 || h>2048) return 0;
            return (w*h*6+1023)/1024;
        }
        internal static int ImpactEstimate(int w,int h) {
            int size=EstimatedKiB(w,h);
            return CacheDiscovery.ImpactSize(size) ? size : 0;
        }
        internal static int Estimate(int w,int h) {
            int size=EstimatedKiB(w,h);
            return size==0 || size>4096 ? 0 : Math.Max(64,size);
        }

        // Share the same bounded directory decoder with the background index.
        // Callers discard their temporary map if this function returns false.
        internal static bool DirectoryEntries(BinaryReader br,Func<bool> expired,Func<string,bool> match,
                                              Func<string,long,long,bool> visit) {
            Stream stream=br.BaseStream;
            if (br.ReadUInt32()!=0x43504447u) return false;
            uint version=br.ReadUInt32();
            if (version!=2 && version!=3) return false;
            stream.Position=20;
            uint flags=br.ReadUInt32();
            if ((flags&~2u)!=0) return false;
            long origin=br.ReadInt64(), index=version==3?br.ReadInt64():96;
            if (index<96 || index>stream.Length-4 || origin<0 || origin>stream.Length) return false;
            stream.Position=index;
            int count=br.ReadInt32();
            if (count<=0 || count>MaxFiles) return false;
            byte[] name=new byte[1024],digest=new byte[16];
            for (int i=0;i<count;i++) {
                if ((i&63)==0 && expired()) return false;
                int length=br.ReadInt32();
                if (length<1 || length>name.Length || stream.Position+length+36-index>MaxDirectory) return false;
                stream.ReadExactly(name,0,length);
                string path=Utf8.GetString(name,0,length).TrimEnd('\0');
                if (!path.StartsWith("res://",StringComparison.Ordinal)) path="res://"+path;
                long offset=br.ReadInt64(), size=br.ReadInt64();
                stream.ReadExactly(digest,0,16);
                if (br.ReadUInt32()!=0 || !match(path)) continue;
                if (offset<0 || offset>stream.Length-origin || size<1 || size>stream.Length-origin-offset) return false;
                if (!visit(path,origin+offset,size)) return false;
            }
            return true;
        }

        internal static Dictionary<string,int> Match(Stream stream,List<string> wanted,Func<bool> expired) {
            return MatchCore(stream,wanted,expired,false);
        }
        internal static Dictionary<string,int> MatchImpact(Stream stream,List<string> wanted,Func<bool> expired) {
            return MatchCore(stream,wanted,expired,true);
        }
        private static Dictionary<string,int> MatchCore(Stream stream,List<string> wanted,Func<bool> expired,bool impact) {
            var result=new Dictionary<string,int>(StringComparer.Ordinal);
            using (var br=new BinaryReader(stream,Utf8,true)) {
                var imports=new HashSet<string>(StringComparer.Ordinal);
                foreach (var path in wanted) imports.Add(path+".import");
                var slices=new Dictionary<string,Slice>(StringComparer.Ordinal);
                if (!DirectoryEntries(br,expired,
                    path=>imports.Contains(path) || path.EndsWith(".ctex",StringComparison.Ordinal),
                    delegate(string path,long offset,long length) {
                        if (slices.ContainsKey(path)) return false;
                        slices.Add(path,new Slice { Offset=offset, Length=length });
                        return true;
                    })) return result;
                foreach (string path in wanted) {
                    if (expired()) break;
                    Slice import;
                    if (!slices.TryGetValue(path+".import",out import) || import.Length>8192) continue;
                    stream.Position=import.Offset;
                    string meta=Utf8.GetString(br.ReadBytes((int)import.Length));
                    if (!meta.Contains("type=\"CompressedTexture2D\"")) continue;
                    int cost=0;
                    using (var lines=new StringReader(meta)) {
                        string line;
                        while ((line=lines.ReadLine())!=null) {
                            line=line.Trim();
                            if (line=="[deps]" || line=="[params]") break;
                            if (!line.StartsWith("path=",StringComparison.Ordinal) &&
                                !line.StartsWith("path.",StringComparison.Ordinal)) continue;
                            int eq=line.IndexOf("=\"",StringComparison.Ordinal);
                            if (eq<0 || !line.EndsWith("\"",StringComparison.Ordinal) || line.Length<=eq+3) continue;
                            string target=line.Substring(eq+2,line.Length-eq-3);
                            Slice slice;
                            if (!target.EndsWith(".ctex",StringComparison.Ordinal) ||
                                !slices.TryGetValue(target,out slice) || slice.Length<16) continue;
                            stream.Position=slice.Offset;
                            if (br.ReadUInt32()!=0x32545347u || br.ReadUInt32()>1) { cost=0;break; }
                            int width=br.ReadInt32(),height=br.ReadInt32();
                            int size=impact?ImpactEstimate(width,height):Estimate(width,height);
                            if (size==0) { cost=0;break; }
                            cost=Math.Max(cost,size);
                        }
                    }
                    if (cost>0) result[path]=cost;
                }
            }
            return result;
        }
    }
}
