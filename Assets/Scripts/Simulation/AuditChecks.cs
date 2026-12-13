#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void AuditChecks()
        {
            Simulator.Model=PropagationModel.SimpleDLS;
            Simulator.Pack=Simulator.ForceFull=false;
            Simulator.UseTables=Simulator.Native=Simulator.Burst=true;
            Simulator.stepsPerClockTransition=4;
            var audio=new SimAudio();
            var circuit=new Circuit();
            var a=circuit.Input();
            var b=circuit.Input();
            var z=circuit.Gate("3-STATE BUFFER",a,b);
            var inverted=circuit.Gate("NAND",z,z);
            circuit.Output(circuit.Gate("NAND",inverted,inverted));
            circuit.Output(circuit.Gate("NAND",z,z));
            circuit.Output(circuit.Gate("NAND",a));
            circuit.Output(circuit.Gate("NAND",a,b));
            circuit.Output(circuit.Gate("NAND",b,a));
            var desc=circuit.Description("rules");
            using var log=new StreamWriter(folder+"/audit.txt"){AutoFlush=true};
            Simulator.UseTables=false;
            for(int passes=0;passes<8;passes++)
            {
                Simulator.Reset();
                LogicBlock.Simplify=(passes&1)!=0;
                LogicBlock.Fold=(passes&2)!=0;
                LogicBlock.Cse=(passes&4)!=0;
                var root=Simulator.BuildSimChip(desc,library);
                for(int n=0;n<18;n++)
                {
                    uint x=root.InputPins[0].State=n%3==2 ? 0xffff0000u : (uint)n%3;
                    uint y=root.InputPins[1].State=n/3%3==2 ? 0xffff0000u : (uint)n/3%3;
                    uint value=x&y&1;
                    Simulator.RunSimulationStep(root,Empty,audio);
                    Check(root.OutputPins.Select(p=>p.State).SequenceEqual(new uint[]{value,value^1,1,value^1,value^1}),"rules "+passes+"/"+n);
                }
            }
            Simulator.UseTables=true;
            log.WriteLine("T03/T18 8 combinations of simplify, constant folding and CSE, ternary pairs and disconnected input OK");
            Simulator.Pack=true;
            foreach(string gate in new[]{"AND","OR","XOR","NOT","NAND"})
            {
                var layer=new Circuit();
                var x=Enumerable.Range(0,64).Select(_=>layer.Input()).ToArray();
                var y=Enumerable.Range(0,64).Select(_=>layer.Input()).ToArray();
                for(int i=0;i<64;i++) layer.Output(gate=="NOT" ? layer.Gate(gate,x[i]) : layer.Gate(gate,x[i],y[i]));
                var synthetic=layer.Description("Test64-"+gate);
                library.NotifyChipSaved(synthetic);
                for(int repeat=0;repeat<2;repeat++)
                {
                    Simulator.Reset();
                    library.InvalidatePlans();
                    var node=Simulator.BuildSimChip(synthetic,library);
                    for(int t=0;t<16;t++)
                    {
                        for(int j=0;j<128;j++) node.InputPins[j].State=(t+j)%3==0 ? 0xffff0000u : (uint)((t+j/3)&1);
                        Simulator.RunSimulationStep(node,Empty,audio);
                        for(int j=0;j<64;j++)
                        {
                            uint u=node.InputPins[j].State, v=node.InputPins[j+64].State;
                            uint bit=gate switch
                            {
                                "NOT"=>~u, "AND"=>u&v, "OR"=>u|v, "XOR"=>u^v, _=>~(u&v)
                            };
                            Check(node.OutputPins[j].State==(bit&1),"packed "+gate);
                        }
                    }
                    log.WriteLine($"T12 {gate} {repeat} {LogicBlock.Profile}");
                    if(repeat==1) Check(LogicBlock.Profile.Contains("cached"),"missing cached profile "+gate);
                }
                library.RemoveChip(synthetic.Name);
            }
            Simulator.Pack=false;
            library.InvalidatePlans();
            var buses=new Circuit();
            var left=buses.Gate("8-1BIT",buses.Input(PinBitCount.Bit8));
            var right=buses.Gate("8-1BIT",buses.Input(PinBitCount.Bit8));
            buses.Output(buses.Gate("AND",left,right));
            var lookup=library.Compiler.Compile(buses.Description("two bytes"),false).Table;
            Check(lookup.rowCount==65536,"two bytes");
            for(int i=0;i<65536;i++) Check(((lookup.values[i/8]>>(i%8))&1)==((i&0x8080)==0x8080 ? 1:0),"bus row "+i);
            log.WriteLine("T02 two 8-bit inputs, all 65536 LUT rows OK");
            var reg=library.GetChipDescription("REG-8");
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            {
                Simulator.Model=model;
                var expected=new ulong[1200];
                foreach(int fps in new[]{30,60,144})
                foreach(int limit in new[]{1,256})
                {
                    Simulator.Reset();
                    var root=Simulator.BuildSimChip(reg,library);
                    var budget=new TickBudget();
                    int tick=0;
                    for(int frame=1;frame<=fps;frame++)
                    {
                        budget.Request(frame*expected.Length/fps-tick);
                        while(budget.Remaining>0)
                        {
                            int batch=budget.Poll(SimulationPace.Deterministic,20000,false,1d/fps,limit);
                            for(int i=0;i<batch;i++)
                            {
                                Drive(root,reg,tick+1);
                                Simulator.RunSimulationStep(root,Empty,audio);
                                Simulator.RestoreViews();
                                ulong h=Digest(root,1)^Simulator.Pcg;
                                if(fps==30 && limit==1) expected[tick]=h;
                                else Check(h==expected[tick],"pacing "+model+" tick "+tick);
                                tick++;
                            }
                            budget.Complete(batch);
                        }
                    }
                    Check(tick==expected.Length,"lost ticks");
                    log.WriteLine($"T15 {model} fps={fps} limit={limit} all {tick} hashes OK, last={expected[^1]:x16}");
                }
            }
            using var csv=new StreamWriter(folder+"/publication.csv"){AutoFlush=true};
            csv.WriteLine("model,chip,run,bind_heap_delta,unity_allocated_bytes,steps,p50_us,p95_us,p99_us,publish_p50_us,publish_p95_us,publish_p99_us,gc_bytes");
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(string name in Cases)
            {
                Simulator.Model=model;
                var d=library.GetChipDescription(name);
                var view=DevChipInstance.LoadFromDescriptionTest(d,library).devChip;
                int n=name is "RAM-sync" or "MEM-256" or "WIP2" ? 128 : 512;
                var total=new long[n];
                var published=new long[n];
                for(int run=0;run<7;run++)
                {
                    Simulator.Reset();
                    long bind=UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong();
                    var root=Simulator.BuildSimChip(d,library);
                    Simulator.Prepare(root);
                    bind=UnityEngine.Profiling.Profiler.GetMonoUsedSizeLong()-bind;
                    view.SetSimChip(root);
                    long start=0;
                    for(int i=-64;i<n;i++)
                    {
                        if(i==0) start=GC.GetAllocatedBytesForCurrentThread();
                        long before=Stopwatch.GetTimestamp();
                        Drive(root,d,i+65);
                        Simulator.RunSimulationStep(root,Empty,audio);
                        long middle=Stopwatch.GetTimestamp();
                        Simulator.Plan.RestoreVisible(root);
                        view.UpdateStateFromSim(root,true);
                        long end=Stopwatch.GetTimestamp();
                        if(i<0) continue;
                        total[i]=end-before;
                        published[i]=end-middle;
                    }
                    long bytes=AllocatedSince(start);
                    long unity=UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
                    Array.Sort(total);
                    Array.Sort(published);
                    double P(long[] times,int k)=>times[(n*k-1)/100]*1e6/Stopwatch.Frequency;
                    string Triple(long[] times)=>$"{P(times,50):F3},{P(times,95):F3},{P(times,99):F3}";
                    csv.WriteLine($"{model},{name},{run},{bind},{unity},{n},{Triple(total)},{Triple(published)},{bytes}");
                }
            }
            Simulator.Reset();
        }
    }
}
#endif
