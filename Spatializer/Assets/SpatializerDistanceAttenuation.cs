using UnityEngine;
using static SpatializerSource;

[AddComponentMenu("")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerDistanceAttenuation : MonoBehaviour
{
    public const float ReferencePressureKPa = SpatializerSource.ReferencePressureKPa;
    public const float MinimumPressureKPa = SpatializerSource.MinimumPressureKPa;
    public const float MaximumPressureKPa = SpatializerSource.MaximumPressureKPa;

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
        if (audioSource == null || !audioSource.spatialize || IsManaging(audioSource))
            return;

        ApplyPropagation(audioSource, enabled, enabled && airAbsorption, airPressure,
            overrideTemperatureAndHumidity ? airTemperature : ReferenceTemperatureCelsius,
            overrideTemperatureAndHumidity ? airHumidity : ReferenceHumidityPercent);
    }
}
