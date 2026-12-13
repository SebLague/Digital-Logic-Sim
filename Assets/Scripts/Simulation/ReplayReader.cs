using System;
using System.IO;
using System.Linq;
using DLS.Description;
using DLS.Game;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DLS.Simulation
{
    // Offline reader. Call only with the live project stopped, since Simulator
    // owns one set of clocks, audio and random streams.
    internal static class ReplayReader
    {
        static SimChip Build(JToken graph, JToken state,ChipLibrary library)
        {
            string name=(string)graph["name"];
            int id=(int)graph["ID"];
            if(name!=null)
            {
                var desc=library.GetChipDescription(name);
                var chip=Simulator.BuildSimChip(desc,library,id,state["InternalState"].ToObject<uint[]>());
                if(chip.Template.Hash!=(string)graph["definition"]) throw new InvalidDataException("Definition changed: "+name);
                return chip;
            }
            if(id!=-1) throw new InvalidDataException("Missing child definition");
            var root=new SimChip();
            foreach(var p in graph["ports"])
            {
                bool input=(bool)p["isInput"];
                root.AddPin(new SimPin((int)p["ID"],input,root,(int)p["Width"]),input);
            }
            foreach(var child in graph["children"])
                root.AddSubChip(Build(child,state["children"].Single(x=>(int)x["ID"]==(int)child["ID"]),library));
            PinAddress Address(int owner,int pin) => owner==-1 ? new PinAddress(pin,0) : new PinAddress(owner,pin);
            foreach(var w in graph["routes"])
                root.AddConnection(Address((int)w[0],(int)w[1]),Address((int)w[2],(int)w[3]));
            return root;
        }

        static void Load(SimChip c,JToken state,bool timers)
        {
            if(timers)
            {
                if(state["timed"] is JObject saved) c.Region?.Load(saved);
            }
            else
            {
                c.numInputsReady=(int)state["numInputsReady"];
                c.PulseDue=(long)state["PulseDue"];
                c.UpdateInternalState(state["InternalState"].ToObject<uint[]>());
                void Read(SimPin[] pins,JToken array)
                {
                    for(int i=0;i<pins.Length;i++)
                    {
                        var p=pins[i];
                        var obj=array[i];
                        if(p.ID!=(int)obj["ID"]) throw new InvalidDataException("Pin ID mismatch");
                        p.State=(uint)obj["State"];
                        p.latestSourceID=(int)obj["latestSourceID"];
                        p.latestSourceParentChipID=(int)obj["latestSourceParentChipID"];
                        p.lastUpdatedFrameIndex=(long)obj["lastUpdatedFrameIndex"];
                        p.numInputsReceivedThisFrame=(int)obj["numInputsReceivedThisFrame"];
                    }
                }
                Read(c.InputPins,state["inputs"]);
                Read(c.OutputPins,state["outputs"]);
                var original=c.SubChips.ToDictionary(child=>child.ID);
                for(int i=0;i<c.SubChips.Length;i++) c.SubChips[i]=original[(int)state["children"][i]["ID"]];
            }
            for(int i=0;i<c.SubChips.Length;i++) Load(c.SubChips[i],state["children"][i],timers);
        }

        internal static SimChip Play(string path,ChipLibrary library,Action<long,SimChip> onTick=null)
        {
            SimChip root=null;
            var audio=new SimAudio();
            long expected=0;
            foreach(string line in File.ReadLines(path))
            {
                using var reader=new JsonTextReader(new StringReader(line)){MaxDepth=512,DateParseHandling=DateParseHandling.None};
                var rec=JObject.Load(reader);
                if((long)rec["order"]!=expected++) throw new InvalidDataException("Journal sequence");
                long tick=(long)rec["completed"];
                var data=rec["data"];
                while(root!=null && Simulator.simulationFrame<tick)
                {
                    Simulator.RunSimulationStep(root,Array.Empty<DevPinInstance>(),audio);
                    onTick?.Invoke(Simulator.simulationFrame,root);
                }
                switch((string)rec["command"])
                {
                    case "checkpoint":
                        if((int)data["rules"]!=ArtifactCache.Rules || (string)data["algorithm"]!="subtractive56+pcg32-v1" ||
                            (string)data["graphHash"]!=ArtifactCache.Hash(data["graph"])) throw new InvalidDataException("Replay version/hash");
                        Simulator.Reset((int)data["seed"]);
                        Simulator.Model=(PropagationModel)(int)data["Propagation"];
                        root=Build(data["graph"],data["state"],library);
                        Load(root,data["state"],false);
                        Simulator.simulationFrame=tick;
                        Simulator.Prepare(root);
                        Load(root,data["state"],true);
                        Simulator.needsOrderPass=(bool)data["needsOrderPass"];
                        Simulator.Pcg=(uint)data["pcg"];
                        var rng=data["rng"];
                        Simulator.rng.i=(int)rng["i"];
                        Simulator.rng.j=(int)rng["j"];
                        Simulator.rng.draws=(long)rng["draws"];
                        rng["table"].ToObject<int[]>().CopyTo(Simulator.rng.table,0);
                        break;
                    case "input":
                        SimKeyboardHelper.Keys=(ulong)data["keys"];
                        int i=0;
                        foreach(int id in data["ids"].ToObject<int[]>())
                            root.GetSimPinFromAddress(new PinAddress(id,0)).State=(uint)data["values"][i++];
                        break;
                    case "control": Simulator.stepsPerClockTransition=(int)data["clock"]; break;
                }
            }
            Simulator.RestoreViews();
            return root;
        }
    }
}
