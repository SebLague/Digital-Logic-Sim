using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Linq;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Lower an acyclic, single-driver SimpleDLS block into shared signal slots.
    // Slot 0 is the full unconnected value. Only proven binary results can
    // bypass a double inversion, since NAND(Z,Z) is driven.
    internal sealed class LogicBlock : IDisposable
    {
        readonly NativeLogic program;
        readonly int[] outputs;
        readonly SimChip chip;
        readonly PureProgram view;
        readonly uint[] inputs;
        bool pending;
        internal static string Profile;
        internal static bool RanBurst;
        internal bool Packed => program.GroupCount>0;
        internal static bool Simplify=true,Fold=true,Cse=true;

        public LogicBlock(SimChip root)
        {
            chip=root;
            view=new PureProgram(root);
            var slots=new Dictionary<SimPin,int>();
            var ops=new List<Instruction>();
            var binary=new HashSet<int>{1,2};
            var expressions=new Dictionary<(Logic,int,int,int,uint),int>();
            var inverses=new Dictionary<int,int>();
            int size=3;
            int Slot(SimPin p) => slots.TryGetValue(p,out int i) ? i : 0;
            int Emit(Logic kind,int a,int b=0,int shift=0,uint mask=0)
            {
                if(kind==Logic.Nand)
                {
                    if(Fold && (a<=1 || b<=1)) return 2;
                    if(Fold && a==2 && b==2) return 1;
                    if(a>b) (a,b)=(b,a);
                    if(Simplify && (a==b || a==2))
                    {
                        if(inverses.TryGetValue(b,out int inv) && binary.Contains(inv)) return inv;
                        kind=Logic.Not;
                        a=b;
                        b=0;
                    }
                }
                var key=(kind,a,b,shift,mask);
                if(Cse && expressions.TryGetValue(key,out int shared)) return shared;
                int dest=size++;
                ops.Add(new Instruction { Kind=kind,A=a,B=b,Shift=shift,Mask=mask,Dest=dest });
                if(kind==Logic.Not) inverses[dest]=a;
                if(kind<=Logic.Xor) binary.Add(dest);
                expressions[key]=dest;
                return dest;
            }
            inputs=new uint[root.InputPins.Length];
            foreach(var p in root.InputPins) slots[p]=size++;
            foreach(var entry in new PureProgram(root,true).Code)
            {
                var c=entry.chip;
                if(c!=null)
                {
                    var read=c.InputPins;
                    var write=c.OutputPins;
                    int a=Slot(read[0]);
                    switch(c.ChipType)
                    {
                        case ChipType.Custom:
                            var kind=c.Template.Table.directOp switch
                            {
                                "AND"=>Logic.And, "OR"=>Logic.Or, "XOR"=>Logic.Xor,
                                "NOT"=>Logic.Not, "NAND"=>Logic.Nand,
                                _=>throw new InvalidOperationException("Unsupported basic operation")
                            };
                            slots[write[0]]=Emit(kind,a,read.Length==1 ? 0 : Slot(read[1]));
                            break;
                        case ChipType.Nand: slots[write[0]]=Emit(Logic.Nand,a,Slot(read[1])); break;
                        case ChipType.TriStateBuffer: slots[write[0]]=Emit(Logic.Tri,a,Slot(read[1])); break;
                        case ChipType.Split_4To1Bit:
                        case ChipType.Split_8To1Bit:
                        case ChipType.Split_8To4Bit:
                            for(int i=0;i<write.Length;i++)
                            {
                                int width=write[i].Width;
                                slots[write[i]]=Emit(Logic.ShiftRight,a,0,width*(write.Length-1-i),((1u<<width)-1)*65537u);
                            }
                            break;
                        case ChipType.Merge_1To4Bit:
                        case ChipType.Merge_1To8Bit:
                        case ChipType.Merge_4To8Bit:
                            int result=1;
                            for(int i=0;i<read.Length;i++)
                            {
                                int w=read[i].Width;
                                uint bits=w==1 ? 0x10001u : i==0 ? 0xf0fffu : 0xfffffu;
                                result=Emit(Logic.OrShift,result,Slot(read[i]),(read.Length-1-i)*w,bits);
                            }
                            slots[write[0]]=result;
                            break;
                        default:
                            if(write.Length>0) slots[write[0]]=a;
                            break;
                    }
                }
                foreach(var p in entry.send)
                    foreach(var target in p.ConnectedTargetPins) slots[target]=Slot(p);
            }
            outputs=root.OutputPins.Select(Slot).ToArray();
            var scalar=ops.ToArray();
            program=Simulator.Pack ? SelectProgram(scalar,size,inputs.Length,root.Template) : new NativeLogic(scalar,size,0);
            program[0]=0xffff0000;
            program[2]=1;
        }

        static NativeLogic SelectProgram(Instruction[] scalar,int size,int inputs,Definition template)
        {
            // All lanes must read slots defined before the group.
            var candidate=new List<Instruction>();
            int groups=0;
            var wordStart=new Dictionary<int,(int word,int lanes)>();
            int Route(int start,int count,bool first)
            {
                int Slot(int lane) => first ? scalar[start+lane].A : scalar[start+lane].B;
                int source=Slot(0);
                bool shared=true;
                bool direct=wordStart.TryGetValue(source,out var previous) && previous.lanes>=count;
                for(int i=1;i<count && (shared || direct);i++)
                {
                    shared &= Slot(i)==source;
                    direct &= Slot(i)==source+i;
                }
                return shared ? -source-1 : direct ? previous.word+1 : 0;
            }
            for(int i=0;i<scalar.Length;)
            {
                int lanes=0;
                while(i+lanes<scalar.Length && lanes<64)
                {
                    var op=scalar[i+lanes];
                    if(op.Kind>Logic.Xor || op.Kind!=scalar[i].Kind || op.A>=scalar[i].Dest || op.B>=scalar[i].Dest) break;
                    lanes++;
                }
                if(lanes>=8)
                {
                    int a=Route(i,lanes,true), b=Route(i,lanes,false);
                    wordStart[scalar[i].Dest]=(groups,lanes);
                    candidate.Add(new Instruction { Kind=Logic.Packed,A=groups++,B=lanes,Shift=a,Mask=unchecked((uint)b) });
                }
                for(int j=0;j<Math.Max(1,lanes);j++) candidate.Add(scalar[i++]);
            }
            if(groups==0)
            {
                Profile="scalar: no independent logic group";
                return new NativeLogic(scalar,size,0);
            }
            var packed=candidate.ToArray();
            var profile=(Simulator.Burst,Simplify,Fold,Cse);
            if(template.Profiles!=null && template.Profiles.TryGetValue(profile,out bool accepted))
                return accepted ? new NativeLogic(packed,size,groups) : new NativeLogic(scalar,size,0);
            long[] measurements=null;
            bool cached=template.Storage?.RestoreProfile(template,packed,size,out measurements)==true;
            bool use=true;
            int[] rates={1,10,50,100};
            if(!cached)
            {
                using var baseline=new NativeLogic(scalar,size,0);
                using var trial=new NativeLogic(packed,size,groups);
                measurements=new long[16];
                int index=0;
                foreach(int activity in rates)
                {
                    long[] a=Sample(baseline,inputs,activity);
                    long[] b=Sample(trial,inputs,activity);
                    measurements[index++]=a[50];
                    measurements[index++]=b[50];
                    measurements[index++]=a[95];
                    measurements[index++]=b[95];
                    for(int i=0;i<size;i++) if(baseline[i]!=trial[i]) use=false;
                }
                if(use) template.Storage?.Link(template,template.SourceHash,packed,size,measurements);
            }
            string details=cached ? " cached" : "";
            for(int j=0;j<rates.Length;j++)
            {
                long a=measurements[j*4], b=measurements[j*4+1];
                long p=measurements[j*4+2], q=measurements[j*4+3];
                use &= b<=a*.9 && q<=p*1.05;
                details+=$" {rates[j]}% p50 {a}/{b} p95 {p}/{q}";
            }
            Profile=(use?"packed":"scalar")+details;
            template.Profiles ??= new Dictionary<(bool,bool,bool,bool),bool>();
            template.Profiles[profile]=use;
            return use ? new NativeLogic(packed,size,groups) : new NativeLogic(scalar,size,0);
        }

        static long[] Sample(NativeLogic block,int inputs,int rate)
        {
            var times=new long[101];
            block[0]=0xffff0000;
            block[2]=1;
            block.Run(Simulator.Burst);
            for(int i=0;i<times.Length;i++)
            {
                long start=Stopwatch.GetTimestamp();
                for(int k=0;k<16;k++)
                {
                    for(int j=0;j<inputs;j++) if((j+i*16+k)%100<rate) block[j+3]^=1;
                    block.Run(Simulator.Burst);
                }
                times[i]=Stopwatch.GetTimestamp()-start;
            }
            Array.Sort(times);
            return times;
        }

        public void Evaluate()
        {
            for(int i=0;i<inputs.Length;i++) program[i+3]=inputs[i]=chip.InputPins[i].State;
            program.Run(Simulator.Burst);
            RanBurst |= program.BurstExecuted;
            for(int i=0;i<outputs.Length;i++) chip.OutputPins[i].State=program[outputs[i]];
            pending=true;
        }

        public void Invalidate() => pending=false;

        public void Restore()
        {
            if(!pending) return;
            for(int i=0;i<inputs.Length;i++) (chip.InputPins[i].State,inputs[i])=(inputs[i],chip.InputPins[i].State);
            view.Run();
            for(int i=0;i<inputs.Length;i++) (chip.InputPins[i].State,inputs[i])=(inputs[i],chip.InputPins[i].State);
            pending=false;
        }

        public void Dispose() => program.Dispose();
    }
}
