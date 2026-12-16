using System;
using UnityEngine;

internal static class UnitSoundPlayback
{
    internal static event Action<Transform, AudioSource> Played;

    internal static bool IsAudible(AudioSource source) =>
        source != null && source.isActiveAndEnabled && !source.mute && source.volume > 0f &&
        AudioListener.volume > 0f && (!AudioListener.pause || source.ignoreListenerPause);

    internal static void Report(Transform unit, AudioSource source)
    {
        if (unit != null && IsAudible(source))
            Played?.Invoke(unit, source);
    }
}
