#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using DLS.Kernel;
using DLS.Game;
using DLS.Description;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void StressChecks()
        {
            using var log=new StreamWriter(folder+"/stress.txt"){AutoFlush=true};
            var audio=new SimAudio();
            var layout=new Tree64Layout(69);
            using(var now=new Tree64(layout))
            using(var later=new Tree64(layout))
            using(var calendar=new Calendar(69))
            {
                now.Mark(12);
                Check(now.Take(now.FirstChunk())==12,"rank");
                now.Mark(15);
                later.Mark(12);
                for(int i=64;i<69;i++) now.Mark(i);
                Check(now.Take(0)==15 && now.Full(1),"tail coverage");
                for(int i=0;i<5;i++) Check(now.Take(1,i)==64+i,"full chunk");
                Check(now.Empty && later.Take(0)==12,"deferred rank");
                calendar.Schedule(4,5000000000);
                calendar.Schedule(6,5000000001);
                calendar.Schedule(5,5000000000);
                calendar.Schedule(6,1);
                calendar.Schedule(6,-1);
                calendar.Wake(4999999999,now);
                Check(now.Empty,"early calendar");
                calendar.Wake(5000000000,now);
                Check(now.Take(0)==4 && now.Take(0)==5 && now.Empty,"tied calendar");
            }
            log.WriteLine("T10a calendar, partial / full / tail / deferred OK");
            Simulator.Model=PropagationModel.Snapshot;
            Simulator.Reset();
            var chain=new Circuit();
            var signal=chain.Input();
            chain.Output(signal);
            for(int i=0;i<3;i++) signal=chain.Gate("NOT",signal);
            chain.Output(signal);
            var path=Simulator.BuildSimChip(chain.Description("three separate NOT"),library);
            path.InputPins[0].State=0;
            for(int i=0;i<6;i++) Simulator.RunSimulationStep(path,Empty,audio);
            path.InputPins[0].State=1;
            for(int t=1;t<=3;t++)
            {
                Simulator.RunSimulationStep(path,Empty,audio);
                Check(path.OutputPins[0].State==1 && path.OutputPins[1].State==(t<3?1:0),"three NOT at "+t);
            }
            var executed=Simulator.Plan.Executed;
            for(int i=0;i<10000;i++) Simulator.RunSimulationStep(path,Empty,audio);
            Check(executed==Simulator.Plan.Executed,"static network woke up");
            log.WriteLine("T04/T11 direct wire, three NOT, 10000 idle ticks OK");

            Simulator.Reset();
            var taps=new Circuit();
            var tap=taps.Input();
            for(int i=0;i<3;i++)
            {
                tap=taps.Gate("NOT",tap);
                taps.Output(tap);
            }
            var tapsDesc=taps.Description("taps");
            var timed=Simulator.BuildSimChip(tapsDesc,library);
            var reference=Simulator.BuildSimChip(tapsDesc,library);
            var interpreter=new SnapshotReference(reference);
            Check(timed.Template.Table.outputDelays.SequenceEqual(new[]{1,2,3}),"output deadlines");
            for(int t=1;t<=60;t++)
            {
                timed.InputPins[0].State=reference.InputPins[0].State=t>20 ? 1u : t%3==0 ? 0xffff0000u : (uint)t&1;
                interpreter.Tick();
                Simulator.RunSimulationStep(timed,Empty,audio);
                if(t<16 || t==60)
                {
                    Simulator.RestoreViews();
                    Compare(reference,timed,"taps",t);
                }
                else for(int j=0;j<3;j++) Check(reference.OutputPins[j].State==timed.OutputPins[j].State,"tap "+j+" "+t);
            }
            log.WriteLine("T05/T14a simultaneous delayed outputs 1/2/3, Z and long hold OK");
            Simulator.Reset();
            var edit=new Circuit();
            edit.Gate("dev.RAM-8");
            var unchanged=edit.Description("edit");
            edit.Gate("AND",edit.Input(),edit.Input());
            var original=Simulator.BuildSimChip(edit.Description("edit"),library);
            original.SubChips[0].InternalState[13]=13579;
            long draws=Simulator.rng.draws;
            var rebuilt=DefinitionCompiler.Instantiate(library.Compiler.Compile(unchanged,false),-1,null,original);
            Check(rebuilt.SubChips.Length==1 && rebuilt.SubChips[0].InternalState[13]==13579 && draws==Simulator.rng.draws,"relink");
            log.WriteLine("T14 deletion preserves unrelated DevRAM and RNG OK");

            Simulator.Reset();
            var fan=new Circuit();
            var source=fan.Input();
            for(int i=0;i<10000;i++) fan.Gate("NAND",source,source);
            var fanRoot=Simulator.BuildSimChip(fan.Description("fanout"),library);
            fanRoot.InputPins[0].State=0;
            Simulator.RunSimulationStep(fanRoot,Empty,audio);
            var before=Simulator.Plan.Executed;
            fanRoot.InputPins[0].State=1;
            Simulator.RunSimulationStep(fanRoot,Empty,audio);
            Check(fanRoot.SubChips.All(child=>child.OutputPins[0].State==0) &&
                Simulator.Plan.Executed-before==10001,"duplicate fanout execution");
            log.WriteLine("T06 fanout 10000, two wires each, one execution per target OK");

            Simulator.Reset();
            var def=library.GetChipDescription("ROM 256"+(char)0x00d7+"16");
            var romA=Simulator.BuildSimChip(def,library,1,new uint[256]);
            var romB=Simulator.BuildSimChip(def,library,2,new uint[256]);
            Check(ReferenceEquals(romA.InternalState,romB.InternalState),"ROM share");
            var data=new uint[256];
            data[1]=0xff55;
            Simulator.Configure(romA,data);
            Simulator.ApplyModifications();
            Check(romA.InternalState[1]==0xff55 && romB.InternalState[1]==0,"ROM isolation");
            var pulse=Simulator.BuildSimChip(library.GetChipDescription("PULSE"),library,1,new uint[]{4,0,0});
            for(int i=0;i<9;i++)
            {
                pulse.InputPins[0].State=(uint)(i==1 || i>=3 ? 1:0);
                Simulator.RunSimulationStep(pulse,Empty,audio);
                Simulator.RestoreViews();
                Check(pulse.OutputPins[0].State==(i>=1 && i<5 ? 1:0),"pulse deadline "+i);
                Check(pulse.InternalState[1]==(i>=1 && i<5 ? 4-i : 0),"pulse remaining");
            }
            log.WriteLine("T11/T14 PULSE expiry, ignored repeated edge, ROM copy on write OK");

            string saved=library.CacheDirectory;
            library.CacheDirectory=null;
            library.InvalidatePlans();
            var and=library.GetChipDescription("AND");
            var beforeAnd=library.Compiler.Compile(and);
            var oldNot=library.GetChipDescription("NOT");
            var oldParent=library.Compiler.Compile(library.GetChipDescription("OR"));
            var changed=Serializer.DeserializeChipDescription(Serializer.SerializeChipDescription(oldNot));
            changed.Colour=UnityEngine.Color.magenta;
            library.NotifyChipSaved(changed);
            Check(library.Compiler.Compile(library.GetChipDescription("OR")).Hash!=oldParent.Hash,"parent invalidation");
            Check(ReferenceEquals(beforeAnd,library.Compiler.Compile(and)),"independent invalidation");
            library.NotifyChipSaved(oldNot);
            string last="AND";
            for(int i=0;i<100;i++)
            {
                var outer=new Circuit();
                outer.Output(outer.Gate(last,outer.Input(),outer.Input()));
                last="Wrapper "+i;
                library.NotifyChipSaved(outer.Description(last));
            }
            Simulator.Reset();
            var wrapped=Simulator.BuildSimChip(library.GetChipDescription(last),library);
            for(int i=1;i>=0;i--)
            {
                wrapped.InputPins[0].State=wrapped.InputPins[1].State=(uint)i;
                Simulator.RunSimulationStep(wrapped,Empty,audio);
                Simulator.RestoreViews();
                Check(wrapped.OutputPins[0].State==i,"wrapped AND");
            }
            for(int i=99;i>=0;i--) library.RemoveChip("Wrapper "+i);
            log.WriteLine("T04/T08 AND in 100 wrappers, parent invalidation, independent reuse OK");
            Simulator.Reset();
            Simulator.Model=PropagationModel.SimpleDLS;
            library.CacheDirectory=saved;
            library.InvalidatePlans();
        }

        static void Synthetic()
        {
            var audio=new SimAudio();
            using var log=new StreamWriter(folder+"/synthetic.csv"){AutoFlush=true};
            log.WriteLine("depth,permuted,activity,pack,accepted,run,build_ms,tps,p50_us,p95_us,p99_us,gc_bytes,hash");
            const int width=64, samples=256;
            var durations=new long[samples];
            Simulator.Model=PropagationModel.SimpleDLS;
            foreach(int depth in new[]{1,8,32})
            foreach(bool permute in new[]{false,true})
            {
                var circuit=new Circuit();
                var a=Enumerable.Range(0,width).Select(i=>circuit.Input()).ToArray();
                var b=Enumerable.Range(0,width).Select(i=>circuit.Input()).ToArray();
                for(int layer=0;layer<depth;layer++)
                {
                    var next=new PinAddress[width];
                    for(int i=0;i<width;i++) next[i]=circuit.Gate("NAND",a[i],b[permute ? (i*17+layer)%width : i]);
                    b=a;
                    a=next;
                }
                foreach(var p in a) circuit.Output(p);
                var def=circuit.Description("synthetic");
                foreach(int activity in new[]{0,1,10,50,100})
                {
                    ulong reference=0;
                    foreach(bool pack in new[]{false,true})
                    {
                        Simulator.Reset();
                        Simulator.Pack=pack;
                        var timer=Stopwatch.StartNew();
                        var c=Simulator.BuildSimChip(def,library);
                        Simulator.Prepare(c);
                        double ms=timer.Elapsed.TotalMilliseconds;
                        for(int run=-1;run<7;run++)
                        {
                            foreach(var p in c.InputPins) p.State=0;
                            ulong hash=1;
                            long start=Stopwatch.GetTimestamp();
                            long bytes=GC.GetAllocatedBytesForCurrentThread();
                            for(int t=0;t<samples;t++)
                            {
                                for(int i=0;i<c.InputPins.Length;i++)
                                    if((i*71+t*13)%100<activity) c.InputPins[i].State^=1;
                                long begin=Stopwatch.GetTimestamp();
                                Simulator.RunSimulationStep(c,Empty,audio);
                                durations[t]=Stopwatch.GetTimestamp()-begin;
                                foreach(var pin in c.OutputPins) hash=(hash^pin.State)*1099511628211UL;
                            }
                            bytes=AllocatedSince(bytes);
                            double tps=samples*(double)Stopwatch.Frequency/(Stopwatch.GetTimestamp()-start);
                            if(run<0) continue;
                            if(!pack) reference=hash;
                            Check(hash==reference,"synthetic pack mismatch");
                            Array.Sort(durations);
                            double P(int k)=>durations[(samples*k-1)/100]*1e6/Stopwatch.Frequency;
                            log.WriteLine($"{depth},{permute},{activity},{pack},{Simulator.Plan.Packed},{run},{ms:F4},{tps:F1},{P(50):F3},{P(95):F3},{P(99):F3},{bytes},{hash:x16}");
                        }
                    }
                }
            }
            Simulator.Reset();
            Simulator.Pack=false;
        }
    }
}
#endif
