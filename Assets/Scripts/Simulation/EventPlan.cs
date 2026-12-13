using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Kernel;

namespace DLS.Simulation
{
    // Each operation owns its writes. Wires are linked once, including the entry
    // and exit points where SimpleDLS may observe a late value.
    internal sealed class EventPlan : IDisposable
    {
        sealed class Op
        {
            internal SimChip Chip;
            internal SimPin[] Read, Write;
            internal bool Stage, Boundary;
            internal int Rank, Degree, Level;
            internal Region Region;
            internal LogicBlock Native;
            internal SimPin Resolve;
            internal bool[] Choices;

        }

        readonly SimChip root;
        readonly bool snapshot;
        Op[] code, spare;
        readonly Op[] recurrent, clocks, commits, keys, pulses;
        readonly Calendar calendar;
        ulong lastKeys;
        readonly Region[] regions;
        readonly List<LogicBlock> native=new();
        readonly uint[] external;
        readonly List<Op> conflicts = new();
        int commitCount, period = -1;
        Tree64 current,next;

        public long Executed, Partial, Full, Links;
        public int Count => code.Length;
        public bool Packed => native.Any(block=>block.Packed);
        public EventPlan(SimChip root, bool snapshot)
        {
            this.root=root;
            this.snapshot=snapshot;
            var ops=new List<Op>();
            var pins=new List<SimPin>();
            var inputs=new Dictionary<SimPin,List<SimPin>>();
            var blocks=new List<Region>();
            void Add(SimChip c, SimPin[] read,SimPin[] write,bool stage=false,bool boundary=false,Region region=null)
            {
                var op=new Op { Chip=c,Read=read,Write=write,Stage=stage,Boundary=boundary,Region=region };
                if(!boundary) c.Entry=ops.Count;
                foreach(var p in read) p.Consumer=ops.Count;
                foreach(var p in write) p.Sent=false;
                ops.Add(op);
            }
            void Send(SimPin p)
            {
                foreach(var target in p.ConnectedTargetPins)
                {
                    if(target.numInputConnections<=1) continue;
                    if(!inputs.TryGetValue(target,out var list)) inputs[target]=list=new List<SimPin>();
                    list.Add(p);
                }
            }
            void Emit(SimChip c)
            {
                pins.AddRange(c.InputPins);
                pins.AddRange(c.OutputPins);
                if(c!=root) foreach(var p in c.OutputPins) Send(p);
                var table=c.Template?.Table;
                bool use=table!=null && (snapshot ? table.directOp!=null || Simulator.UseTables && table.delayTicks>1 : Simulator.UseTables);
                if(use)
                {
                    var r=c.Region;
                    if(r==null || r.Snapshot!=snapshot) r=c.Region=new Region(c,snapshot);
                    blocks.Add(r);
                    Add(c,c.InputPins,c.OutputPins,true,false,r);
                    return;
                }
                if(!snapshot && Simulator.Native && !c.IsBuiltin && c.Template?.Pure==true && !c.Template.Route &&
                    c.InputPins.Length>0 && (c==root || c.Template.Table==null && c.Template.Children.Length>=8))
                {
                    Add(c,c.InputPins,c.OutputPins,true);
                    var logic=new LogicBlock(c);
                    native.Add(logic);
                    ops[ops.Count-1].Native=logic;
                    return;
                }
                if(c.IsBuiltin)
                {
                    Add(c,c.InputPins,c.OutputPins,!DefinitionCompiler.IsRoute(c.ChipType));
                    return;
                }
                foreach(var p in c.InputPins) Send(p);
                c.Entry=ops.Count;
                Add(c,c.InputPins,c.InputPins,false,true);
                for(int i=0;i<c.SubChips.Length;i++) Emit(c.SubChips[snapshot ? i : c.SubChips.Length-i-1]);
                c.Exit=ops.Count;
                Add(c,c.OutputPins,c.OutputPins,false,true);
            }
            try { Emit(root); }
            catch { Dispose(); throw; }
            regions=blocks.ToArray();
            foreach(var op in ops)
                foreach(var p in op.Write) p.DrivesConflict=!snapshot && p.ConnectedTargetPins.Any(x=>x.numInputConnections>1);
            if(snapshot)
            {
                foreach(var pin in pins)
                {
                    if(!inputs.TryGetValue(pin,out var sources)) continue;
                    var resolve=new Op { Resolve=pin,Read=sources.ToArray(),Write=new[]{pin},Choices=new bool[sources.Count-1] };
                    conflicts.Add(resolve);
                    pin.Resolver=ops.Count;
                    ops.Add(resolve);
                }
                SortRoutes(ops);
            }
            code=ops.ToArray();
            if(!snapshot) spare=new Op[code.Length];
            for(int i=0;i<code.Length;i++)
            {
                Op op=code[i];
                op.Rank=i;
                if(op.Resolve!=null) op.Resolve.Resolver=i;
                else foreach(var p in op.Read) p.Consumer=i;
            }
            recurrent=code.Where(o=>o.Chip?.ChipType==ChipType.Buzzer || o.Write.Any(p=>p.DrivesConflict)).ToArray();
            keys=code.Where(o=>o.Chip?.ChipType==ChipType.Key).ToArray();
            pulses=code.Where(o=>o.Chip?.ChipType==ChipType.Pulse).ToArray();
            clocks=code.Where(o=>o.Chip?.ChipType==ChipType.Clock).ToArray();
            commits=new Op[code.Length];
            external=new uint[root.InputPins.Length];
            var layout=new Tree64Layout(code.Length);
            try
            {
                current=new Tree64(layout);
                next=new Tree64(layout);
                calendar=new Calendar(code.Length);
            }
            catch { Dispose(); throw; }
            for(int i=0;i<code.Length;i++) current.Mark(i);
        }

