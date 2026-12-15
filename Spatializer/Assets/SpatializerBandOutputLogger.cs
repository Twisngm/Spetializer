using System;
using Complex = System.Numerics.Complex;
using UnityEngine;

[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerBandOutputLogger : MonoBehaviour
{
    private const int FrameCount = 2048;

    [SerializeField, Min(0.05f)] private float logInterval = 0.5f;

    private enum CaptureState { Idle, Collecting, Ready }

    private sealed class Capture
    {
        public readonly int sampleRate;
        public readonly float[] left = new float[FrameCount];
        public readonly float[] right = new float[FrameCount];
        public int frames;
        public volatile CaptureState state;

        public Capture(int sampleRate) { this.sampleRate = sampleRate; }
    }

    private readonly Complex[] spectrum = new Complex[FrameCount];
    private readonly double[] bandPowers = new double[4];
    private AudioSource audioSource;
    private SpatializerSource spatializer;
    private SpatializerBands legacyBands;
    private volatile Capture capture;
    private float nextLogTime;

    private void OnEnable()
    {
        audioSource = GetComponent<AudioSource>();
        spatializer = GetComponent<SpatializerSource>();
        legacyBands = GetComponent<SpatializerBands>();
        nextLogTime = 0f;
        if (audioSource.spatializePostEffects)
        {
            Debug.LogWarning("[Spatializer Bands] Turn off Spatialize Post Effects to measure the spatializer output.", this);
            enabled = false;
        }
    }

    private void OnDisable() { capture = null; }

    private void Update()
    {
        if (!audioSource.spatialize || !audioSource.isPlaying || audioSource.isVirtual)
        {
            capture = null;
            return;
        }

        int sampleRate = AudioSettings.outputSampleRate;
        Capture measurement = capture;
        if (measurement == null || measurement.sampleRate != sampleRate)
            capture = measurement = new Capture(sampleRate);

        if (measurement.state == CaptureState.Ready)
        {
            LogLevels(measurement, GetEffectiveCrossovers(sampleRate));
            measurement.state = CaptureState.Idle;
        }
        else if (measurement.state == CaptureState.Idle && Time.unscaledTime >= nextLogTime)
        {
            nextLogTime = Time.unscaledTime + Mathf.Max(0.05f, logInterval);
            measurement.frames = 0;
            measurement.state = CaptureState.Collecting;
        }
    }

    private Vector3 GetEffectiveCrossovers(int sampleRate)
    {
        if (spatializer != null && (spatializer.isActiveAndEnabled || legacyBands == null))
            return spatializer.GetEffectiveCrossovers(sampleRate);
        if (legacyBands != null)
            return legacyBands.GetEffectiveCrossovers(sampleRate);
        return SpatializerSource.GetEffectiveCrossovers(sampleRate, SpatializerSource.DefaultLowCrossover,
            SpatializerSource.DefaultMidCrossover, SpatializerSource.DefaultHighCrossover);
    }

    private void OnAudioFilterRead(float[] data, int channels)
    {
        Capture measurement = capture;
        if (measurement == null || measurement.state != CaptureState.Collecting || channels < 1)
            return;

        int start = measurement.frames;
        int count = Math.Min(data.Length / channels, FrameCount - start);
        // Capture only. The FFT and logging run on the main thread.
        for (int frame = 0; frame < count; frame++)
        {
            int sample = frame * channels;
            measurement.left[start + frame] = data[sample];
            measurement.right[start + frame] = data[channels == 1 ? sample : sample + 1];
        }

        measurement.frames += count;
        if (measurement.frames == FrameCount)
            measurement.state = CaptureState.Ready;
    }

    private void LogLevels(Capture measurement, Vector3 crossovers)
    {
        double windowPower = 0;
        for (int i = 0; i < FrameCount; i++)
        {
            double window = 0.5 * (1 - Math.Cos(2 * Math.PI * i / FrameCount));
            windowPower += window * window;
            spectrum[i] = new Complex(measurement.left[i] * window, measurement.right[i] * window);
        }

        Transform(spectrum);
        Array.Clear(bandPowers, 0, bandPowers.Length);
        int nyquistBin = FrameCount / 2;
        double hzPerBin = (double)measurement.sampleRate / FrameCount;
        // Paired bins cancel the cross terms from packing left and right into one FFT.
        for (int bin = 0; bin <= nyquistBin; bin++)
        {
            double power = Power(spectrum[bin]);
            if (bin != 0 && bin != nyquistBin)
                power += Power(spectrum[FrameCount - bin]);

            double hz = bin * hzPerBin;
            int band = hz < crossovers.x ? 0 : hz < crossovers.y ? 1 : hz < crossovers.z ? 2 : 3;
            bandPowers[band] += power;
        }

        double scale = 1 / (2 * FrameCount * windowPower);
        Debug.Log($"[Spatializer Bands] {audioSource.name} RMS dBFS | " +
            $"Low {ToDb(bandPowers[0] * scale):F1} | Low Mid {ToDb(bandPowers[1] * scale):F1} | " +
            $"High Mid {ToDb(bandPowers[2] * scale):F1} | High {ToDb(bandPowers[3] * scale):F1} " +
            $"({crossovers.x:0}/{crossovers.y:0}/{crossovers.z:0} Hz)", this);
    }

    private static double Power(Complex value) => value.Real * value.Real + value.Imaginary * value.Imaginary;
    private static double ToDb(double power) => 10 * Math.Log10(Math.Max(1e-12, power));

    private static void Transform(Complex[] samples)
    {
        for (int i = 1, reversed = 0; i < samples.Length; i++)
        {
            int bit = samples.Length / 2;
            for (; (reversed & bit) != 0; bit /= 2)
                reversed ^= bit;
            reversed ^= bit;
            if (i < reversed)
                (samples[i], samples[reversed]) = (samples[reversed], samples[i]);
        }

        for (int length = 2; length <= samples.Length; length *= 2)
        {
            int half = length / 2;
            Complex step = Complex.FromPolarCoordinates(1, -2 * Math.PI / length);
            for (int block = 0; block < samples.Length; block += length)
            {
                Complex phase = Complex.One;
                for (int i = block; i < block + half; i++)
                {
                    Complex even = samples[i];
                    Complex odd = phase * samples[i + half];
                    samples[i] = even + odd;
                    samples[i + half] = even - odd;
                    phase *= step;
                }
            }
        }
    }
}
