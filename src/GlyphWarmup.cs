using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Localization.Fonts;

namespace Sts2PerfCompatFix {
    // An optional short-lived row in the existing per-hero history. It contains
    // unordered glyph indices, never strings from labels, paths to load or RIDs.
    internal sealed class GlyphSample {
        internal const int Limit=6;
        internal readonly string FontKey;
        internal readonly int[] Ids;
        internal int Age;

        private GlyphSample(string key,int[] ids,int age) { FontKey=key;Ids=ids;Age=age; }
        internal static GlyphSample Learn(string key,int[] initial,int[] current) {
            if(initial==null || current==null || current.Length<initial.Length+2 || current.Length>256)return null;
            var ids=new List<int>();
            foreach(int id in current) {
                if(id<=0 || id>65535 || Array.IndexOf(initial,id)>=0 || ids.Contains(id))continue;
                ids.Add(id);
                if(ids.Count==Limit)break;
            }
            if(ids.Count<2)return null;
            ids.Sort();
            return new GlyphSample(key,ids.ToArray(),0);
        }

        // A prepared glyph vanishes from the before/after difference. Replacing
        // the set by that difference makes two consecutive runs undo each other.
        // Keep its original expiry even when a different route fills free slots.
        internal GlyphSample Include(GlyphSample observed) {
            if(FontKey!=observed.FontKey)return observed;
            var merged=new List<int>(Ids);
            foreach(int id in observed.Ids) {
                if(merged.Count>=Limit)break;
                if(!merged.Contains(id))merged.Add(id);
            }
            if(merged.Count==Ids.Length)return this;
            merged.Sort();
            return new GlyphSample(FontKey,merged.ToArray(),Age);
        }

        internal void Write(Utf8JsonWriter writer) {
            writer.WriteStartArray();
            writer.WriteStringValue("msdf1");
            writer.WriteStringValue(FontKey);
            writer.WriteNumberValue(Age);
            writer.WriteStartArray();
            foreach(int i in Ids)writer.WriteNumberValue(i);
            writer.WriteEndArray();
            writer.WriteEndArray();
        }

        internal static GlyphSample Read(JsonElement row) {
            int age;
            if(row.ValueKind!=JsonValueKind.Array || row.GetArrayLength()!=4 ||
                row[0].ValueKind!=JsonValueKind.String || !row[0].ValueEquals("msdf1") ||
                row[1].ValueKind!=JsonValueKind.String || row[2].ValueKind!=JsonValueKind.Number ||
                !row[2].TryGetInt32(out age) || age<0 || age>=ResourceHistory.MaxAge ||
                row[3].ValueKind!=JsonValueKind.Array)return null;
            string key=row[1].GetString();
            if(key.Length!=64)return null;
            foreach(char c in key)if((c<'0'||c>'9')&&(c<'A'||c>'F'))return null;
            int count=row[3].GetArrayLength();
            if(count<2 || count>Limit)return null;
            int[] ids=new int[count];
            int i=0,prev=0;
            foreach(var item in row[3].EnumerateArray()) {
                int id;
                if(item.ValueKind!=JsonValueKind.Number || !item.TryGetInt32(out id) || id<=prev || id>65535)return null;
                ids[i++]=prev=id;
            }
            return new GlyphSample(key,ids,age);
        }

        internal bool Eligible(string key,int id,int[] resident,int[] other) {
            return FontKey==key && Array.IndexOf(Ids,id)>=0 &&
                Array.IndexOf(resident,id)<0 && Array.IndexOf(other,id)>=0;
        }
    }

    // A font file may have a populated transformed cache and a cold default
    // cache. Warm only real glyphs confirmed by another cache of that same face.
    // All Godot access stays on the main thread, before input or at battle edges.
    internal sealed class GlyphWarmup {
        private readonly ulong _instance;
        private readonly Vector2I _size;
        private readonly string _key;
        private int[] _before;
        private bool _started;
        private const double BudgetMs=24;
        private GlyphWarmup(FontFile file,string key) {
            _instance=file.GetInstanceId();
            _size=new Vector2I(file.MsdfSize,0);
            _key=key;
        }

