using System;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Mathematics;

namespace DLS.Kernel
{
    public enum Logic : byte { Nand, Not, And, Or, Xor, Tri, ShiftRight, OrShift, Constant, Packed }

    public struct Instruction
    {
        public Logic Kind;
        public int A,B,Dest,Shift;
        public uint Mask;

        public uint Compute(uint a,uint b)
        {
            switch(Kind)
            {
                case Logic.Nand: return 1u ^ (a & b & 1u);
                case Logic.Not: return 1u ^ (a & 1u);
                case Logic.And: return a&b&1u;
                case Logic.Or: return (a|b)&1u;
                case Logic.Xor: return (a^b)&1u;
                case Logic.Tri: return (b&1)!=0 ? a : 0xffff0000;
                case Logic.ShiftRight: return (a>>Shift)&Mask;
                case Logic.OrShift: return a | ((b&Mask)<<Shift);
                default: return Mask;
            }
        }
    }

    public struct PackedWord
    {
        public ulong Values, Z, Current, Next;
        internal ulong PreviousA, PreviousB, Initialized;
        public ulong Nand(ulong a,ulong b,ulong valid) => Apply(Logic.Nand,a,b,valid);

        public ulong Apply(Logic kind,ulong a,ulong b,ulong valid)
        {
            ulong active=Current & valid;
            Current=0;
            ulong word=kind switch
            {
                Logic.And=>a&b,
                Logic.Or=>a|b,
                Logic.Xor=>a^b,
                Logic.Not=>~a,
                _=>~(a&b)
            };
            ulong result=((Values & ~active) | (word & active)) & valid;
            ulong changes=((Values^result) | Z) & active;
            Z &= ~active;
            Values=result;
            return changes;
        }
    }

    // Only pointers cross the Burst boundary. Managed and native paths share Evaluate.
    [BurstCompile]
    public sealed unsafe class NativeLogic : IDisposable
    {
        NativeArray<Instruction> code;
        NativeArray<uint> slots;
        NativeArray<PackedWord> groups;
        readonly int count;
        public static int Live { get; private set; }
        public bool BurstExecuted { get; private set; }
        public int GroupCount => groups.IsCreated ? groups.Length : 0;

        public NativeLogic(Instruction[] instructions,int signalCount,int groupCount)
        {
            if(signalCount<1 || groupCount<0) throw new ArgumentOutOfRangeException();
            count=instructions.Length;
            for(int i=0;i<count;i++)
            {
                var op=instructions[i];
                if(op.Kind==Logic.Packed)
                {
                    if((uint)op.A>=groupCount || op.B<2 || op.B>64 || op.B>count-i-1) throw new ArgumentException();
                    // Routes use positive word index + 1, negative slot index - 1
                    // for broadcast, or 0 for an explicit gather.
                    if(op.Shift>op.A || op.Shift < -signalCount || (int)op.Mask>op.A || (int)op.Mask < -signalCount)
                        throw new ArgumentException("Invalid packed operand");
                    var kind=instructions[i+1].Kind;
                    if(kind>Logic.Xor) throw new ArgumentException();
                    for(int j=1;j<=op.B;j++) if(instructions[i+j].Kind!=kind) throw new ArgumentException();
                }
                else if((uint)op.A>=signalCount || (uint)op.B>=signalCount || (uint)op.Dest>=signalCount ||
                    op.Kind>Logic.Constant || (uint)op.Shift>31) throw new ArgumentException();
            }
            try
            {
                slots=new NativeArray<uint>(signalCount,Allocator.Persistent);
                code=new NativeArray<Instruction>(instructions,Allocator.Persistent);
                if(groupCount>0) groups=new NativeArray<PackedWord>(groupCount,Allocator.Persistent);
                Live++;
            }
            catch { Release(); throw; }
        }

        public uint this[int index]
        {
            get => slots[index];
            set => slots[index]=value;
        }

        public void Run(bool burst)
        {
            if(!slots.IsCreated) throw new ObjectDisposedException(nameof(NativeLogic));
            var ops=(Instruction*)code.GetUnsafeReadOnlyPtr();
            var state=(uint*)slots.GetUnsafePtr();
            var words=groups.IsCreated ? (PackedWord*)groups.GetUnsafePtr() : null;
            if(burst) BurstExecuted=Dispatch(ops,count,state,words)!=0;
            else { Evaluate(ops,count,state,words); BurstExecuted=false; }
        }

        [BurstDiscard]
        static void Managed(ref int value) => value=0;

        [BurstCompile(CompileSynchronously=true)]
        static int Dispatch(Instruction* ops,int length,uint* state,PackedWord* words)
        {
            int native=1;
            Managed(ref native);
            Evaluate(ops,length,state,words);
            return native;
        }

        static ulong ReadWord(int route,uint* state,PackedWord* words)
        {
            if(route>0) return words[route-1].Values;
            if(route<0) return (state[-route-1]&1)!=0 ? ulong.MaxValue : 0;
            return 0;
        }

        static void Evaluate(Instruction* ops,int length,uint* state,PackedWord* words)
        {
            for(int i=0;i<length;i++)
            {
                var op=ops[i];
                if(op.Kind!=Logic.Packed)
                {
                    state[op.Dest]=op.Compute(state[op.A],state[op.B]);
                    continue;
                }
                ulong a=ReadWord(op.Shift,state,words),b=ReadWord((int)op.Mask,state,words);
                if(op.Shift==0 || op.Mask==0)
                for(int lane=0;lane<op.B;lane++)
                {
                    var item=ops[i+lane+1];
                    if(op.Shift==0) a |= (ulong)(state[item.A]&1)<<lane;
                    if(op.Mask==0) b |= (ulong)(state[item.B]&1)<<lane;
                }
                ref var group=ref words[op.A];
                ulong valid=ulong.MaxValue>>(64-op.B);
                group.Current=((a^group.PreviousA) | (b^group.PreviousB) | ~group.Initialized) & valid;
                group.PreviousA=a;
                group.PreviousB=b;
                group.Initialized=valid;
                if(group.Current==0) { i+=op.B; continue; }
                ulong changed=group.Apply(ops[i+1].Kind,a,b,valid);
                while(changed!=0)
                {
                    int bit=math.tzcnt(changed);
                    state[ops[i+1+bit].Dest]=(uint)(group.Values>>bit)&1;
                    changed &= changed-1;
                }
                i+=op.B;
            }
        }

        void Release()
        {
            if(groups.IsCreated) groups.Dispose();
            if(code.IsCreated) code.Dispose();
            if(slots.IsCreated) slots.Dispose();
        }

        public void Dispose()
        {
            if(!slots.IsCreated) return;
            Release();
            Live--;
        }
    }
}
