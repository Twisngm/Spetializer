using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;
using UnityEngine.Profiling;

[RequireComponent(typeof(AudioListener), typeof(ComparisonCapture))]
public sealed class ComparisonRunner : MonoBehaviour
{
    private const int Rate = 48000;
    private const float Distance = 2f;
    private const float RotationRate = 360f;
    private const int FreeFieldParameter = 21;
    private const int AirAbsorptionParameter = 23;
    private const int OcclusionParameter = 27;
    private const int FourBandParameter = 4;
    private const float BlockedGain = 0.25118864f; // Current model's -12 dB low-frequency gain.
    private string output;
    private string plugin;
    private int blockSize;
    private int blockCount;
    private bool moving;
    private string feature;
    private bool Combined => feature == "combined" || feature == "combined-bands";
    private bool WithOcclusion => feature == "occlusion" || Combined;
    private AudioClip probe;
    private ComparisonCapture listenerCapture;
    private readonly Dictionary<AudioSource, Component> steamOcclusionSources = new();
    private FieldInfo steamOcclusionValue;

    public static string Argument(string name)
    {
        string[] args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, name);
        if (i < 0 || i + 1 == args.Length)
            throw new ArgumentException("Missing argument: " + name);
        return args[i + 1];
    }

    private IEnumerator Start()
    {
        // Exceptions from the test are converted into a failed Player exit for automation.
        var steps = new Stack<IEnumerator>();
        steps.Push(Run());
        while (steps.Count > 0)
        {
            object next = null;
            try
            {
                if (steps.Peek().MoveNext())
                    next = steps.Peek().Current;
                else
                {
                    steps.Pop();
                    continue;
                }
            }
            catch (Exception error)
            {
                foreach (var step in steps)
                    (step as IDisposable)?.Dispose();
                Profiler.enabled = false;
                Profiler.logFile = "";
                Debug.LogException(error);
                Application.Quit(1);
                yield break;
            }
            if (next is IEnumerator nested)
                steps.Push(nested);
            else
                yield return next;
        }
        File.WriteAllText(Path.Combine(output, "complete.txt"), "ok\n");
        Application.Quit(0);
    }

    private IEnumerator Run()
    {
        Application.runInBackground = true;
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = 120;
        output = Argument("-comparisonOutput");
        plugin = Argument("-comparisonPlugin");
        var mode = Argument("-comparisonMode");
        if (mode == "feature-signal" || mode == "feature-cpu")
        {
            feature = Argument("-comparisonFeature");
            if (feature != "panning" && feature != "distance" && feature != "air" && !WithOcclusion)
                throw new ArgumentException("Unexpected feature: " + feature);
            if (feature == "combined-bands" && plugin != "Demo Spatializer")
                throw new ArgumentException("The four-band condition requires Demo Spatializer.");
        }
        int requestedBuffer = int.Parse(Argument("-comparisonBuffer"));
        var config = AudioSettings.GetConfiguration();
        AudioSettings.GetDSPBufferSize(out blockSize, out blockCount);
        if (config.sampleRate != Rate || config.speakerMode != AudioSpeakerMode.Stereo ||
            blockSize != requestedBuffer || config.numRealVoices < 32)
            throw new InvalidOperationException($"Unexpected audio configuration: {config.sampleRate} Hz, " +
                $"{config.speakerMode}, {blockSize} x {blockCount} frames, {config.numRealVoices} real voices.");
        if (AudioSettings.GetSpatializerPluginName() != plugin)
            throw new InvalidOperationException("Expected Unity spatializer '" + plugin + "', got '" +
                AudioSettings.GetSpatializerPluginName() + "'.");
        if (plugin == "Steam Audio Spatializer")
        {
            var managerType = Type.GetType("SteamAudio.SteamAudioManager, SteamAudioUnity", throwOnError: true);
            object manager = managerType.GetProperty("Singleton").GetValue(null);
            var hrtfs = manager == null ? null : (string[])managerType.GetField("hrtfNames").GetValue(manager);
            if (hrtfs == null || hrtfs.Length != 1 || hrtfs[0] != "Default")
                throw new InvalidOperationException("Steam Audio's built-in HRTF did not initialize.");
        }

        listenerCapture = GetComponent<ComparisonCapture>();
        probe = CreateProbe();
        File.WriteAllText(Path.Combine(output, "environment.txt"),
            $"unity={Application.unityVersion}\nplugin={plugin}\nsample_rate={Rate}\ndsp_buffer_frames={blockSize}\n" +
            $"dsp_buffer_count={blockCount}\nreal_voice_limit={config.numRealVoices}\n" +
            $"cpu={SystemInfo.processorType}\nos={SystemInfo.operatingSystem}\nframe_rate_target=120\n" +
            $"device_output=muted_after_listener_capture\nfeature={feature ?? "original"}\n");

        yield return ConfirmMutedOutput();
        if (mode == "signal")
            yield return RunSignal();
        else if (mode == "feature-signal")
            yield return RunFeatureSignal();
        else if (mode == "cpu" || mode == "feature-cpu")
        {
            int voices = int.Parse(Argument("-comparisonVoices"));
            moving = bool.Parse(Argument("-comparisonMoving"));
            yield return RunCpu(voices);
        }
        else
            throw new ArgumentException("Unexpected mode: " + mode);
    }

    private IEnumerator ConfirmMutedOutput()
    {
        var silentClip = AudioClip.Create("Mute filter warm-up", Rate, 1, Rate, false);
        if (!silentClip.SetData(new float[Rate], 0))
            throw new InvalidOperationException("Could not create the silent warm-up clip.");
        var warmUp = new GameObject("Mute filter warm-up").AddComponent<AudioSource>();
        warmUp.clip = silentClip;
        warmUp.loop = true;
        warmUp.Play();
        yield return WaitAudio(AudioSettings.dspTime + 0.1);
        warmUp.Stop();
        Destroy(warmUp.gameObject);
        Destroy(silentClip);
        if (!listenerCapture.IsMuting)
            throw new InvalidOperationException("The listener mute filter is not running. No probe was played.");
        yield return null;
    }

    private static AudioClip CreateProbe()
    {
        // Periodic 10 ms, band-limited mono multisine. Stable at every measurement window phase.
        int[] frequencies = { 200, 400, 700, 1100, 1600, 2300, 3200, 4500, 6100, 7900 };
        var period = new float[Rate / 100];
        for (int i = 0; i < period.Length; i++)
        {
            for (int j = 0; j < frequencies.Length; j++)
            {
                double phase = Math.PI * j * (j - 1) / frequencies.Length;
                period[i] += (float)(0.025 * Math.Sin(2 * Math.PI * frequencies[j] * i / Rate + phase));
            }
        }
        var clip = AudioClip.Create("48 kHz mono multisine", Rate, 1, Rate, false);
        var data = new float[Rate];
        for (int i = 0; i < data.Length; i += period.Length)
            Array.Copy(period, 0, data, i, period.Length);
        if (!clip.SetData(data, 0))
            throw new InvalidOperationException("Could not populate the probe clip.");
        return clip;
    }

    private AudioSource CreateSource(int index, int count)
    {
        var sourceObject = new GameObject($"Comparison voice {index + 1:00}");
        sourceObject.SetActive(false);
        var source = sourceObject.AddComponent<AudioSource>();
        source.playOnAwake = false;
        source.clip = probe;
        source.loop = true;
        source.volume = 1f / count;
        source.spatialBlend = 1f;
        source.spatialize = true;
        source.spread = 0f;
        source.dopplerLevel = 0f;
        source.reverbZoneMix = 0f;
        source.rolloffMode = AudioRolloffMode.Custom;
        source.minDistance = 1f;
        source.maxDistance = feature == null ? 10f : 80f;
        source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, AnimationCurve.Constant(0f, 1f, 1f));

        if (plugin == "Steam Audio Spatializer")
        {
            Type type = Type.GetType("SteamAudio.SteamAudioSource, SteamAudioUnity", throwOnError: true);
            Component settings = sourceObject.AddComponent(type);
            SetField(settings, "directBinaural", feature == null);
            SetField(settings, "distanceAttenuation", feature == "distance" || Combined);
            SetField(settings, "airAbsorption", feature == "air" || Combined);
            SetField(settings, "occlusion", WithOcclusion);
            foreach (string name in new[] { "perspectiveCorrection", "directivity", "transmission", "reflections", "pathing" })
                SetField(settings, name, false);
            SetEnum(settings, "interpolation", "Nearest");
            if (feature == "distance" || Combined)
                SetEnum(settings, "distanceAttenuationInput", "PhysicsBased");
            if (feature == "air" || Combined)
                SetEnum(settings, "airAbsorptionInput", "SimulationDefined");
            if (WithOcclusion)
            {
                SetEnum(settings, "occlusionInput", "UserDefined");
                steamOcclusionValue ??= RequiredField(settings, "occlusionValue");
                steamOcclusionSources.Add(source, settings);
            }
        }
        sourceObject.SetActive(true);
        return source;
    }

    private static FieldInfo RequiredField(Component component, string name)
    {
        return component.GetType().GetField(name) ?? throw new MissingFieldException(component.GetType().Name, name);
    }

    private static void SetField(Component component, string name, bool value) =>
        RequiredField(component, name).SetValue(component, value);

    private static void SetEnum(Component component, string name, string value)
    {
        var field = RequiredField(component, name);
        field.SetValue(component, Enum.Parse(field.FieldType, value));
    }

    private static void SetDirection(AudioSource source, float azimuth, float elevation = 0f, float distance = Distance)
    {
        float az = azimuth * Mathf.Deg2Rad;
        float el = elevation * Mathf.Deg2Rad;
        source.transform.localPosition = distance * new Vector3(
            Mathf.Sin(az) * Mathf.Cos(el), Mathf.Sin(el), Mathf.Cos(az) * Mathf.Cos(el));
    }

    private void SetOcclusion(AudioSource source, bool blocked)
    {
        if (steamOcclusionSources.TryGetValue(source, out var settings))
            steamOcclusionValue.SetValue(settings, blocked ? BlockedGain : 1f);
        else if (!source.SetSpatializerFloat(OcclusionParameter, blocked ? 1f : 0f))
            throw new InvalidOperationException("Cannot set the current spatializer's occlusion parameter.");
    }

    private void EnableCurrentFeature(AudioSource source)
    {
        if (plugin == "Steam Audio Spatializer")
            return;
        if (((feature == "distance" || Combined) && !source.SetSpatializerFloat(FreeFieldParameter, 1f)) ||
            ((feature == "air" || Combined) && !source.SetSpatializerFloat(AirAbsorptionParameter, 1f)) ||
            (feature == "combined-bands" && !source.SetSpatializerFloat(FourBandParameter, 1f)))
            throw new InvalidOperationException("Cannot enable the current spatializer feature: " + feature);
    }

    private static IEnumerator WaitAudio(double until)
    {
        double deadline = Time.realtimeSinceStartupAsDouble + 10;
        while (AudioSettings.dspTime < until)
        {
            if (Time.realtimeSinceStartupAsDouble > deadline)
                throw new TimeoutException("Unity DSP clock did not advance. Check the Player audio output device.");
            yield return null;
        }
    }

    private ComparisonCapture.Session ArmCapture(double length) =>
        listenerCapture.Arm(blockSize, (int)Math.Ceiling(length * Rate / blockSize));

    private IEnumerator SaveCapture(ComparisonCapture.Session capture, string file)
    {
        double deadline = Time.realtimeSinceStartupAsDouble + 6;
        while (!capture.Complete)
        {
            if (Time.realtimeSinceStartupAsDouble > deadline)
                throw new TimeoutException("No stereo samples reached the listener capture.");
            yield return null;
        }
        capture.Save(Path.Combine(output, file), Rate);
    }

    private IEnumerator RunSignal()
    {
        var source = CreateSource(0, 1);
        SetDirection(source, 0);
        source.Play();
        using (var angles = new StreamWriter(Path.Combine(output, "angles.csv")))
        {
            angles.WriteLine("file,azimuth_deg,elevation_deg");
            foreach (int elevation in new[] { -45, 0, 45 })
            {
                for (int azimuth = -180; azimuth < 180; azimuth += 30)
                {
                    SetDirection(source, azimuth, elevation);
                    yield return WaitAudio(AudioSettings.dspTime + 0.25);
                    string file = $"angle_{azimuth}_{elevation}";
                    yield return SaveCapture(ArmCapture(0.25), file);
                    angles.WriteLine(FormattableString.Invariant($"{file},{azimuth},{elevation}"));
                }
            }
        }

        using var motion = new StreamWriter(Path.Combine(output, "motion_events.csv"));
        motion.WriteLine("file,event,dsp_time_s,azimuth_deg");
        for (int repeat = 1; repeat <= 3; repeat++)
        {
            string file = "step_" + repeat;
            SetDirection(source, -60);
            yield return WaitAudio(AudioSettings.dspTime + 0.25);
            var capture = ArmCapture(0.75);
            yield return WaitAudio(AudioSettings.dspTime + 0.30);
            SetDirection(source, 60);
            WriteEvent(motion, file, "command", AudioSettings.dspTime, 60);
            yield return SaveCapture(capture, file);
        }

        SetDirection(source, -90);
        yield return WaitAudio(AudioSettings.dspTime + 0.25);
        var circle = ArmCapture(2.65);
        yield return WaitAudio(AudioSettings.dspTime + 0.30);
        double start = AudioSettings.dspTime;
        double wallStart = Time.realtimeSinceStartupAsDouble;
        WriteEvent(motion, "circle", "start", start, -90);
        while (Time.realtimeSinceStartupAsDouble - wallStart < 2.0)
        {
            float azimuth = -90f + (float)(Time.realtimeSinceStartupAsDouble - wallStart) * RotationRate;
            SetDirection(source, azimuth);
            WriteEvent(motion, "circle", "update", AudioSettings.dspTime, azimuth);
            yield return null;
        }
        SetDirection(source, -90);
        WriteEvent(motion, "circle", "stop", AudioSettings.dspTime, -90);
        yield return SaveCapture(circle, "circle");
    }

    private static void WriteEvent(StreamWriter file, string capture, string name, double time, float angle) =>
        file.WriteLine(FormattableString.Invariant($"{capture},{name},{time:R},{angle:R}"));

    private IEnumerator RunFeatureSignal()
    {
        var source = CreateSource(0, 1);
        SetDirection(source, 0f, distance: 8f);
        source.Play();
        yield return WaitAudio(AudioSettings.dspTime + 0.20);
        EnableCurrentFeature(source);

        // The one-source probe confirms that the requested path affects its expected output.
        var cases = new[] { ("left", -60f, 8f, false), ("right", 60f, 8f, false) };
        if (feature == "distance" || feature == "air")
            cases = new[] { ("near", 30f, 8f, false), ("far", 30f, 32f, false) };
        if (feature == "occlusion")
            cases = new[] { ("clear", 30f, 8f, false), ("blocked", 30f, 8f, true) };
        if (Combined)
            cases = new[] { ("near", 30f, 8f, false), ("far", 30f, 32f, false), ("blocked", 30f, 8f, true) };

        foreach (var (name, angle, distance, blocked) in cases)
        {
            SetDirection(source, angle, distance: distance);
            if (WithOcclusion)
                SetOcclusion(source, blocked);
            yield return WaitAudio(AudioSettings.dspTime + 0.40);
            yield return SaveCapture(ArmCapture(0.25), name);
        }
    }

    private IEnumerator RunCpu(int count)
    {
        if (!Profiler.supported)
            throw new InvalidOperationException("The CPU test requires a Development Player with Profiler support.");
        if (count != 1 && count != 8 && count != 16 && count != 32)
            throw new ArgumentException("Unsupported voice count: " + count);

        var sources = new AudioSource[count];
        var blocked = new bool[count];
        for (int i = 0; i < count; i++)
        {
            sources[i] = CreateSource(i, count);
            SetDirection(sources[i], 360f * i / count, distance: feature == null ? Distance : 20f);
        }
        double playTime = AudioSettings.dspTime + 0.2;
        foreach (var source in sources)
            source.PlayScheduled(playTime);

        yield return WaitAudio(playTime + 0.25);
        if (feature != null)
        {
            for (int i = 0; i < count; i++)
            {
                EnableCurrentFeature(sources[i]);
                if (WithOcclusion)
                {
                    blocked[i] = sources[i].transform.localPosition.z < 0 || count == 1;
                    SetOcclusion(sources[i], blocked[i]);
                }
            }
            yield return WaitAudio(AudioSettings.dspTime + 0.40);
        }
        // Reuse an allocated array and perform disk I/O outside the profiled segment.
        var realVoicesByFrame = new List<int>(1200);
        Profiler.logFile = Path.Combine(output, "audio.raw");
        Profiler.enableBinaryLog = true;
        foreach (ProfilerArea area in Enum.GetValues(typeof(ProfilerArea)))
            Profiler.SetAreaEnabled(area, area == ProfilerArea.CPU || area == ProfilerArea.Audio);
        Profiler.enabled = true;
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        double cpuBefore = process.TotalProcessorTime.TotalSeconds;
        var mixer = feature == null ? null : listenerCapture.MeasureMixer();
        double start = Time.realtimeSinceStartupAsDouble;
        while (Time.realtimeSinceStartupAsDouble - start < 5.0)
        {
            float angle = (float)(Time.realtimeSinceStartupAsDouble - start) * RotationRate;
            float radius = feature == null ? Distance : 20f + 12f * Mathf.Sin(angle * Mathf.Deg2Rad * 0.5f);
            int realVoices = 0;
            for (int i = 0; i < count; i++)
            {
                var source = sources[i];
                if (moving)
                {
                    SetDirection(source, angle + 360f * i / count, distance: radius);
                    if (WithOcclusion)
                    {
                        bool nowBlocked = source.transform.localPosition.z < 0;
                        if (nowBlocked != blocked[i])
                        {
                            SetOcclusion(source, nowBlocked);
                            blocked[i] = nowBlocked;
                        }
                    }
                }
                if (source.isPlaying && !source.isVirtual)
                    realVoices++;
            }
            realVoicesByFrame.Add(realVoices);
            yield return null;
        }
        double wallSeconds = Time.realtimeSinceStartupAsDouble - start;
        process.Refresh();
        double cpuSeconds = process.TotalProcessorTime.TotalSeconds - cpuBefore;
        if (mixer != null)
        {
            mixer.Stop();
            double timeout = Time.realtimeSinceStartupAsDouble + 3.0;
            while (!mixer.Complete && Time.realtimeSinceStartupAsDouble < timeout)
                yield return null;
        }
        Profiler.enabled = false;
        // Let the profiler flush its last frame before closing the binary stream.
        yield return null;
        Profiler.logFile = "";
        mixer?.Save(Path.Combine(output, "mixer_thread_cpu.csv"));
        using var voices = new StreamWriter(Path.Combine(output, "voices.csv"));
        voices.WriteLine("observation,requested_voices,real_voices,moving");
        for (int i = 0; i < realVoicesByFrame.Count; i++)
            voices.WriteLine(FormattableString.Invariant($"{i},{count},{realVoicesByFrame[i]},{(moving ? 1 : 0)}"));
        File.WriteAllText(Path.Combine(output, "process_cpu.csv"), "wall_s,cpu_s,one_core_pct\n" +
            FormattableString.Invariant($"{wallSeconds:R},{cpuSeconds:R},{100 * cpuSeconds / wallSeconds:R}\n"));
        if (realVoicesByFrame.Count < 30 || realVoicesByFrame.Exists(n => n != count))
            throw new InvalidOperationException("Voice count or sample count did not match the test condition. See voices.csv.");
    }
}
