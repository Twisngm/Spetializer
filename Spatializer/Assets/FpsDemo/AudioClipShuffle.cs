using System.Collections.Generic;
using UnityEngine;

internal sealed class AudioClipShuffle
{
    private readonly List<AudioClip> clips = new();
    private int nextIndex;
    private AudioClip lastClip;

    public AudioClipShuffle(AudioClip[] playlist)
    {
        if (playlist == null)
            return;

        foreach (var clip in playlist)
            if (clip != null && !clips.Contains(clip))
                clips.Add(clip);

        nextIndex = clips.Count;
    }

    public AudioClip Next()
    {
        if (clips.Count == 0)
            return null;

        if (nextIndex == clips.Count)
        {
            for (int i = clips.Count - 1; i > 0; i--)
            {
                int j = Random.Range(0, i + 1);
                (clips[i], clips[j]) = (clips[j], clips[i]);
            }

            // Avoid repeating the last clip when a new cycle begins.
            if (clips.Count > 1 && clips[0] == lastClip)
            {
                int j = Random.Range(1, clips.Count);
                (clips[0], clips[j]) = (clips[j], clips[0]);
            }

            nextIndex = 0;
        }

        lastClip = clips[nextIndex++];
        return lastClip;
    }
}
