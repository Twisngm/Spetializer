using UnityEngine;

[AddComponentMenu("Audio/Spatializer Distance Attenuation")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerDistanceAttenuation : MonoBehaviour
{
    // Indices and pressure limits match SpatializerParameters.h.
    private const int FreeFieldAttenuationIndex = 21;
    private const int AirAbsorptionIndex = 23;
    private const int AirPressureIndex = 24;
    private const float ReferencePressureKPa = 101.325f;
    private const float MinimumPressureKPa = 20f;
    private const float MaximumPressureKPa = 120f;

    [SerializeField] private bool airAbsorption = false;
    [SerializeField, Range(MinimumPressureKPa, MaximumPressureKPa)]
    [Tooltip("Local absolute atmospheric pressure in kPa.")]
    private float airPressure = ReferencePressureKPa;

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
            audioSource.SetSpatializerFloat(AirPressureIndex, airPressure);
        audioSource.SetSpatializerFloat(AirAbsorptionIndex, enabled && airAbsorption ? 1f : 0f);
    }
}
