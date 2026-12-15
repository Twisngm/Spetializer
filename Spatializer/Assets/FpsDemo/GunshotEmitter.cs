using System;
using UnityEngine;
using UnityEngine.InputSystem;

[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class GunshotEmitter : MonoBehaviour
{
    internal static event Action<GunshotEmitter, Transform, Vector3> Fired;

    [Tooltip("Shooter root, for weapon audio sources outside the shooter's hierarchy.")]
    [SerializeField] private Transform owner;
    [Tooltip("Optional keyboard trigger for testing in the demo.")]
    [SerializeField] private Key demoTrigger = Key.None;

    private AudioSource audioSource;

    private void Awake() => audioSource = GetComponent<AudioSource>();

    private void Update()
    {
        if (demoTrigger != Key.None && Keyboard.current?[demoTrigger].wasPressedThisFrame == true)
            PlayGunshot();
    }

    public void PlayGunshot()
    {
        if (audioSource != null)
            PlayGunshot(audioSource.clip);
    }

    public void PlayGunshot(AudioClip clip)
    {
        if (!isActiveAndEnabled || audioSource == null || !audioSource.isActiveAndEnabled || clip == null)
            return;

        audioSource.PlayOneShot(clip);
        if (!audioSource.mute && audioSource.volume > 0f && AudioListener.volume > 0f &&
            (!AudioListener.pause || audioSource.ignoreListenerPause))
            Fired?.Invoke(this, owner, audioSource.transform.position);
    }
}
