#if SIM_TEST || UNITY_EDITOR
using System;
using System.IO;
using System.Threading;
using System.Diagnostics;
using DLS.Description;
using DLS.Game;
using DLS.Kernel;

namespace DLS.Simulation
{
    public static partial class SimulationTests
    {
        static void ReplayChecks()
        {
            using var log=new StreamWriter(folder+"/replay.csv") {AutoFlush=true};
            log.WriteLine("model,chip,first,last,hash,random_draws");
            foreach(var model in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(string name in new[]{"XOR","REG-8","D-LATCH","BuzzTest","KeyTest"})
            {
                Simulator.Model=model;
                Simulator.Reset(42);
                var d=library.GetChipDescription(name);
                var pins=new DevPinInstance[d.InputPins.Length];
                for(int i=0;i<pins.Length;i++) pins[i]=new DevPinInstance(d.InputPins[i],true);
                var root=Simulator.BuildSimChip(d,library);
                var audio=new SimAudio();
                var journal=new ReplayJournal();
                var settings=new ProjectDescription { Propagation=model, DeterministicSeed=42, Prefs_SimStepsPerClockTick=3 };
                var hashes=new ulong[208];
                ulong Hash(SimChip c)
                {
                    Simulator.RestoreViews();
                    return Digest(c,14695981039346656037UL) ^ Simulator.Pcg ^ Simulator.NoteHash;
                }
                for(int t=1;t<=207;t++)
                {
                    if(t==122) settings.Prefs_SimStepsPerClockTick=7;
                    Simulator.stepsPerClockTransition=settings.Prefs_SimStepsPerClockTick;
                    SimKeyboardHelper.Keys=(ulong)(t/19);
                    for(int i=0;i<pins.Length;i++)
                        pins[i].Pin.PlayerInputState=(uint)((t/(i+3))&((1<<(int)pins[i].BitCount)-1));
                    if(t>=18) journal.Sample(root,pins,settings);
                    Simulator.RunSimulationStep(root,pins,audio);
                    hashes[t]=Hash(root);
                }
                long draws=Simulator.rng.draws;
                var file=journal.Save(folder+"/scratch");
                int compared=0;
                ReplayReader.Play(file,library,(tick,c)=>
                {
                    Check(Hash(c)==hashes[tick],$"journal {model} {name} {tick}");
                    compared++;
                });
                Check(compared==190 && draws==Simulator.rng.draws,"journal length or RNG");
                log.WriteLine($"{model},{name},18,207,{hashes[207]:x16},{draws}");
            }
            Simulator.Reset();
            SimKeyboardHelper.Keys=0;
        }

        static void ThreadChecks()
        {
            using var log=new StreamWriter(folder+"/time.csv") {AutoFlush=true};
            log.WriteLine("model,pace,paused_step,resume_ticks,remaining");
            foreach(var mode in new[]{PropagationModel.SimpleDLS,PropagationModel.Snapshot})
            foreach(var pace in new[]{SimulationPace.RealTime,SimulationPace.Unlimited,SimulationPace.Deterministic})
            {
                var settings=new ProjectDescription
                {
                    ProjectName="MainTest",Propagation=mode,Pace=pace,Prefs_SimTargetStepsPerSecond=20000,
                    Prefs_SimStepsPerClockTick=4,Prefs_SimPaused=true,DeterministicSeed=1,RequestedSteps=100000
                };
                var project=new Project(settings,library){audioState=new AudioState()};
                library.CacheDirectory=folder+"/cache";
                library.InvalidatePlans();
                var desc=library.GetChipDescription("XOR");
                var dev=DevChipInstance.LoadFromDescriptionTest(desc,library).devChip;
                dev.SetSimChip(Simulator.BuildSimChip(desc,library));
                project.SetNewActiveDevChip(dev);
                project.StartSimulation();
                void Command(Action act)
                {
                    lock(project.Boundary) { act(); Monitor.PulseAll(project.Boundary); }
                }
                void Until(long target)
                {
                    var timer=Stopwatch.StartNew();
                    while(true)
                    {
                        lock(project.Boundary)
                        {
                            if(project.Diagnostic!=null) throw new Exception(project.Diagnostic);
                            if(Simulator.simulationFrame>=target) return;
                            Check(timer.Elapsed.TotalSeconds<15,"timeout "+mode+" "+pace+" "+Simulator.simulationFrame);
                        }
                        Thread.Sleep(1);
                    }
                }
                try
                {
                    Command(()=>
                    {
                        if(pace==SimulationPace.Deterministic) project.RequestSteps();
                        project.advanceSingleSimStep=true;
                    });
                    Until(1);
                    Thread.Sleep(5);
                    Check(Simulator.simulationFrame==1,"unexpected extra paused step");
                    if(pace==SimulationPace.Deterministic) Check(project.PendingSteps==100000,"single step debited N");
                    Command(()=>project.description.Prefs_SimPaused=false);
                    Until(pace==SimulationPace.Deterministic ? 100001 : 25);
                    Command(()=>project.description.Prefs_SimPaused=true);
                    long reached=Simulator.simulationFrame;
                    if(pace==SimulationPace.Deterministic) Check(reached==100001 && project.PendingSteps==0,"wrong deterministic count");
                    Thread.Sleep(5);
                    Check(reached==Simulator.simulationFrame,"paused time advanced");
                    log.WriteLine($"{mode},{pace},1,{reached-1},{project.PendingSteps}");
                }
                finally { project.NotifyExit(); }
                Check(NativeLogic.Live==0 && Tree64.Live==0 && Calendar.Live==0,"project buffer leak");
            }
            Simulator.Model=PropagationModel.SimpleDLS;
        }
    }
}
#endif