        internal static GlyphWarmup Prepare(GlyphSample sample,Func<bool> expired) {
            string mode=System.Environment.GetEnvironmentVariable("STS2_TEST_FONT_METRICS");
            if(mode=="0" || System.Environment.GetEnvironmentVariable("STS2_RUN_FONTS")=="0" ||
                LocManager.Instance==null || expired())return null;
            var lang=LocManager.Instance.Language;
            Font font=FontManager.GetSubstituteFont(lang,FontType.Regular);
            if(font==null || !GodotObject.IsInstanceValid(font))return null;
            if(font.GetType()==typeof(FontVariation))font=((FontVariation)font).BaseFont;
            var file=font as FontFile;
            if(file==null || !GodotObject.IsInstanceValid(file) || file.GetType()!=typeof(FontFile) ||
                !file.MultichannelSignedDistanceField || file.MsdfSize<=0 || file.MsdfSize>64 ||
                file.ResourceLocalToScene || !file.ResourcePath.StartsWith("res://",StringComparison.Ordinal) ||
                file.GetCacheCount()<2)return null;
            using(var script=file.GetScript())if(script.VariantType!=Variant.Type.Nil)return null;
            var key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(lang+"|"+file.ResourcePath+"|"+
                file.GetFaceIndex(0).ToString(CultureInfo.InvariantCulture)+"|"+file.MsdfSize.ToString(CultureInfo.InvariantCulture))));
            var watch=new GlyphWarmup(file,key);
            if(sample!=null && sample.FontKey==key && !expired()) {
                watch.Prime(file,sample,expired);
                // The last warm run is still missing the very glyphs we just
                // prepared. Let the next cold observation refresh the set.
                if(sample.Age>=ResourceHistory.MaxAge-1)return null;
            }
            return watch;
        }
        private void Prime(FontFile file,GlyphSample sample,Func<bool> expired) {
            long t=Stopwatch.GetTimestamp();
            int[] here=Existing(file,0);
            int n=0,end=Math.Min(4,file.GetCacheCount());
            long face=file.GetFaceIndex(0);
            // Use the first matching resident cache for each ID, regardless
            // of the order in which font variations were created.
            int mask=0;
            for(int i=1;i<end && n<sample.Ids.Length && !expired();i++) {
                if(Stopwatch.GetElapsedTime(t).TotalMilliseconds>=BudgetMs)break;
                if(file.GetFaceIndex(i)!=face)continue;
                var other=Existing(file,i);
                for(int j=0;j<sample.Ids.Length;j++) {
                    int id=sample.Ids[j];
                    if((mask&(1<<j))!=0 || !sample.Eligible(_key,id,here,other))continue;
                    if(expired() || Stopwatch.GetElapsedTime(t).TotalMilliseconds>=BudgetMs)break;
                    file.RenderGlyph(0,_size,id);
                    mask|=1<<j;
                    n++;
                }
            }
            Report("prepared="+n+" seen="+sample.Ids.Length+" age="+sample.Age+
                " us="+(long)Stopwatch.GetElapsedTime(t).TotalMicroseconds);
        }
        internal void Begin() {
            if(_started)return;
            _started=true;
            _before=ReadDefault();
        }
        private int[] Existing(FontFile file,int cache) {
            // GetGlyphList on an absent size can itself allocate a size cache.
            return file.GetSizeCacheList(cache).Contains(_size)
                ? file.GetGlyphList(cache,_size) : Array.Empty<int>();
        }
        private int[] ReadDefault() {
            var file=GodotObject.InstanceFromId(_instance) as FontFile;
            if(file==null || !GodotObject.IsInstanceValid(file) || file.GetCacheCount()<1 ||
                !file.MultichannelSignedDistanceField || file.MsdfSize!=_size.X)return null;
            return Existing(file,0);
        }
        internal GlyphSample Finish() {
            if(_before==null)return null;
            var sample=GlyphSample.Learn(_key,_before,ReadDefault());
            _before=null;
            if(sample!=null)Report("observed="+sample.Ids.Length);
            return sample;
        }
        private static void Report(string note) {
            if(System.Environment.GetEnvironmentVariable("STS2_TEST_FONT_METRICS")=="trace")
                GD.Print("[Sts2PerfCompatFix] GlyphSample "+note);
            else Diagnostics.EnqueueNote("GlyphSample "+note);
        }
    }
}
