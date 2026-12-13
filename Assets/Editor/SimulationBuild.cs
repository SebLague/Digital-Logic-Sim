using UnityEditor;
using UnityEditor.Build.Reporting;
using System;

public static class SimulationBuild
{
    public static void Release() => BuildPlayer(false);
    public static void Build() => BuildPlayer(true);

    public static void Profile() => BuildPlayer(true,true);

    static void BuildPlayer(bool tests,bool profile=false)
    {
        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { "Assets/Build/DLS.unity" },
            options = profile ? BuildOptions.Development : BuildOptions.None,
            locationPathName = profile ? "Builds/Profiler/Sim.exe" : tests ? "Builds/Simulation/Sim.exe" : "Builds/OptDLS/OptDLS.exe",
            target = BuildTarget.StandaloneWindows64,
            extraScriptingDefines = tests ? new[] { "SIM_TEST" } : Array.Empty<string>()
        });
        if (report.summary.result != BuildResult.Succeeded) throw new Exception(report.summary.result.ToString());
    }
}
