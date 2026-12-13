using System;
using Unity.Mathematics;
using System.Runtime.CompilerServices;
using Unity.Collections;

namespace DLS.Kernel
{
    public sealed class Tree64Layout
    {
        public readonly int Count, Size;
        public readonly int[] Offsets, Lengths;
        public readonly ulong[] Tails;

        public Tree64Layout(int count)
        {
            if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
            Count = count;
            int levels = 0;
            for (int n = count; n > 0; n = (n-1)/64+1)
            {
                levels++;
                if (n<=64) break;
            }
            Offsets = new int[levels];
            Lengths = new int[levels];
            Tails = new ulong[levels];
            for (int i=0;i<levels;i++)
            {
                Offsets[i] = Size;
                Tails[i] = ulong.MaxValue >> (63 - ((count-1)&63));
                count = Lengths[i] = (count-1)/64 + 1;
                Size += count;
            }
        }
    }

    public sealed class Tree64 : IDisposable
    {
        public readonly Tree64Layout Layout;
        NativeArray<ulong> words;
        public static int Live { get; private set; }
        // In a one-level tree the single word is also the root. Keep it inline
        // so mark/take never cross a NativeArray boundary for a small plan.
        readonly bool single;
        ulong leafWord;
        public bool Empty => single ? leafWord==0 : words[words.Length-1]==0;

        public Tree64(Tree64Layout layout)
        {
            Layout = layout;
            single = layout.Count<=64;
            if(!single) words = new NativeArray<ulong>(layout.Size,Allocator.Persistent);
            Live++;
        }

        bool disposed;
        public void Dispose()
        {
            if(disposed) return;
            disposed=true;
            if(words.IsCreated) words.Dispose();
            Live--;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Mark(int rank)
        {
            if ((uint)rank >= Layout.Count) throw new ArgumentOutOfRangeException(nameof(rank));
            if(single) { leafWord |= 1UL<<rank; return; }
            MarkLevels(rank);
        }

        void MarkLevels(int rank)
        {
            int[] offsets = Layout.Offsets;
            for (int i=0;i<offsets.Length;i++)
            {
                int at = offsets[i]+(rank>>6);
                ulong old = words[at];
                words[at] = old | 1UL << (rank & 63);
                if (old != 0) break;
                rank >>= 6;
            }
        }

        public int FirstChunk()
        {
            if(single) return leafWord==0 ? -1 : 0;
            if (Empty) return -1;
            int index = 0;
            for (int level=Layout.Offsets.Length-1;level>0;level--)
                index = (index<<6) + math.tzcnt(words[Layout.Offsets[level]+index]);
            return index;
        }

        public bool Full(int chunk) => single ? leafWord==Layout.Tails[0] : words[chunk] ==
            (chunk == Layout.Lengths[0]-1 ? Layout.Tails[0] : ulong.MaxValue);

        public bool Pending(int chunk) => single ? leafWord!=0 : words[chunk] != 0;

        // When full, the caller advances sequentially. Changes to later bits are
        // idempotent and earlier ranks are directed to the next tree.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Take(int chunk, int sequential = -1)
        {
            if(!single) return TakeLevels(chunk,sequential);
            int index=sequential>=0 ? sequential : math.tzcnt(leafWord);
            leafWord &= leafWord-1;
            return index;
        }

        int TakeLevels(int chunk,int sequential)
        {
            ulong leaf = words[chunk];
            int bit = sequential >= 0 ? sequential : math.tzcnt(leaf);
            words[chunk] = leaf &= leaf-1;
            if (leaf == 0)
            {
                int child = chunk;
                for (int level=1;level<Layout.Offsets.Length;level++)
                {
                    int at = Layout.Offsets[level]+(child>>6);
                    ulong parent = words[at] & ~(1UL << (child&63));
                    words[at] = parent;
                    if (parent != 0) break;
                    child >>= 6;
                }
            }
            return (chunk<<6)+bit;
        }
    }
}
