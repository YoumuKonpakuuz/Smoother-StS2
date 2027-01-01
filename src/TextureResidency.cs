using System;
using System.Collections.Generic;

namespace Sts2PerfCompatFix {
    // Main-thread ledger. Slots refer only to our extra native references.
    // Never evict while a fight is in progress and never evict the game's cache.
    internal sealed class TextureResidency {
        internal const int Capacity=32;
        private sealed class Item {
            internal string Path;
            internal ulong Id;
            internal int Bytes, Slot, Last, Reuses;
            internal bool Replaced;
        }
        private readonly Dictionary<string,Item> _paths = new Dictionary<string,Item>(Capacity,StringComparer.Ordinal);
        private readonly Item[] _slots=new Item[Capacity];
        private int _battle;
        internal int Bytes { get; private set; }
        internal int Reused { get; private set; }
        internal int Evicted { get; private set; }
        internal int Count { get { return _paths.Count; } }

        internal void Begin() { _battle++; }

        // Returns a slot for a newly retained texture, or -1 on a hit or refusal.
        internal int Observe(string path,ulong id,int width,int height) {
            Item item;
            if (_paths.TryGetValue(path,out item)) {
                if (item.Id!=id) item.Replaced=true;
                else {
                    if (item.Last!=_battle) item.Reuses++;
                    item.Last=_battle;
                    Reused++;
                }
                return -1;
            }
            int charge=CombatTextureReuse.Charge(width,height,Count,Bytes);
            if (charge==0) return -1;
            for (int i=0;i<_slots.Length;i++) {
                if (_slots[i]!=null) continue;
                item=new Item {Path=path,Id=id,Bytes=charge,Slot=i,Last=_battle};
                _paths.Add(path,item);
                _slots[i]=item;
                Bytes+=charge;
                return i;
            }
            return -1;
        }

        internal void End(Action<int> release) {
            bool pressure=Count>=24 || Bytes>=6*1024*1024;
            for (int n=0;n<4;n++) {
                Item victim=null;
                int best=-1;
                foreach (Item item in _slots) {
                    if (item==null) continue;
                    int age=_battle-item.Last;
                    int keep=item.Reuses!=0 ? (pressure ? 4:6) : (pressure ? 2:3);
                    if (!item.Replaced && age<keep) continue;
                    int rank=item.Replaced ? int.MaxValue : (age-keep)*16+item.Bytes/131072;
                    if (rank>best) { victim=item; best=rank; }
                }
                if (victim==null) break;
                release(victim.Slot);
                _paths.Remove(victim.Path);
                _slots[victim.Slot]=null;
                Bytes-=victim.Bytes;
                Evicted++;
            }
        }
    }
}