        // Primitive outputs cut feedback. Sorting only the zero-delay portion
        // rejects ambiguous wire loops without rejecting a latch.
        static void SortRoutes(List<Op> ops)
        {
            var ready=new Queue<Op>();
            var sorted=new List<Op>();
            void Edges(Op op, Action<Op> visit)
            {
                if(op.Resolve!=null) { visit(ops[op.Resolve.Consumer]); return; }
                foreach(var pin in op.Write)
                    foreach(var dest in pin.ConnectedTargetPins)
                        visit(ops[dest.numInputConnections>1 ? dest.Resolver : dest.Consumer]);
            }
            foreach(var op in ops) if(!op.Stage) Edges(op,c=>c.Degree++);
            foreach(var op in ops) if(!op.Stage && op.Degree==0) ready.Enqueue(op);
            while(ready.Count>0)
            {
                var op=ready.Dequeue();
                sorted.Add(op);
                Edges(op,c=>
                {
                    c.Level=Math.Max(c.Level,op.Level+1);
                    if(--c.Degree==0 && !c.Stage) ready.Enqueue(c);
                });
            }
            sorted.AddRange(ops.Where(x=>x.Stage));
            if(sorted.Count!=ops.Count) throw new InvalidDataException("Ambiguous zero-delay routing loop");
            ops.Clear();
            ops.AddRange(sorted);
        }

        internal void Refresh()
        {
            for(int i=0;i<code.Length;i++) current.Mark(i);
        }

        int position;
        void Reindex(SimChip c)
        {
            Op op=code[c.Entry];
            c.Entry=position;
            spare[position++]=op;
            if(!op.Boundary) return;
            for(int i=c.SubChips.Length-1;i>=0;i--) Reindex(c.SubChips[i]);
            spare[position]=code[c.Exit];
            c.Exit=position++;
        }

        internal void AfterOrderPass()
        {
            position=0;
            Reindex(root);
            (code,spare)=(spare,code);
            for(int i=0;i<code.Length;i++)
            {
                var op=code[i];
                op.Rank=i;
                foreach(var p in op.Read) p.Consumer=i;
                foreach(var p in op.Write) p.Sent=false;
                op.Region?.Invalidate();
                op.Native?.Invalidate();
                current.Mark(i);
            }
            calendar.Clear();
        }

