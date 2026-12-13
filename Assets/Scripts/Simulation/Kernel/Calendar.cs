using System;
using Unity.Collections;

namespace DLS.Kernel
{
    // At most one wake-up per rank. Timed regions own their remaining queue.
    public sealed class Calendar : IDisposable
    {
        struct Entry
        {
            internal int Rank;
            internal long Tick;
            internal bool Before(Entry other) => Tick<other.Tick || Tick==other.Tick && Rank<other.Rank;
        }

        NativeArray<Entry> heap;
        NativeArray<int> position;
        int count;
        public static int Live { get; private set; }

        public Calendar(int capacity)
        {
            position=new NativeArray<int>(capacity,Allocator.Persistent);
            try { heap=new NativeArray<Entry>(checked(capacity+1),Allocator.Persistent); }
            catch { position.Dispose(); throw; }
            Live++;
        }

        public void Clear()
        {
            while(count>0) position[heap[count--].Rank]=0;
        }

        void Place(int i,Entry entry)
        {
            heap[i]=entry;
            position[entry.Rank]=i;
        }

        public void Schedule(int rank,long tick)
        {
            int i=position[rank];
            Entry item;
            if(tick<0)
            {
                if(i==0) return;
                position[rank]=0;
                item=heap[count--];
                if(i>count) return;
            }
            else
            {
                if(i==0) i=++count;
                else if(heap[i].Tick==tick) return;
                item=new Entry { Rank=rank,Tick=tick };
            }
            while(i>1 && item.Before(heap[i/2]))
            {
                Place(i,heap[i/2]);
                i/=2;
            }
            while(i<=count/2)
            {
                int j=2*i;
                if(j<count && heap[j+1].Before(heap[j])) j++;
                if(!heap[j].Before(item)) break;
                Place(i,heap[j]);
                i=j;
            }
            Place(i,item);
        }

        public void Wake(long tick,Tree64 current)
        {
            while(count>0 && heap[1].Tick<=tick)
            {
                int rank=heap[1].Rank;
                Schedule(rank,-1);
                current.Mark(rank);
            }
        }

        public void Dispose()
        {
            if(!heap.IsCreated) return;
            heap.Dispose();
            position.Dispose();
            Live--;
        }
    }
}
