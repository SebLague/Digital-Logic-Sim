using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using DLS.Game;
using DLS.Description;

namespace DLS.Simulation
{
    // Written at command boundaries, never by the inner tick loop. A checkpoint
    // contains the actual instance order, readiness and pending timed results.
    internal sealed class ReplayJournal
    {
        readonly List<string> records=new();
        long sequence, revision=-1;
        SimChip previous;
        int clock=-1;
        bool paused;
        ulong keys;
        uint[] values=Array.Empty<uint>();

        static object Pin(SimPin p) => new { p.ID,p.Width,p.State,p.latestSourceID,p.latestSourceParentChipID,
            p.numInputsReceivedThisFrame,p.lastUpdatedFrameIndex };

        static object State(SimChip c) => new
        {
            c.ID,c.CreationIndex,c.ChipType,c.numInputsReady,c.PulseDue,c.InternalState,
            inputs=c.InputPins.Select(Pin).ToArray(),outputs=c.OutputPins.Select(Pin).ToArray(),
            timed=c.Region?.Checkpoint(),children=c.SubChips.Select(State).ToArray()
        };

        static object Graph(SimChip c)
        {
            var sources=c.InputPins.Concat(c.SubChips.OrderBy(x=>x.CreationIndex).SelectMany(x=>x.OutputPins));
            return new
            {
                c.ID,c.ChipType,name=c.Template?.Source.Name,definition=c.Template?.Hash,
                ports=c.InputPins.Concat(c.OutputPins).Select(p=>new {p.isInput,p.ID,p.Width}).ToArray(),
                routes=sources.SelectMany(p=>p.ConnectedTargetPins.Select(q=>new[]{p.parentChip.ID,p.ID,q.parentChip.ID,q.ID})).ToArray(),
                children=c.SubChips.OrderBy(x=>x.CreationIndex).Select(Graph).ToArray()
            };
        }

        internal void Record(string command,object data)
        {
            records.Add(JsonConvert.SerializeObject(new { completed=Simulator.simulationFrame,order=sequence++,command,data }));
        }

        internal void Sample(SimChip root,DevPinInstance[] pins,ProjectDescription settings)
        {
            bool changed=previous!=root || revision!=Simulator.Revision;
            if(changed)
            {
                Simulator.RestoreViews();
                var graph=Graph(root);
                Record("checkpoint",new
                {
                    rules=ArtifactCache.Rules,algorithm="subtractive56+pcg32-v1",seed=Simulator.ActiveSeed,
                    rng=Simulator.rng,pcg=Simulator.Pcg,settings.Propagation,graphHash=ArtifactCache.Hash(graph),
                    graph,state=State(root),Simulator.needsOrderPass
                });
                previous=root;
                revision=Simulator.Revision;
                values=new uint[pins.Length];
            }
            bool input=changed || keys!=SimKeyboardHelper.Keys;
            for(int i=0;i<pins.Length;i++)
            {
                uint value=pins[i].Pin.PlayerInputState;
                input |= values[i]!=value;
                values[i]=value;
            }
            if(input)
            {
                keys=SimKeyboardHelper.Keys;
                Record("input",new {keys,ids=pins.Select(p=>p.ID).ToArray(),values});
            }
            if(changed || clock!=settings.Prefs_SimStepsPerClockTick || paused!=settings.Prefs_SimPaused)
            {
                clock=settings.Prefs_SimStepsPerClockTick;
                paused=settings.Prefs_SimPaused;
                Record("control",new {clock,paused});
            }
        }

        internal string Save(string directory)
        {
            Directory.CreateDirectory(directory);
            string path=Path.Combine(directory,Guid.NewGuid().ToString("N")+".jsonl");
            Record("boundary",new {Simulator.simulationFrame});
            File.WriteAllLines(path,records);
            return path;
        }
    }
}
