using UnityEngine;
using static SpatializerSource;

[AddComponentMenu("")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatializerBands : MonoBehaviour
{
    public const float DefaultGain = DefaultBandGain;
    public const float DefaultSaturationDrive = SpatializerSource.DefaultSaturationDrive;
    public const float DefaultSaturationWet = SpatializerSource.DefaultSaturationWet;
    public const float DefaultLowCrossover = SpatializerSource.DefaultLowCrossover;
    public const float DefaultMidCrossover = SpatializerSource.DefaultMidCrossover;
    public const float DefaultHighCrossover = SpatializerSource.DefaultHighCrossover;

    [SerializeField] private bool enableFourBandProcessing = false;

    [Header("Crossover frequencies")]
    [SerializeField, Range(20f, 20000f)] private float lowCrossover = DefaultLowCrossover;
    [SerializeField, Range(20f, 20000f)] private float midCrossover = DefaultMidCrossover;
    [SerializeField, Range(20f, 20000f)] private float highCrossover = DefaultHighCrossover;

    [Header("Band effects")]
    [SerializeField] private BandSettings low = new BandSettings();
    [SerializeField] private BandSettings lowMid = new BandSettings();
    [SerializeField] private BandSettings highMid = new BandSettings();
    [SerializeField] private BandSettings high = new BandSettings();

    [Header("Movement")]
    [Tooltip("Pan, spatial blend and output gain interpolation time. Set to 0 for immediate changes.")]
    [SerializeField, Range(0f, 100f)] private float motionSmoothingMs = DefaultMotionSmoothingMs;

    private AudioSource audioSource;

    internal Vector3 GetEffectiveCrossovers(int sampleRate) =>
        SpatializerSource.GetEffectiveCrossovers(sampleRate, lowCrossover, midCrossover, highCrossover);

    private void OnEnable()
    {
        ValidateSettings();
        audioSource = GetComponent<AudioSource>();
        if (!IsManaging(audioSource))
            audioSource.spatialize = true;
        ApplySettings();
    }

    private void OnValidate() { ValidateSettings(); }

    private void Update()
    {
        // AudioSource가 Spatializer 인스턴스를 생성하거나 재생성한 뒤에도 설정값을 받아오기
        ApplySettings();
    }

    private void OnDisable()
    {
        if (audioSource == null || !audioSource.spatialize || IsManaging(audioSource)) return;
        audioSource.SetSpatializerFloat(FourBandEnableIndex, 0f);
        audioSource.SetSpatializerFloat(MotionSmoothingIndex, DefaultMotionSmoothingMs);
    }

    private void ValidateSettings()
    {
        ValidateCrossovers(ref lowCrossover, ref midCrossover, ref highCrossover);
        motionSmoothingMs = FiniteClamp(motionSmoothingMs, 0f, 100f, DefaultMotionSmoothingMs);
        ValidateBand(ref low);
        ValidateBand(ref lowMid);
        ValidateBand(ref highMid);
        ValidateBand(ref high);
    }

    private void ApplySettings()
    {
        if (audioSource == null || !audioSource.spatialize || IsManaging(audioSource)) return;
        ApplyCrossovers(audioSource, lowCrossover, midCrossover, highCrossover);
        ApplyBand(audioSource, 0, low);
        ApplyBand(audioSource, 1, lowMid);
        ApplyBand(audioSource, 2, highMid);
        ApplyBand(audioSource, 3, high);
        audioSource.SetSpatializerFloat(MotionSmoothingIndex, motionSmoothingMs);
        audioSource.SetSpatializerFloat(FourBandEnableIndex, enableFourBandProcessing ? 1f : 0f);
    }
}
