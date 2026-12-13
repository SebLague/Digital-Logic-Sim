using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DLS.Simulation
{
    // Dense interpreter used for differential testing, startup events and local replay.
    // The routing sweep latches every primitive input before any primitive is evaluated.
    internal sealed class SnapshotReference
    {
        readonly List<Action> routes=new();
        readonly List<Action> stages=new();
        readonly List<bool[]> conflicts=new();
        internal SnapshotReference(SimChip root)
        {
            var sources=new Dictionary<SimPin,List<SimPin>>();
            var pins=new List<SimPin>();
            var routed=new HashSet<SimChip>();
            var visiting=new HashSet<SimPin>();
            var done=new HashSet<SimPin>();
            void Source(SimPin pin)
            {
                foreach(var dest in pin.ConnectedTargetPins)
                {
                    if(!sources.TryGetValue(dest,out var list)) sources[dest]=list=new List<SimPin>();
                    list.Add(pin);
                }
            }
            void Visit(SimChip c)
            {
                pins.AddRange(c.InputPins);
                pins.AddRange(c.OutputPins);
                if (c!=root) foreach(var p in c.OutputPins) Source(p);
                if (c.Template?.Table?.directOp!=null)
                {
                    var program=new PureProgram(c);
                    stages.Add(program.Run);
                }
                else if(c.IsBuiltin)
                {
                    if(DefinitionCompiler.IsRoute(c.ChipType)) routed.Add(c);
                    else stages.Add(()=>Simulator.ProcessBuiltinChip(c));
                }
                else
                {
                    foreach(var p in c.InputPins) Source(p);
                    foreach(var child in c.SubChips) Visit(child);
                }
            }
            Visit(root);
            var emitted=new HashSet<SimChip>();
            var decisions=new Dictionary<SimPin,bool[]>();
            void Route(SimPin p)
            {
                if(done.Contains(p)) return;
                if(!visiting.Add(p)) throw new InvalidDataException("Zero-delay cycle at "+p.parentChip.ID+"/"+p.ID);
                if(sources.TryGetValue(p,out var list))
                {
                    foreach(var src in list) Route(src);
                    var choices=new bool[list.Count-1];
                    if(choices.Length>0) decisions.Add(p,choices);
                    routes.Add(()=>
                    {
                        p.Copy(list[0]);
                        for(int i=1;i<list.Count;i++) p.Resolve(list[i],choices[i-1]);
                    });
                }
                else if(!p.isInput && routed.Contains(p.parentChip))
                {
                    var owner=p.parentChip;
                    foreach(var input in owner.InputPins) Route(input);
                    if(emitted.Add(owner)) routes.Add(()=>Simulator.ProcessBuiltinChip(owner));
                }
                visiting.Remove(p);
                done.Add(p);
            }
            foreach(var pin in pins) Route(pin);
            // Random draws follow stable pin order, independent of route DFS.
            foreach(var pin in pins) if(decisions.TryGetValue(pin,out var choices)) conflicts.Add(choices);
        }

        public void Tick()
        {
            foreach(var choices in conflicts)
                for(int i=0;i<choices.Length;i++) choices[i]=Simulator.RandomBool();
            foreach(var route in routes) route();
            foreach(var stage in stages) stage();
            foreach(var route in routes) route();
        }

        internal static uint[][] Startup(SimChip chip,int delay)
        {
            var interpreter=new SnapshotReference(chip);
            var startup=new uint[delay-1][];
            for(int i=0;i<startup.Length;i++)
            {
                interpreter.Tick();
                startup[i]=chip.OutputPins.Select(x=>x.State).ToArray();
            }
            return startup;
        }
    }
}
