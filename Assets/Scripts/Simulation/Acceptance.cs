#if SIM_TEST || UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DLS.Game;
using DLS.Kernel;
using DLS.Description;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        sealed class Circuit
        {
            readonly List<PinDescription> inputs=new(), outputs=new();
            readonly List<SubChipDescription> chips=new();
            readonly List<WireDescription> wires=new();
            int id;
            public PinAddress Input(PinBitCount width=PinBitCount.Bit1)
            {
                inputs.Add(new PinDescription { ID=++id, BitCount=width });
                return new PinAddress(id,0);
            }
            public void Wire(PinAddress a,PinAddress b) => wires.Add(new WireDescription
            { SourcePinAddress=a, TargetPinAddress=b, ConnectedWireIndex=-1 });
            public PinAddress Gate(string name, params PinAddress[] args)
            {
                var d=library.GetChipDescription(name);
                chips.Add(new SubChipDescription { Name=name,ID=++id });
                for(int i=0;i<args.Length;i++) Wire(args[i],new PinAddress(id,d.InputPins[i].ID));
                return new PinAddress(id,d.OutputPins[0].ID);
            }
            public PinAddress Output(PinAddress source,PinBitCount width=PinBitCount.Bit1)
            {
                outputs.Add(new PinDescription{ ID=++id,BitCount=width });
                var address=new PinAddress(id,0);
                Wire(source,address);
                return address;
            }
            public ChipDescription Description(string name) => new ChipDescription
            {
                Name=name,InputPins=inputs.ToArray(),OutputPins=outputs.ToArray(),
                SubChips=chips.ToArray(),Wires=wires.ToArray(), Displays=Array.Empty<DisplayDescription>()
            };
        }

        static void LogicChecks()
        {
            using var log=new StreamWriter(folder+"/checks.txt") { AutoFlush=true };
            var audio=new SimAudio();
            var prefs=Serializer.DeserializeProjectDescription("{}");
            Check(prefs.DeterministicSeed==1 && prefs.RequestedSteps==1 && !prefs.ExperimentalPack64 &&
                prefs.Pace==0 && prefs.Propagation==0,"migration");
            log.WriteLine("Migration and Tree64 boundaries OK");
            Simulator.Model=PropagationModel.Snapshot;
            foreach(bool direct in new[]{true,false})
            foreach(bool lut in new[]{true,false})
            {
                Simulator.UseTables=lut;
                Simulator.Direct=direct;
                foreach(string name in new[]{"NOT","AND","OR","XOR","NOR","XNOR","NAND"})
                {
                    var circuit=new Circuit();
                    var a=circuit.Input();
                    var args=name=="NOT"? new[]{a} : new[]{a,circuit.Input()};
                    circuit.Output(circuit.Gate(name,args));
                    Simulator.Reset();
                    var root=Simulator.BuildSimChip(circuit.Description("misleading"),library);
                    for(int i=0;i<9;i++)
                    {
                        uint x=i%3==2?0xffff0000u:(uint)(i%3);
                        uint y=i/3==2?0xffff0000u:(uint)(i/3);
                        root.InputPins[0].State=x;
                        if(name!="NOT") root.InputPins[1].State=y;
                        Simulator.RunSimulationStep(root,Empty,audio);
                        uint bit=name switch
                        {
                            "AND"=>x&y, "OR"=>x|y, "XOR"=>x^y, "NAND"=>~(x&y),
                            "NOT"=>~x, "NOR"=>~(x|y), _=>~(x^y)
                        };
                        Check(root.OutputPins[0].State==(bit&1),name+" ternary "+i);
                    }
                }
            }
            Simulator.UseTables=Simulator.Direct=true;
            log.WriteLine("T01/T03 seven gates x 9 input pairs x 4 modes OK");
            Simulator.Reset();
            foreach(int n in new[]{0,1,2,3,8,15,16,17})
            {
                var circuit=new Circuit();
                var pins=Enumerable.Range(0,n).Select(_=>circuit.Input()).ToArray();
                circuit.Output(n==0 ? circuit.Gate("NOT") : circuit.Gate("NOT",pins[0]));
                var def=library.Compiler.Compile(circuit.Description("bit limit"),false);
                Check(n==17 ? def.Table==null && def.Children[0].Table!=null : def.Table?.rowCount==1<<n,"table width "+n);
            }
            log.WriteLine("T02 input width 0, 1, 2, 3, 8, 15, 16, 17 OK");
            foreach(var width in new[]{PinBitCount.Bit1,PinBitCount.Bit4,PinBitCount.Bit8})
            {
                var circuit=new Circuit();
                uint mask=(1u<<(int)width)-1;
                var sink=circuit.Output(circuit.Input(width),width);
                circuit.Wire(circuit.Input(width),sink);
                circuit.Wire(circuit.Input(width),sink);
                var d=circuit.Description("conflict");
                var denseRoot=Simulator.BuildSimChip(d,library);
                var densePlan=new SnapshotReference(denseRoot);
                var scheduled=Simulator.BuildSimChip(d,library);
                for(int t=1;t<214;t++)
                {
                    for(int k=0;k<3;k++)
                    {
                        uint z=(uint)(t+k)&mask;
                        denseRoot.InputPins[k].State=scheduled.InputPins[k].State=((uint)(t/4+k)&mask&~z)|(z<<16);
                    }
                    Simulator.RunSimulationStep(scheduled,Empty,audio);
                    var pcg=Simulator.Pcg;
                    Simulator.Pcg=Simulator.InitialPcg;
                    densePlan.Tick();
                    Check(pcg==Simulator.Pcg,"RNG conflict "+width);
                    Compare(denseRoot,scheduled,"conflict "+width,t);
                }
                Simulator.Reset();
            }
            log.WriteLine("T03/T07 three drivers, data/Z, source and RNG 1/4/8 bits OK");
            var shift=Simulator.BuildSimChip(library.GetChipDescription("LSHIFT-8"),library);
            shift.InputPins[0].State=0x81;
            Simulator.RunSimulationStep(shift,Empty,audio);
            Check((shift.OutputPins[0].State&0xff00ff)==0x10002,"LSHIFT-8");
            var pulse=new Circuit();
            var left=pulse.Gate("AND",pulse.Input(),pulse.Input());
            var right=pulse.Gate("AND",pulse.Input(),pulse.Input());
            pulse.Output(pulse.Gate("XOR",left,right));
            var desc=pulse.Description("two stages");
            Simulator.Reset();
            var pipeline=Simulator.BuildSimChip(desc,library);
            Check(pipeline.Template.Table.delayTicks==2,"delay");
            var denseChip=Simulator.BuildSimChip(desc,library);
            var dense=new SnapshotReference(denseChip);
            for(int t=1;t<=40;t++)
            {
                uint high=t==4 ? 1u : 0u;
                for(int i=0;i<4;i++) denseChip.InputPins[i].State=pipeline.InputPins[i].State=i<2?high:0;
                dense.Tick();
                Simulator.RunSimulationStep(pipeline,Empty,audio);
                if(t<=6 || t==40)
                {
                    Simulator.RestoreViews();
                    Simulator.RestoreViews();
                    Compare(denseChip,pipeline,"pulse",t);
                }
                if(t>=3) Check(pipeline.OutputPins[0].State==(t==5 ? 1 : 0),"short pulse "+t);
            }
            log.WriteLine("T04/T05/T14a LSHIFT-8, timed LUT, startup, pulse 0/1/0 and replay OK");
            Simulator.Reset();
            Simulator.Model=PropagationModel.SimpleDLS;
            foreach(bool burst in new[]{false,true})
            {
                Simulator.Burst=burst;
                var add=Simulator.BuildSimChip(library.GetChipDescription("ADDER-8"),library);
                for(int index=0;index<131072;index++)
                {
                    uint x=(uint)index&255, y=(uint)(index>>8)&255, carry=(uint)index>>16;
                    add.InputPins[0].State=x;
                    add.InputPins[1].State=y;
                    add.InputPins[2].State=carry;
                    Simulator.RunSimulationStep(add,Empty,audio);
                    Check(add.OutputPins[0].State==((x+y+carry)&255),"ADDER-8 "+index);
                }
                Simulator.Reset();
                Check(NativeLogic.Live==0,"native leak");
            }
            log.WriteLine("T02/T17 ADDER-8 131072 rows x managed/Burst OK");
            var ram=library.GetChipDescription("dev.RAM-8");
            var memory=Simulator.BuildSimChip(ram,library);
            var other=Simulator.BuildSimChip(ram,library);
            uint old=other.InternalState[0];
            for(uint i=0;i<256;i++)
            {
                memory.InputPins[0].State=i;
                memory.InputPins[1].State=i^255;
                memory.InputPins[2].State=1;
                memory.InputPins[3].State=0;
                memory.InputPins[4].State=0;
                Simulator.ProcessBuiltinChip(memory);
                memory.InputPins[4].State=1;
                Simulator.ProcessBuiltinChip(memory);
                memory.InputPins[1].State=i;
                Simulator.ProcessBuiltinChip(memory);
                Check(memory.OutputPins[0].State==(i^255),"RAM "+i);
            }
            memory.InputPins[4].State=0;
            Simulator.ProcessBuiltinChip(memory);
            memory.InputPins[3].State=memory.InputPins[4].State=1;
            Simulator.ProcessBuiltinChip(memory);
            Check(memory.InternalState.Take(256).All(v=>v==0) && other.InternalState[0]==old,"RAM reset");
            log.WriteLine("T13 DevRAM 256 addresses, hold, priority and isolation OK");
            var clock=Simulator.BuildSimChip(library.GetChipDescription("CLOCK"),library);
            Simulator.simulationFrame=int.MaxValue-2L;
            Simulator.stepsPerClockTransition=3;
            for(int i=0;i<12;i++)
            {
                Simulator.simulationFrame++;
                Simulator.ProcessBuiltinChip(clock);
                Check(clock.OutputPins[0].FirstBitHigh==((Simulator.simulationFrame/3&1)==0),"clock");
            }
            Simulator.stepsPerClockTransition=0;
            Simulator.ProcessBuiltinChip(clock);
            Check(!clock.OutputPins[0].FirstBitHigh,"clock zero");
            Simulator.simulationFrame=long.MaxValue;
            bool stopped=false;
            try { Simulator.RunSimulationStep(shift,Empty,audio); } catch(InvalidOperationException) { stopped=true; }
            Check(stopped,"long limit");
            Simulator.Reset();
            log.WriteLine("T16 int boundary, zero CLOCK and long stop OK");
            var word=new PackedWord{ Current=1UL<<63|1, Next=4, Values=3, Z=1UL<<63 };
            using var tree=new Tree64(new Tree64Layout(71));
            tree.Mark(70); tree.Mark(70);
            Check(tree.Take(tree.FirstChunk())==70 && tree.Empty,"group rank");
            Check(word.Nand(ulong.MaxValue,ulong.MaxValue,ulong.MaxValue)==(1UL<<63|1) &&
                word.Values==2 && word.Next==4 && word.Z==0,"active lanes");
            log.WriteLine("T12a rank 70, lanes 0/63, data and Z OK");
            var wide=new Circuit();
            for(int i=0;i<64;i++) wide.Output(wide.Gate("NAND",wide.Input(),wide.Input()));
            Simulator.Pack=true;
            var block=Simulator.BuildSimChip(wide.Description("wide"),library);
            for(int t=0;t<1000;t++)
            {
                for(int i=0;i<128;i++) block.InputPins[i].State=(uint)((t+i/2+i%3)%3==0 ? 0:1);
                Simulator.RunSimulationStep(block,Empty,audio);
                for(int j=0;j<64;j++)
                    Check(block.OutputPins[j].State==(1^(block.InputPins[2*j].State&block.InputPins[2*j+1].State)),"wide NAND");
            }
            log.WriteLine("64 NAND calibration "+LogicBlock.Profile);
            Simulator.Reset();
            Simulator.Pack=false;
        }

        static void RealTimeTrial()
        {
            var settings=new ProjectDescription { ProjectName="MainTest",Prefs_SimTargetStepsPerSecond=20000,
                Prefs_SimStepsPerClockTick=4, DeterministicSeed=1 };
            var project=new Project(settings,library) { audioState=new AudioState() };
            library.CacheDirectory=folder+"/cache";
            library.InvalidatePlans();
            var desc=library.GetChipDescription("ADDER-8");
            var dev=DevChipInstance.LoadFromDescriptionTest(desc,library).devChip;
            dev.SetSimChip(Simulator.BuildSimChip(desc,library));
            project.SetNewActiveDevChip(dev);
            var pins=dev.GetInputPins();
            var timer=Stopwatch.StartNew();
            int frames=0,missed=0;
            using var log=new StreamWriter(folder+"/realtime.csv") {AutoFlush=true};
            log.WriteLine("elapsed_s,tick,lag_s,publications,missed_60Hz");
            project.StartSimulation();
            try
            {
                int deadline=0;
                while(timer.Elapsed.TotalSeconds<60)
                {
                    Thread.Sleep(1);
                    int slot=(int)(timer.Elapsed.TotalSeconds*60);
                    if(slot<=deadline) continue;
                    lock(project.Boundary)
                    {
                        if(project.Diagnostic!=null) throw new Exception(project.Diagnostic);
                        missed+=slot-deadline-1;
                        frames++;
                        if(pins.Length>0) pins[0].Pin.PlayerInputState=(uint)(slot&255);
                        Simulator.RestoreViews();
                        dev.UpdateStateFromSim(dev.SimChip,false);
                        if(slot/60!=deadline/60) log.WriteLine($"{timer.Elapsed.TotalSeconds:F6},{Simulator.simulationFrame},{project.Lag:F6},{frames},{missed}");
                        deadline=slot;
                        Monitor.PulseAll(project.Boundary);
                    }
                }
            }
            finally { project.NotifyExit(); }
        }
    }
}
#endif