        public void Tick()
        {
            for(int i=0;i<external.Length;i++)
            {
                var p=root.InputPins[i];
                if(external[i]==p.State) continue;
                external[i]=p.State;
                current.Mark(p.Consumer);
            }
            if(lastKeys!=SimKeyboardHelper.Keys)
            {
                lastKeys=SimKeyboardHelper.Keys;
                foreach(var op in keys) current.Mark(op.Rank);
            }
            if(period!=Simulator.stepsPerClockTransition)
            {
                period=Simulator.stepsPerClockTransition;
                foreach(var op in clocks) current.Mark(op.Rank);
            }
            calendar.Wake(Simulator.simulationFrame,current);
            foreach(var op in recurrent) current.Mark(op.Rank);
            foreach(var op in conflicts)
            {
                for(int i=0;i<op.Choices.Length;i++) op.Choices[i]=Simulator.RandomBool();
                current.Mark(op.Rank);
            }
            Drain(false);
            if(snapshot)
            {
                for(int i=0;i<commitCount;i++) Forward(commits[i],true);
                commitCount=0;
                Drain(true);
            }
            (current,next)=(next,current);
        }

        void Drain(bool publishing)
        {
            while(!current.Empty)
            {
                int chunk=current.FirstChunk();
                bool full=current.Full(chunk);
                if(full) Full++; else Partial++;
                int bit=0;
                do
                {
                    Op op=code[current.Take(chunk,full ? bit++ : -1)];
                    Executed++;
                    if(op.Resolve!=null)
                    {
                        var target=op.Resolve;
                        uint old=target.State;
                        target.Copy(op.Read[0]);
                        for(int i=1;i<op.Read.Length;i++) target.Resolve(op.Read[i],op.Choices[i-1]);
                        if(target.State!=old) Mark(target.Consumer,op.Rank,publishing);
                        continue;
                    }
                    if(!op.Boundary)
                    {
                        if(op.Native!=null) op.Native.Evaluate();
                        else if(op.Region!=null)
                            calendar.Schedule(op.Rank,op.Region.Evaluate());
                        else
                        {
                            Simulator.ProcessBuiltinChip(op.Chip);
                            if(op.Chip.ChipType==ChipType.Pulse)
                                calendar.Schedule(op.Rank,op.Chip.PulseDue);
                            if(op.Chip.ChipType==ChipType.Clock)
                            {
                                long now=Simulator.simulationFrame;
                                long delta=period>0 ? period-now%period : long.MaxValue;
                                calendar.Schedule(op.Rank,period<=0 || now>long.MaxValue-delta ? -1 : now+delta);
                            }
                        }
                    }
                    if(snapshot && op.Stage) commits[commitCount++]=op;
                    else Forward(op,publishing);
                } while(current.Pending(chunk));
            }
        }

        void Mark(int target,int source,bool publishing)
        {
            bool defer=snapshot ? publishing && code[target].Stage : target<=source;
            (defer ? next : current).Mark(target);
        }

        void Forward(Op op,bool publishing)
        {
            foreach(var pin in op.Write)
            {
                if(!pin.DrivesConflict && pin.Sent && pin.SentValue==pin.State) continue;
                pin.Sent=true;
                pin.SentValue=pin.State;
                foreach(var p in pin.ConnectedTargetPins)
                {
                    Links++;
                    if(p.numInputConnections>1)
                    {
                        if(snapshot) Mark(p.Resolver,op.Rank,publishing);
                        else
                        {
                            uint old=p.State;
                            p.ReceiveInput(pin,false);
                            if(old!=p.State) Mark(p.Consumer,op.Rank,false);
                        }
                    }
                    else
                    {
                        uint old=p.State;
                        p.Copy(pin);
                        if(old!=p.State) Mark(p.Consumer,op.Rank,publishing);
                    }
                }
            }
        }

        internal void RestoreVisible(SimChip c)
        {
            if(c.Entry>=0 && c.Entry<code.Length && code[c.Entry].Chip==c) code[c.Entry].Native?.Restore();
            c.Region?.Restore();
        }

        internal void RestoreViews()
        {
            foreach(var op in pulses)
                if(op.Chip.PulseDue>=0) op.Chip.InternalState[1]=(uint)Math.Max(0,op.Chip.PulseDue-Simulator.simulationFrame-1);
            foreach(var region in regions) region.Restore();
            foreach(var block in native) block.Restore();
        }
        public void Dispose()
        {
            calendar?.Dispose();
            current?.Dispose();
            next?.Dispose();
            foreach(var block in native) block.Dispose();
        }
    }
}
