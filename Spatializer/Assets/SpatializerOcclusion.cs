using System.Collections.Generic;
using UnityEngine;

[AddComponentMenu("Audio/Spatializer Occlusion")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioListener))]
public sealed class SpatializerOcclusion : MonoBehaviour
{
    // Native parameter indices match SpatializerParameters.h.
    private const int OcclusionIndex = 27;
    private const int PreOcclusionPowerIndex = 28;
    private const float MinimumPower = 0.000001f; // -60 dBFS RMS
    private const double SourceRefreshSeconds = 0.25;
    private const double RaycastIntervalSeconds = 0.05;

    [SerializeField] private LayerMask occluderLayers = Physics.DefaultRaycastLayers;

    private sealed class SourceState
    {
        public double NextRaycast;
        public float Amount;
        public bool MeterEnabled;
    }

    private readonly Dictionary<AudioSource, SourceState> sources = new();
    private readonly List<AudioSource> destroyedSources = new();
    private AudioListener listener;
    private double nextSourceRefresh;

    internal bool IsOcclusionActive => isActiveAndEnabled && listener != null && listener.isActiveAndEnabled;

    internal bool IsPathBlocked(Vector3 from, Vector3 to) =>
        Physics.Linecast(from, to, occluderLayers, QueryTriggerInteraction.Ignore);

    private void OnEnable()
    {
        listener = GetComponent<AudioListener>();
        nextSourceRefresh = 0;
    }

    private void OnDisable() => ClearSources();

    private void LateUpdate()
    {
        if (!listener.isActiveAndEnabled)
        {
            ClearSources();
            return;
        }

        double now = Time.unscaledTimeAsDouble;
        if (now >= nextSourceRefresh)
        {
            foreach (var source in sources.Keys)
                if (source == null)
                    destroyedSources.Add(source);
            foreach (var source in destroyedSources)
                sources.Remove(source);
            destroyedSources.Clear();

            foreach (var source in FindObjectsByType<AudioSource>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                if (!sources.ContainsKey(source))
                    sources.Add(source, new SourceState());

            nextSourceRefresh = now + SourceRefreshSeconds;
        }

        Vector3 origin = listener.transform.position;
        foreach (var entry in sources)
        {
            var source = entry.Key;
            var state = entry.Value;
            if (source == null)
                continue;

            if (!source.isActiveAndEnabled || !source.spatialize || !source.isPlaying || source.isVirtual ||
                source.mute || source.spatialBlend <= 0f)
            {
                DisableMeter(source, state);
                continue;
            }

            if (!source.GetSpatializerFloat(PreOcclusionPowerIndex, out float power) || !(power > MinimumPower))
            {
                state.NextRaycast = 0;
                state.Amount = 0f;
            }
            else if (now >= state.NextRaycast)
            {
                state.Amount = IsPathBlocked(origin, source.transform.position) ? 1f : 0f;
                state.NextRaycast = now + RaycastIntervalSeconds;
            }

            // Reapply the command when Unity recreates the per-source native effect.
            state.MeterEnabled = source.SetSpatializerFloat(OcclusionIndex, state.Amount);
        }
    }

    private void ClearSources()
    {
        foreach (var entry in sources)
            if (entry.Key != null)
                DisableMeter(entry.Key, entry.Value);
        sources.Clear();
        destroyedSources.Clear();
        nextSourceRefresh = 0;
    }

    private static void DisableMeter(AudioSource source, SourceState state)
    {
        if (state.MeterEnabled)
            source.SetSpatializerFloat(OcclusionIndex, -1f);
        state.MeterEnabled = false;
        state.NextRaycast = 0;
        state.Amount = 0f;
    }
}
