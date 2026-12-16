using UnityEngine;

[DisallowMultipleComponent]
[RequireComponent(typeof(CapsuleCollider))]
public sealed class FpsDemoEnemy : MonoBehaviour
{
    private static readonly int AimingParameter = Animator.StringToHash("Aiming");
    private static readonly int FireParameter = Animator.StringToHash("Fire");

    [Header("Engagement")]
    [SerializeField, Min(0f)] private float detectionDistance = 7f;
    [SerializeField, Min(0f)] private float fireDistance = 4f;
    [SerializeField, Min(0.1f)] private float fireInterval = 1.25f;
    [SerializeField] private LayerMask firingObstacles;

    [Header("Audio and Muzzle")]
    [SerializeField] private AudioSource mumbleAudio;
    [SerializeField] private GunshotEmitter gunshot;

    [Header("Shuffle Clip Pools")]
    [SerializeField] private AudioClip[] mumbleClips;
    [SerializeField] private AudioClip[] gunshotClips;

    [Header("Animation")]
    [SerializeField] private Animator weaponAnimator;

    private FpsDemoController player;
    private CapsuleCollider hitbox;
    private AudioClipShuffle mumbleShuffle;
    private AudioClipShuffle gunshotShuffle;
    private float nextShotTime;
    private bool detectedPlayer;

    private void Awake()
    {
        hitbox = GetComponent<CapsuleCollider>();
        mumbleShuffle = new AudioClipShuffle(mumbleClips);
        gunshotShuffle = new AudioClipShuffle(gunshotClips);
    }

    private void Start() => player = FindAnyObjectByType<FpsDemoController>();

    private void OnDisable()
    {
        detectedPlayer = false;
        SetAiming(false);
        if (weaponAnimator != null)
            weaponAnimator.ResetTrigger(FireParameter);
    }

    private void OnValidate()
    {
        detectionDistance = Mathf.Max(0f, detectionDistance);
        fireDistance = Mathf.Clamp(fireDistance, 0f, detectionDistance);
        fireInterval = Mathf.Max(0.1f, fireInterval);
    }

    private void OnDrawGizmosSelected()
    {
        Color previousColor = Gizmos.color;
        Gizmos.color = Color.yellow;
        Gizmos.DrawWireSphere(transform.position, detectionDistance);
        Gizmos.color = Color.red;
        Gizmos.DrawWireSphere(transform.position, fireDistance);
        Gizmos.color = previousColor;
    }

    private void Update()
    {
        if (player == null || !player.gameObject.activeInHierarchy)
        {
            detectedPlayer = false;
            SetAiming(false);
            return;
        }

        Vector3 offset = player.transform.position - transform.position;
        float distanceSquared = offset.sqrMagnitude;
        if (distanceSquared > detectionDistance * detectionDistance)
        {
            detectedPlayer = false;
            SetAiming(false);
            return;
        }

        if (!detectedPlayer)
        {
            detectedPlayer = true;
            PlayMumble();
        }

        bool inFireRange = distanceSquared <= fireDistance * fireDistance;
        SetAiming(inFireRange);
        if (!inFireRange)
            return;

        offset.y = 0f;
        if (offset.sqrMagnitude > 0.001f)
            transform.rotation = Quaternion.LookRotation(offset);

        if (gunshot == null || Time.time < nextShotTime ||
            (mumbleAudio != null && mumbleAudio.isPlaying))
            return;

        Vector3 muzzle = gunshot.transform.position;
        Vector3 aim = player.AimPosition;
        if (Physics.Linecast(muzzle, aim, firingObstacles, QueryTriggerInteraction.Ignore))
            return;

        player.LaunchProjectile(muzzle, Quaternion.LookRotation(aim - muzzle), hitbox);
        AudioClip clip = gunshotShuffle.Next();
        if (clip != null)
            gunshot.PlayGunshot(clip);
        else
            gunshot.PlayGunshot();
        if (weaponAnimator != null)
            weaponAnimator.SetTrigger(FireParameter);
        nextShotTime = Time.time + fireInterval;
    }

    private void PlayMumble()
    {
        if (mumbleAudio == null || !mumbleAudio.isActiveAndEnabled || mumbleAudio.isPlaying)
            return;

        AudioClip clip = mumbleShuffle.Next() ?? mumbleAudio.clip;
        if (clip != null)
        {
            mumbleAudio.PlayOneShot(clip);
            UnitSoundPlayback.Report(transform, mumbleAudio);
        }
    }

    private void SetAiming(bool aiming)
    {
        if (weaponAnimator != null)
            weaponAnimator.SetBool(AimingParameter, aiming);
    }
}
