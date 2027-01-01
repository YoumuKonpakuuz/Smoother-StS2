using System;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace Sts2PerfCompatFix.Tests {
    public static partial class Program {
        private static void RunGlyphChecks() {
            RunTest("MSDF_OnlyNewGlyphsAndMatchingFace",TestGlyphEvidence);
            RunTest("MSDF_PerRunRenewalAndExpiry",TestGlyphExpiry);
            RunTest("MSDF_StorageRejectsMalformedOptionalRows",TestGlyphRows);
            RunTest("MSDF_NeverEvictTextureHints",TestGlyphBudget);
            RunTest("MSDF_PartialReuseCannotEraseHits",TestGlyphPartialReuse);
        }

        private static void TestGlyphEvidence() {
            string key=new string('A',64);
            var baseSet=new[]{4,5};
            Assert(GlyphSample.Learn(key,baseSet,new[]{4,5,6})==null,"Do not prepare a lone coincidental glyph");
            Assert(GlyphSample.Learn(key,baseSet,new[]{4,5,6,6,-1,0,70000})==null,"Reject duplicates and invalid indices");
            var sample=GlyphSample.Learn(key,baseSet,new[]{7,9,4,5,6,8,8,11,10,15});
            Assert(sample!=null && sample.Ids.SequenceEqual(new[]{6,7,8,9,10,11}),
                "Bounded set difference, sorted before persistence");
            var peer=new[]{6,7,8,9,10,11};
            Assert(sample.Eligible(key,6,baseSet,peer),"A loaded alternate cache confirms this glyph");
            Assert(!sample.Eligible(new string('B',64),6,baseSet,peer) &&
                !sample.Eligible(key,6,new[]{6},peer) && !sample.Eligible(key,6,baseSet,new[]{3}) &&
                !sample.Eligible(key,20,baseSet,new[]{20}),"Unknown fonts, hits and unconfirmed indices are never rendered");
        }

        private static void TestGlyphExpiry() {
            var history=BeginHistory(null);
            var g=GlyphSample.Learn(new string('A',64),new int[0],new[]{42,17});
            Assert(!history.RememberGlyphs(g),"Do not persist before the first battle");
            history.BeginCombat();
            Assert(history.RememberGlyphs(g),"A sample can be learned without any other assets");
            var bytes=history.Save();
            var other=ResourceHistory.Read(bytes);
            other.Start(new string('F',64),new ResourcePlan(),p=>true);
            Assert(other.Glyphs==null,"No reuse across hero or mod profiles");
            for(int i=0; i<ResourceHistory.MaxAge; i++) {
                var again=BeginHistory(bytes);
                Assert(again.Glyphs!=null && again.Glyphs.Age==i && again.Glyphs.Ids.SequenceEqual(new[]{17,42}),
                       "Roundtrip active trial age");
                again.BeginCombat();
                again.BeginCombat();
                bytes=again.Save();
            }
            Assert(BeginHistory(bytes).Glyphs==null,"Expired observations must be relearned");
        }

        private static void TestGlyphRows() {
            string key=new string('A',64);
            string prefix="[\"msdf1\",\""+key+"\",0,";
            string row="[\""+Lite+"\",20,1345,2,0]";
            foreach(var bad in new[]{"[]","[4,4]","[99,88]","[0,2]","[1,65536]","[5,null]","[true,2]",
                "[1,2,3,4,5,6,7]","[2,2.6]","[2,1e80]","[2,\"17\"]","null"}) {
                var json="{\""+TestKey()+"\":["+prefix+bad+"],"+row+"]}";
                var r=BeginHistory(Encoding.UTF8.GetBytes(json));
                Assert(r.Glyphs==null && Encoding.UTF8.GetString(r.Save()).Contains(Lite),"Ignore bad glyph data alone");
            }
            foreach(var v in new[]{prefix.Replace("msdf1","msdf2"),prefix.Replace(",0,",",-1,"),
                 prefix.Replace(",0,",",4,"), prefix.Replace(key,"file://unexpected")}) {
                using(var doc=JsonDocument.Parse(v+"[2,3]]"))
                    Assert(GlyphSample.Read(doc.RootElement)==null,"Only the current tag and bounded age are accepted");
            }
        }

        private static void TestGlyphPartialReuse() {
            string key=new string('A',64);
            var first=GlyphSample.Learn(key,new int[0],new[]{14,31,61,81,92});
            var h=BeginHistory(null);
            h.BeginCombat();
            h.RememberGlyphs(first);
            int[] installed={14,31,61};
            var diff=GlyphSample.Learn(key,installed,new[]{14,31,61,81,92});
            h=BeginHistory(h.Save());
            h.BeginCombat();
            h.RememberGlyphs(diff);
            var next=BeginHistory(h.Save());
            Assert(next.Glyphs.Age==1 && next.Glyphs.Ids.SequenceEqual(first.Ids),
                   "A partial hit is not evidence the other glyphs disappeared");
            next.BeginCombat();
            next.RememberGlyphs(GlyphSample.Learn(key,installed,new[]{14,31,61,99,100}));
            Assert(next.Glyphs.Age==2 && next.Glyphs.Ids.SequenceEqual(new[]{14,31,61,81,92,99}),
                   "Add a new observation without prolonging stale entries or exceeding capacity");
            next.RememberGlyphs(GlyphSample.Learn(new string('B',64),new int[0],new[]{4,5}));
            Assert(next.Glyphs.Age==0 && next.Glyphs.Ids.SequenceEqual(new[]{4,5}),"Never mix faces");
        }

        private static void TestGlyphBudget() {
            var g=GlyphSample.Learn(new string('C',64),new int[0],new[]{17,33});
            var h=BeginHistory(null);
            h.BeginCombat();
            Assert(h.RememberGlyphs(g),"Initial trial");
            h=BeginHistory(h.Save());
            h.BeginCombat();
            for(int i=0;i<ResourceHistory.MaxEntries;i++)h.Miss(SheetRoot+"item"+i+".png",50,1234);
            Assert(!h.RememberGlyphs(g),"A full set of textures always wins");
            byte[] bytes=h.Save();
            using(var doc=JsonDocument.Parse(bytes)) {
                Assert(doc.RootElement.EnumerateObject().Count()==1 &&
                    doc.RootElement.GetProperty(TestKey()).GetArrayLength()==ResourceHistory.MaxEntries &&
                    BeginHistory(bytes).Glyphs==null,"Old row count and unique hero profile");
            }
            var full=ResourceHistory.Read(null);
            for(int i=0;i<ResourceHistory.MaxProfiles;i++) {
                full.Start(new string((char)('A'+i),64),new ResourcePlan(),p=>true);
                full.BeginCombat();
                full.Miss(Lite,4,1900);
            }
            byte[] before=full.Save();
            full.Start(new string('1',64),new ResourcePlan(),p=>true);
            full.BeginCombat();
            Assert(!full.RememberGlyphs(g) && before.SequenceEqual(full.Save()),"No profile eviction");
        }
    }
}
