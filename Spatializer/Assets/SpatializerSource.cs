using System;
using UnityEngine;

[AddComponentMenu("Audio/Spatializer Source")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerSource : MonoBehaviour
{
    // Match NativeCode/SpatializerParameters.h.
    internal const int OutputGainIndex = 3;
    internal const int FourBandEnableIndex = 4;
    private const int LowCrossoverIndex = 5;
    private const int BandGainIndex = 8;
    private const int BandDriveIndex = 12;
    private const int BandWetIndex = 16;
    internal const int MotionSmoothingIndex = 20;
    private const int FreeFieldAttenuationIndex = 21;
    private const int AirAbsorptionIndex = 23;
    private const int AirPressureIndex = 24;
    private const int AirTemperatureIndex = 25;
    private const int AirHumidityIndex = 26;

    public const float DefaultBandGain = 1f;
    public const float DefaultSaturationDrive = 1f;
    public const float DefaultSaturationWet = 0f;
    public const float DefaultLowCrossover = 250f;
    public const float DefaultMidCrossover = 2000f;
    public const float DefaultHighCrossover = 6000f;
    public const float DefaultMotionSmoothingMs = 5f;
    public const float NativeOutputGain = 2f;
    public const float ReferencePressureKPa = 101.325f;
    public const float MinimumPressureKPa = 20f;
    public const float MaximumPressureKPa = 120f;
    internal const float ReferenceTemperatureCelsius = 20f;
    internal const float ReferenceHumidityPercent = 50f;

    public enum DistanceAttenuation { UnityRolloff, FreeField }

    [Serializable]
    private sealed class OutputSettings
    {
        [Range(0f, 4f)]
        [Tooltip("Linear output gain. 1 is unity gain and 0 mutes the source.")]
        public float gain = 1f;
    }

    [Serializable]
    internal sealed class BandSettings
    {
        [Range(0f, 4f)] public float gain = DefaultBandGain;
        [Range(1f, 8f)] public float saturationDrive = DefaultSaturationDrive;
        [Range(0f, 1f)] public float saturationWet = DefaultSaturationWet;

        public void Validate()
        {
            gain = FiniteClamp(gain, 0f, 4f, DefaultBandGain);
            saturationDrive = FiniteClamp(saturationDrive, 1f, 8f, DefaultSaturationDrive);
            saturationWet = FiniteClamp(saturationWet, 0f, 1f, DefaultSaturationWet);
        }
    }

    [Serializable]
    private sealed class FourBandSettings
    {
        public bool enableFourBandProcessing;
        [Range(20f, 20000f)] public float lowCrossover = DefaultLowCrossover;
        [Range(20f, 20000f)] public float midCrossover = DefaultMidCrossover;
        [Range(20f, 20000f)] public float highCrossover = DefaultHighCrossover;
        public BandSettings low = new BandSettings();
        public BandSettings lowMid = new BandSettings();
        public BandSettings highMid = new BandSettings();
        public BandSettings high = new BandSettings();

        public void Validate()
        {
            ValidateCrossovers(ref lowCrossover, ref midCrossover, ref highCrossover);
            ValidateBand(ref low);
            ValidateBand(ref lowMid);
            ValidateBand(ref highMid);
            ValidateBand(ref high);
        }
    }

    [Serializable]
    private sealed class PropagationSettings
    {
        public DistanceAttenuation distanceAttenuation;
        public bool airAbsorption;
        [Range(MinimumPressureKPa, MaximumPressureKPa)] public float airPressure = ReferencePressureKPa;
        public bool overrideTemperatureAndHumidity;
        [Range(-20f, 50f)] public float airTemperature = ReferenceTemperatureCelsius;
        [Range(0f, 100f)] public float airHumidity = ReferenceHumidityPercent;

        public void Validate()
        {
            airPressure = FiniteClamp(airPressure, MinimumPressureKPa, MaximumPressureKPa, ReferencePressureKPa);
            airTemperature = FiniteClamp(airTemperature, -20f, 50f, ReferenceTemperatureCelsius);
            airHumidity = FiniteClamp(airHumidity, 0f, 100f, ReferenceHumidityPercent);
        }
    }

    [Serializable]
    private sealed class AdvancedSettings
    {
        [Range(0f, 100f)]
        [Tooltip("Interpolation time for panning, spatial blend, output gain, distance gain and air absorption.")]
        public float motionSmoothingMs = DefaultMotionSmoothingMs;
    }

    [SerializeField] private OutputSettings output = new OutputSettings();
    [SerializeField] private FourBandSettings fourBand = new FourBandSettings();
    [SerializeField] private PropagationSettings propagation = new PropagationSettings();
    [SerializeField] private AdvancedSettings advanced = new AdvancedSettings();
    private AudioSource audioSource;

    private void OnEnable()
    {
        audioSource = GetComponent<AudioSource>();
        ValidateSettings();
        ApplySettings();
    }

    private void OnValidate() => ValidateSettings();

    // Unity can create or recreate the native effect after OnEnable.
    private void Update() => ApplySettings();

    private void OnDisable()
    {
        if (audioSource == null || !audioSource.spatialize) return;
        audioSource.SetSpatializerFloat(OutputGainIndex, NativeOutputGain);
        audioSource.SetSpatializerFloat(FourBandEnableIndex, 0f);
        audioSource.SetSpatializerFloat(MotionSmoothingIndex, DefaultMotionSmoothingMs);
        ApplyPropagation(audioSource, false, false, ReferencePressureKPa,
            ReferenceTemperatureCelsius, ReferenceHumidityPercent);
    }

    private void ValidateSettings()
    {
        output ??= new OutputSettings();
        fourBand ??= new FourBandSettings();
        propagation ??= new PropagationSettings();
        advanced ??= new AdvancedSettings();
        output.gain = FiniteClamp(output.gain, 0f, 4f, 1f);
        fourBand.Validate();
        propagation.Validate();
        advanced.motionSmoothingMs = FiniteClamp(advanced.motionSmoothingMs, 0f, 100f, DefaultMotionSmoothingMs);
    }

    private void ApplySettings()
    {
        if (audioSource == null || !audioSource.spatialize) return;

        audioSource.SetSpatializerFloat(OutputGainIndex, output.gain);
        ApplyCrossovers(audioSource, fourBand.lowCrossover, fourBand.midCrossover, fourBand.highCrossover);
        ApplyBand(audioSource, 0, fourBand.low);
        ApplyBand(audioSource, 1, fourBand.lowMid);
        ApplyBand(audioSource, 2, fourBand.highMid);
        ApplyBand(audioSource, 3, fourBand.high);
        audioSource.SetSpatializerFloat(FourBandEnableIndex, fourBand.enableFourBandProcessing ? 1f : 0f);
        audioSource.SetSpatializerFloat(MotionSmoothingIndex, advanced.motionSmoothingMs);
        ApplyPropagation(audioSource, propagation.distanceAttenuation == DistanceAttenuation.FreeField,
            propagation.airAbsorption, propagation.airPressure,
            propagation.overrideTemperatureAndHumidity ? propagation.airTemperature : ReferenceTemperatureCelsius,
            propagation.overrideTemperatureAndHumidity ? propagation.airHumidity : ReferenceHumidityPercent);
    }

    internal Vector3 GetEffectiveCrossovers(int sampleRate) =>
        GetEffectiveCrossovers(sampleRate, fourBand.lowCrossover, fourBand.midCrossover, fourBand.highCrossover);

    internal static Vector3 GetEffectiveCrossovers(int sampleRate, float low, float mid, float high)
    {
        // Match the sample-rate-dependent limits in SpatializerDSP::SanitizeCrossovers.
        float maximum = Mathf.Clamp(sampleRate * 0.45f, 80f, 20000f);
        float lowHz = Mathf.Clamp(low, 20f, maximum - 2f);
        float midHz = Mathf.Clamp(mid, lowHz + 1f, maximum - 1f);
        return new Vector3(lowHz, midHz, Mathf.Clamp(high, midHz + 1f, maximum));
    }

    internal static bool IsManaging(AudioSource source) =>
        source.TryGetComponent(out SpatializerSource settings) && settings.isActiveAndEnabled;

    internal static void ValidateCrossovers(ref float low, ref float mid, ref float high)
    {
        low = FiniteClamp(low, 20f, 19998f, DefaultLowCrossover);
        mid = FiniteClamp(mid, low + 1f, 19999f, DefaultMidCrossover);
        high = FiniteClamp(high, mid + 1f, 20000f, DefaultHighCrossover);
    }

    internal static void ValidateBand(ref BandSettings band)
    {
        band ??= new BandSettings();
        band.Validate();
    }

    internal static void ApplyCrossovers(AudioSource source, float low, float mid, float high)
    {
        source.SetSpatializerFloat(LowCrossoverIndex, low);
        source.SetSpatializerFloat(LowCrossoverIndex + 1, mid);
        source.SetSpatializerFloat(LowCrossoverIndex + 2, high);
    }

    internal static void ApplyBand(AudioSource source, int band, BandSettings settings)
    {
        source.SetSpatializerFloat(BandGainIndex + band, settings.gain);
        source.SetSpatializerFloat(BandDriveIndex + band, settings.saturationDrive);
        source.SetSpatializerFloat(BandWetIndex + band, settings.saturationWet);
    }

    internal static void ApplyPropagation(AudioSource source, bool freeField, bool airAbsorption, float pressure,
        float temperature, float humidity)
    {
        source.SetSpatializerFloat(FreeFieldAttenuationIndex, freeField ? 1f : 0f);
        if (airAbsorption)
        {
            source.SetSpatializerFloat(AirPressureIndex, pressure);
            source.SetSpatializerFloat(AirTemperatureIndex, temperature);
            source.SetSpatializerFloat(AirHumidityIndex, humidity);
        }
        source.SetSpatializerFloat(AirAbsorptionIndex, airAbsorption ? 1f : 0f);
    }

    internal static float FiniteClamp(float value, float minimum, float maximum, float fallback) =>
        Mathf.Clamp(float.IsNaN(value) || float.IsInfinity(value) ? fallback : value, minimum, maximum);
}
