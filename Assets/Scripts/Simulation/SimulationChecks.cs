#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using DLS.Kernel;
using DLS.Game;
using DLS.Description;
using UnityEngine;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void Check(bool condition,string test)
        {
            if(!condition) throw new Exception(test);
        }

        static void Compare(SimChip a,SimChip b,string path,long tick)
        {
            void Pins(SimPin[] expected, SimPin[] actual)
            {
                for(int i=0;i<expected.Length;i++)
                {
                    var x=expected[i]; var y=actual[i];
                    if(x.State!=y.State || x.latestSourceID!=y.latestSourceID || x.latestSourceParentChipID!=y.latestSourceParentChipID)
                        throw new Exception($"{Simulator.Model} seed=1 rules={ArtifactCache.Rules} tick={tick} {path} pin={x.ID}: {x.State:x8}@{x.latestSourceParentChipID}/{x.latestSourceID} != {y.State:x8}@{y.latestSourceParentChipID}/{y.latestSourceID}");
                }
            }
            Pins(a.InputPins,b.InputPins);
            Pins(a.OutputPins,b.OutputPins);
            Check(a.InternalState.SequenceEqual(b.InternalState),path+" memory mismatch tick "+tick);
            for(int i=0;i<a.SubChips.Length;i++)
            {
                var c=a.SubChips[i];
                Check(c.ID==b.SubChips[i].ID,path+" order tick "+tick);
                Compare(c,b.SubChips[i],path+"/"+c.Template.Source.Name+"["+c.ID+"]",tick);
            }
        }

        static void Differential(string name, int ticks)
        {
            var desc=library.GetChipDescription(name);
            var audio=new SimAudio();
            Simulator.Reset();
            var a=Simulator.BuildSimChip(desc,library);
            var dense=new SnapshotReference(a);
            Simulator.Reset();
            var b=Simulator.BuildSimChip(desc,library);
            for(int t=1;t<=ticks;t++)
            {
                Drive(a,desc,t);
                Drive(b,desc,t);
                Simulator.RunSimulationStep(b,Empty,audio);
                Simulator.RestoreViews();
                uint pcg=Simulator.Pcg;
                Simulator.Pcg=Simulator.InitialPcg;
                dense.Tick();
                Check(Simulator.Pcg==pcg,name+" random decisions at "+t);
                if(Digest(a,1)!=Digest(b,1)) Compare(a,b,name,t);
            }
        }

        static void SchedulerChecks()
        {
            foreach(int size in new[]{0,1,5,63,64,65,127,128,129,4095,4096,4097,262143,262144,262145})
            {
                using var tree=new Tree64(new Tree64Layout(size));
                for(int pass=1;pass<=2;pass++)
                {
                    for(int i=size-1;i>=0;i-=pass) { tree.Mark(i); tree.Mark(i); }
                    for(int i=(size-1)%pass;i<size && i>=0;i+=pass)
                        Check(tree.Take(tree.FirstChunk())==i,"Tree64 "+size+" "+i);
                    Check(tree.Empty && tree.FirstChunk()==-1,"Tree64 empty");
                }
            }
            foreach(int limit in new[]{1,256})
            foreach(var pace in new[]{SimulationPace.RealTime,SimulationPace.Unlimited,SimulationPace.Deterministic})
            {
                var clock=new TickBudget();
                Check(clock.Poll(pace,20000,true,60)==0,"pause");
                if(pace==SimulationPace.RealTime)
                {
                    Check(clock.Poll(pace,20000,false,60)==0,"resume");
                    Check(clock.Poll(pace,20000,false,1,limit)==limit && clock.DroppedSeconds>.89,"debt");
                }
                else if(pace==SimulationPace.Unlimited) Check(clock.Poll(pace,1,false,0,limit)==limit,"unlimited");
                else foreach(int n in new[]{0,1,100000})
                {
                    clock.Request(n);
                    int done=0;
                    while(clock.Remaining>0)
                    {
                        int k=clock.Poll(pace,1,false,10,limit);
                        done+=k;
                        clock.Complete(k);
                    }
                    Check(done==n && clock.Poll(pace,1,false,100)==0,"deterministic");
                }
            }
        }

        static void CacheChecks()
        {
            string saved=library.CacheDirectory;
            library.CacheDirectory=Path.Combine(folder,"scratch",Guid.NewGuid().ToString("N"));
            library.InvalidatePlans();
            var d=library.GetChipDescription("XOR");
            using var log=new StreamWriter(folder+"/cache.csv") {AutoFlush=true};
            log.WriteLine("phase,ms,lut_hits,lut_builds,compiled_hits,bytes");
            foreach(string phase in new[]{"cold","warm","damaged","version","index","unwritable"})
            {
                library.InvalidatePlans();
                if(phase=="damaged")
                {
                    File.WriteAllText(Path.Combine(library.CacheDirectory,"LUT","XOR.json"),"{");
                    File.WriteAllText(Path.Combine(library.CacheDirectory,"Compiled","XOR.json"),"{}");
                }
                if(phase=="version" || phase=="index")
                {
                    string file=Path.Combine(library.CacheDirectory,phase=="version" ? "LUT" : "Compiled","XOR.json");
                    var doc=Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(file));
                    doc.Remove("payloadHash");
                    if(phase=="version") doc["semanticsVersion"]=ArtifactCache.Rules-1;
                    else doc["payload"]["routes"][0][0]=int.MaxValue;
                    doc["payloadHash"]=ArtifactCache.Hash(doc);
                    File.WriteAllText(file,doc.ToString());
                }
                if(phase=="unwritable")
                {
                    library.CacheDirectory=Path.Combine(folder,"scratch","blocked");
                    File.WriteAllText(library.CacheDirectory,"regular file, cannot contain cache directories");
                    library.InvalidatePlans();
                }
                ArtifactCache.Hits=ArtifactCache.Builds=ArtifactCache.CompiledHits=0;
                var watch=System.Diagnostics.Stopwatch.StartNew();
                var root=Simulator.BuildSimChip(d,library);
                watch.Stop();
                long bytes=phase=="unwritable"?0:Directory.GetFiles(library.CacheDirectory,"*.json",SearchOption.AllDirectories).Sum(x=>new FileInfo(x).Length);
                log.WriteLine($"{phase},{watch.Elapsed.TotalMilliseconds:F4},{ArtifactCache.Hits},{ArtifactCache.Builds},{ArtifactCache.CompiledHits},{bytes}");
                Check(root.Template.Table.values[0]==6 && root.Template.Table.delayTicks==1,"XOR cache");
                if(phase=="warm") Check(ArtifactCache.Hits>0 && ArtifactCache.Builds==0 && ArtifactCache.CompiledHits>0,"warm cache");
                else if(phase=="index") Check(ArtifactCache.CompiledHits<ArtifactCache.Hits,"invalid Compiled index");
                else Check(ArtifactCache.Builds>0,"cold rebuild");
            }
            library.CacheDirectory=saved;
            library.InvalidatePlans();
        }

        static void Checks()
        {
            SchedulerChecks();
            Simulator.Model=PropagationModel.Snapshot;
            Simulator.stepsPerClockTransition=4;
            foreach(string name in Cases.Concat(new[]{"LSHIFT-8","AND","OR","NOT","NOR","XNOR"}))
            {
                Differential(name,12);
                Debug.Log("MATCH "+name);
            }
            Simulator.Reset();
            Simulator.Model=PropagationModel.SimpleDLS;
        }
    }
}
#endif
