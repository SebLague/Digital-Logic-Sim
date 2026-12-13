#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using DLS.Description;
using Unity.Profiling;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        // Collect raw markers immediately on the calling thread. The same
        // process must first detect a known allocation in the control region.
        static void AllocationChecks()
        {
            using var csv=new StreamWriter(folder+"/allocations.csv"){AutoFlush=true};
            csv.WriteLine("model,chip,run,ticks,allocations,marker_value,known_min_bytes");
            using var recorder=ProfilerRecorder.StartNew(ProfilerCategory.Memory,"GC.Alloc",4096,
                ProfilerRecorderOptions.CollectOnlyOnCurrentThread);
            Check(recorder.Valid,"GC.Alloc unavailable. Use a Development Player or the Editor.");
            recorder.Stop();
            long MarkerSum()
            {
                long total=0;
                for(int i=0;i<recorder.Count;i++) total+=recorder.GetSample(i).Value;
                return total;
            }
            recorder.Reset();
            recorder.Start();
            var control=new byte[16384];
            var second=new byte[512];
            var third=new byte[64];
            recorder.Stop();
            long measured=MarkerSum();
            csv.WriteLine($"control,byte[],0,0,{recorder.Count},{measured},16960");
            GC.KeepAlive(control);
            GC.KeepAlive(second);
            GC.KeepAlive(third);
            Check(recorder.Count==3,"GC.Alloc missed control allocation");
            Simulator.Pack=false;
            Simulator.stepsPerClockTransition=4;
            var audio=new SimAudio();
            bool clean=true;
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(string name in Cases)
            {
                Simulator.Model=model;
                var desc=library.GetChipDescription(name);
                Simulator.Reset();
                var root=Simulator.BuildSimChip(desc,library);
                int n=name is "MEM-256" or "RAM-sync" or "WIP2" ? 128 : 2048;
                for(int t=1;t<=205;t++)
                {
                    Drive(root,desc,t);
                    Simulator.RunSimulationStep(root,Empty,audio);
                }
                for(int run=0;run<7;run++)
                {
                    recorder.Reset();
                    recorder.Start();
                    for(int i=0;i<n;i++)
                    {
                        Drive(root,desc,206+i+run*n);
                        Simulator.RunSimulationStep(root,Empty,audio);
                    }
                    recorder.Stop();
                    long raw=MarkerSum();
                    csv.WriteLine($"{model},{name},{run},{n},{recorder.Count},{raw},{(recorder.Count==0 ? 0 : -1)}");
                    clean &= recorder.Count==0;
                }
            }
            Simulator.Reset();
            Check(clean,"GC.Alloc markers present in hot loop");
        }
    }
}
#endif
