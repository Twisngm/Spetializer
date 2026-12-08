using UnityEngine;

[AddComponentMenu("Audio/Spatializer Distance Attenuation")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerDistanceAttenuation : MonoBehaviour
{
    // Parameter indices, ranges and defaults match SpatializerParameters.h.
    private const int FreeFieldAttenuationIndex = 21;
    private const int AirAbsorptionIndex = 23;
    private const int AirPressureIndex = 24;
    private const int AirTemperatureIndex = 25;
    private const int AirHumidityIndex = 26;
    private const float ReferencePressureKPa = 101.325f;
    private const float MinimumPressureKPa = 20f;
    private const float MaximumPressureKPa = 120f;
    private const float ReferenceTemperatureCelsius = 20f;
    private const float ReferenceHumidityPercent = 50f;

    [SerializeField] private bool airAbsorption = false;
    [SerializeField, Range(MinimumPressureKPa, MaximumPressureKPa)]
    [Tooltip("Local absolute atmospheric pressure in kPa.")]
    private float airPressure = ReferencePressureKPa;
    [SerializeField] private bool overrideTemperatureAndHumidity;
    [SerializeField, Range(-20f, 50f)]
    [Tooltip("Air temperature in degrees Celsius.")]
    private float airTemperature = ReferenceTemperatureCelsius;
    [SerializeField, Range(0f, 100f)]
    [Tooltip("Relative humidity as a percentage.")]
    private float airHumidity = ReferenceHumidityPercent;

    private AudioSource audioSource;

    private void OnEnable()
    {
        audioSource = GetComponent<AudioSource>();
        ApplySettings(true);
    }

    private void Update()
    {
        // The native spatializer may be created or recreated after OnEnable.
        ApplySettings(true);
    }

    private void OnDisable()
    {
        ApplySettings(false);
    }

    private void ApplySettings(bool enabled)
    {
        if (audioSource == null || !audioSource.spatialize)
            return;

        audioSource.SetSpatializerFloat(FreeFieldAttenuationIndex, enabled ? 1f : 0f);
        if (enabled && airAbsorption)
        {
            audioSource.SetSpatializerFloat(AirPressureIndex, airPressure);
            audioSource.SetSpatializerFloat(AirTemperatureIndex,
                overrideTemperatureAndHumidity ? airTemperature : ReferenceTemperatureCelsius);
            audioSource.SetSpatializerFloat(AirHumidityIndex,
                overrideTemperatureAndHumidity ? airHumidity : ReferenceHumidityPercent);
        }
        audioSource.SetSpatializerFloat(AirAbsorptionIndex, enabled && airAbsorption ? 1f : 0f);
    }
}
