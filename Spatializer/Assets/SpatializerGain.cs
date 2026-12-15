using UnityEngine;
using static SpatializerSource;

[AddComponentMenu("")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerGain : MonoBehaviour
{
    [SerializeField, Range(0f, 4f)]
    [Tooltip("Linear output gain: 0 = mute, 1 = original level, 2 = double amplitude.")]
    private float gain = NativeOutputGain;

    private AudioSource audioSource;

    private void OnEnable()
    {
        audioSource = GetComponent<AudioSource>();
        if (!IsManaging(audioSource))
            audioSource.spatialize = true;
        ApplyGain();
    }

    private void OnValidate()
    {
        gain = FiniteClamp(gain, 0f, 4f, NativeOutputGain);
    }

    private void Update()
    {
        ApplyGain();
    }

    private void ApplyGain()
    {
        if (audioSource == null || !audioSource.spatialize || IsManaging(audioSource))
            return;
        audioSource.SetSpatializerFloat(OutputGainIndex, gain);
    }
}
