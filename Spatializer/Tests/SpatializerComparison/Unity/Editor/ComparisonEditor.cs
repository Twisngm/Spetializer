using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Profiling;

public static class ComparisonEditor
{
    public static void Build()
    {
        PlayerSettings.SetManagedStrippingLevel(NamedBuildTarget.Standalone, ManagedStrippingLevel.Disabled);
        var steamType = Type.GetType("SteamAudio.SteamAudioSettings, SteamAudioUnity");
        if (steamType != null)
        {
            // The package creates a settings asset in its Editor singleton. An empty SOFA list
            // selects the built-in HRTF and allows the Player manager to initialize at startup.
            var settings = (ScriptableObject)steamType.GetProperty("Singleton").GetValue(null);
            var sofa = steamType.GetField("SOFAFiles");
            sofa.SetValue(settings, Array.CreateInstance(sofa.FieldType.GetElementType(), 0));
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
        }
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var listener = new GameObject("Comparison listener");
        listener.AddComponent<AudioListener>();
        listener.AddComponent<ComparisonRunner>();
        const string scenePath = "Assets/Comparison.unity";
        if (!EditorSceneManager.SaveScene(scene, scenePath))
            throw new InvalidOperationException("Could not save the comparison scene.");

        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions {
            scenes = new[] { scenePath },
            locationPathName = ComparisonRunner.Argument("-comparisonExe"),
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.Development,
        });
        if (report.summary.result != BuildResult.Succeeded)
            throw new InvalidOperationException("Comparison build failed: " + report.summary.result);
    }

    public static void ExportProfiles()
    {
        string directory = ComparisonRunner.Argument("-comparisonOutput");
        var profiles = Directory.GetFiles(directory, "audio.raw", SearchOption.AllDirectories);
        if (profiles.Length == 0)
            throw new InvalidOperationException("No Player Audio Profiler recordings under " + directory);

        var dspCpu = new Regex(@"\bDSP\s+CPU\s*:?\s*([0-9]+(?:[.,][0-9]+)?)\s*%", RegexOptions.IgnoreCase);
        foreach (string recording in profiles)
        {
            ProfilerDriver.ClearAllFrames();
            if (!ProfilerDriver.LoadProfile(recording, false))
                throw new InvalidOperationException("Could not load Player profile: " + recording);
            string output = Path.GetDirectoryName(recording);
            using var csv = new StreamWriter(Path.Combine(output, "dsp_cpu_frames.csv"));
            csv.WriteLine("profiler_frame,dsp_cpu_pct");
            int count = 0;
            string example = "";
            for (int frame = ProfilerDriver.firstFrameIndex; frame >= 0 && frame <= ProfilerDriver.lastFrameIndex;
                frame = ProfilerDriver.GetNextFrameIndex(frame))
            {
                string overview = ProfilerDriver.GetOverviewText(ProfilerArea.Audio, frame);
                if (example.Length == 0 && !string.IsNullOrWhiteSpace(overview))
                    example = overview;
                var match = dspCpu.Match(overview ?? "");
                if (!match.Success)
                    continue;
                double percent = double.Parse(match.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                csv.WriteLine(FormattableString.Invariant($"{frame},{percent:R}"));
                count++;
            }
            File.WriteAllText(Path.Combine(output, "profiler_audio_overview.txt"), example);
            if (count < 30)
                throw new InvalidOperationException($"Only {count} DSP CPU frames in {recording}. " +
                    "Check profiler_audio_overview.txt for the Unity Audio Profiler fields.");
        }
    }
}
