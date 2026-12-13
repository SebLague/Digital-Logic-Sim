using System;
using System.Linq;

namespace DLS.Simulation
{
    // Only pure regions with equal path lengths per output can enter the timed path.
    // The queue stores every transition, including a return to the current value.
    internal sealed class Region
    {
        readonly SimChip chip;
        readonly TruthTable table;
        readonly PureProgram fallback;
        readonly uint[][] values, history;
        readonly long[] due, changes;
        readonly uint[] visible, live;
        readonly int delay;
        readonly bool[][] pending;
        readonly int[] offsets;
        int first, count, cursor=-1;
        long start=-1, restored=-1;
        SnapshotReference replay;
        internal readonly bool Snapshot;

        internal Region(SimChip c,bool snapshot)
        {
            chip=c;
            table=c.Template.Table;
            Snapshot=snapshot;
            delay=snapshot ? table.delayTicks : 1;
            fallback=new PureProgram(c);
            int window=delay==1 ? 1 : table.historyTicks+1;
            changes=new long[window];
            history=Enumerable.Range(0,window).Select(_=>new uint[c.InputPins.Length]).ToArray();
            live=new uint[c.InputPins.Length];
            visible=new uint[c.OutputPins.Length];
            due=new long[delay+1];
            if(snapshot && table.outputDelays!=null)
            {
                offsets=table.outputDelays;
                pending=Enumerable.Range(0,due.Length).Select(_=>new bool[visible.Length]).ToArray();
            }
            values=Enumerable.Range(0,due.Length).Select(_=>new uint[c.OutputPins.Length]).ToArray();
        }

        void Push(long tick,uint[] data)
        {
            int pos=(first+count++)%due.Length;
            due[pos]=tick;
            for(int i=0;i<visible.Length;i++) values[pos][i]=data==null ? chip.OutputPins[i].State : data[i];
        }

        internal object Checkpoint() => new { delay,start,first,count,due,values,cursor,changes,history,pending };

        internal void Load(Newtonsoft.Json.Linq.JObject data)
        {
            if ((int)data["delay"]!=delay) throw new System.IO.InvalidDataException("Region timing changed");
            start=(long)data["start"];
            first=(int)data["first"];
            count=(int)data["count"];
            cursor=(int)data["cursor"];
            if(pending!=null) data["pending"].ToObject<bool[][]>().CopyTo(pending,0);
            data["due"].ToObject<long[]>().CopyTo(due,0);
            data["changes"].ToObject<long[]>().CopyTo(changes,0);
            data["values"].ToObject<uint[][]>().CopyTo(values,0);
            data["history"].ToObject<uint[][]>().CopyTo(history,0);
        }

        internal void Invalidate()
        {
            start=restored=cursor=-1;
            first=count=0;
            if(pending!=null)
            {
                Array.Clear(due,0,due.Length);
                foreach(var row in pending) Array.Clear(row,0,row.Length);
            }
        }

        // Each output has one fixed transport delay, so two writes to the
        // same output never share a deadline. Different outputs may coincide.
        void Schedule(long now,int delta,int pin,uint value)
        {
            if(now>long.MaxValue-delta) return;
            long tick=now+delta;
            int slot=(int)(tick%due.Length);
            due[slot]=tick;
            values[slot][pin]=value;
            pending[slot][pin]=true;
        }

        long Publish(long now)
        {
            int slot=(int)(now%due.Length);
            if(due[slot]==now)
            {
                for(int i=0;i<visible.Length;i++)
                    if(pending[slot][i])
                    {
                        chip.OutputPins[i].State=values[slot][i];
                        pending[slot][i]=false;
                    }
                due[slot]=0;
            }
            long next=-1;
            foreach(long tick in due) if(tick>now && (next<0 || tick<next)) next=tick;
            return next;
        }

        internal long Evaluate()
        {
            long now=Simulator.simulationFrame;
            bool changed=start<0;
            if(changed)
            {
                start=now;
                for(int i=0;i<delay-1 && now<=long.MaxValue-i;i++)
                {
                    if(pending==null) Push(now+i,table.startupEvents[i]);
                    else for(int pin=0;pin<visible.Length;pin++)
                        if(i<offsets[pin]-1) Schedule(now,i,pin,table.startupEvents[i][pin]);
                }
                // Source addresses of a single-driver pure network never change.
                for(int i=0;i<visible.Length;i++) visible[i]=chip.OutputPins[i].State;
                fallback.Run();
                for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=visible[i];
            }
            else for(int i=0;i<live.Length;i++) changed |= history[cursor][i]!=chip.InputPins[i].State;
            if(changed)
            {
                cursor=(cursor+1)%history.Length;
                changes[cursor]=now;
                for(int i=0;i<live.Length;i++) history[cursor][i]=chip.InputPins[i].State;
                for(int i=0;i<visible.Length;i++) visible[i]=chip.OutputPins[i].State;
                if(!Simulator.UseTables || !table.Apply(chip,Simulator.Direct)) fallback.Run();
                if(pending==null)
                {
                    if(now<=long.MaxValue-(delay-1)) Push(now+(delay-1),null);
                }
                else for(int i=0;i<visible.Length;i++) Schedule(now,offsets[i]-1,i,chip.OutputPins[i].State);
                for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=visible[i];
            }
            if(pending!=null) return Publish(now);
            if(count>0 && due[first]<=now)
            {
                for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=values[first][i];
                first=(first+1)%due.Length;
                count--;
            }
            return count>0 ? due[first] : -1;
        }

        static void Clear(SimChip c)
        {
            foreach(var p in c.InputPins) p.Reset(false);
            foreach(var p in c.OutputPins) p.Reset(false);
            foreach(var child in c.SubChips) Clear(child);
        }

        internal void Restore()
        {
            long now=Simulator.simulationFrame;
            if(start<0 || restored==now || delay==1 && restored>=changes[cursor]) return;
            restored=now;
            for(int i=0;i<live.Length;i++) live[i]=chip.InputPins[i].State;
            for(int i=0;i<visible.Length;i++) visible[i]=chip.OutputPins[i].State;
            if(delay>1)
            {
                replay ??= new SnapshotReference(chip);
                // Start with the cold Z slice. Hidden gates may contain results
                // from an earlier inspection or from the fallback interpreter.
                foreach(var child in chip.SubChips) Clear(child);
            }
            long from=delay==1 ? now : Math.Max(start,now-table.historyTicks+1);
            for(long tick=from;;tick++)
            {
                int at=cursor;
                while(changes[at]>tick) at=(at+changes.Length-1)%changes.Length;
                for(int i=0;i<live.Length;i++) chip.InputPins[i].State=history[at][i];
                if(delay==1) fallback.Run();
                else replay.Tick();
                if(tick==now) break;
            }
            for(int i=0;i<live.Length;i++) chip.InputPins[i].State=live[i];
            for(int i=0;i<visible.Length;i++) chip.OutputPins[i].State=visible[i];
        }
    }
}
