using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Pool;
using UnityEngine.SceneManagement;

[DisallowMultipleComponent]
[RequireComponent(typeof(CharacterController))]
public sealed class FpsDemoController : MonoBehaviour
{
    private const int PrewarmedProjectileCount = 16;

    [SerializeField] private Camera view;
    [SerializeField] private Transform muzzle;
    [SerializeField] private FpsDemoProjectile projectilePrefab;
    [SerializeField, Min(0f)] private float moveSpeed = 5f;
    [SerializeField, Min(0f)] private float runSpeed = 8f;
    [SerializeField, Min(0f)] private float lookSensitivity = 0.12f;
    [SerializeField, Min(0.01f)] private float projectileSpeed = 18f;
    [SerializeField, Min(0.01f)] private float projectileLifetime = 2f;

    [Header("Audio Sources")]
    [SerializeField] private AudioSource walkAudio;
    [SerializeField] private AudioSource runAudio;
    [SerializeField] private AudioSource fireAudio;

    [Header("Shuffle Clip Pools")]
    [SerializeField] private AudioClip[] walkClips;
    [SerializeField] private AudioClip[] runClips;
    [SerializeField] private AudioClip[] fireClips;

    private CharacterController character;
    private AudioClipShuffle walkShuffle;
    private AudioClipShuffle runShuffle;
    private AudioClipShuffle fireShuffle;
    private GameObject projectileRoot;
    private ObjectPool<FpsDemoProjectile> projectilePool;
    private Vector3 spawnPosition;
    private float pitch;
    private float verticalSpeed;

    internal Vector3 AimPosition => view.transform.position;

    private void Awake()
    {
        character = GetComponent<CharacterController>();
        walkShuffle = new AudioClipShuffle(walkClips);
        runShuffle = new AudioClipShuffle(runClips);
        fireShuffle = new AudioClipShuffle(fireClips);
        spawnPosition = transform.position;
        pitch = Mathf.DeltaAngle(0f, view.transform.localEulerAngles.x);

        projectileRoot = new GameObject("Demo Projectiles");
        if (projectileRoot.scene != gameObject.scene)
            SceneManager.MoveGameObjectToScene(projectileRoot, gameObject.scene);

        projectilePool = new ObjectPool<FpsDemoProjectile>(
            CreateProjectile,
            actionOnRelease: projectile => projectile.gameObject.SetActive(false),
            actionOnDestroy: projectile =>
            {
                if (projectile != null)
                    Destroy(projectile.gameObject);
            },
            defaultCapacity: PrewarmedProjectileCount,
            maxSize: 64);

        var prewarmed = new FpsDemoProjectile[PrewarmedProjectileCount];
        for (int i = 0; i < prewarmed.Length; i++)
            prewarmed[i] = projectilePool.Get();
        foreach (var projectile in prewarmed)
            projectilePool.Release(projectile);
    }

    private void OnEnable() => SetCursorCaptured(true);

    private void OnDisable()
    {
        SetCursorCaptured(false);
        SetMovementAudio(walkAudio, walkShuffle, false);
        SetMovementAudio(runAudio, runShuffle, false);
    }

    private void OnDestroy()
    {
        projectilePool?.Dispose();
        Destroy(projectileRoot);
    }

    private void Update()
    {
        var keyboard = Keyboard.current;
        var mouse = Mouse.current;

        if (keyboard?.escapeKey.wasPressedThisFrame == true)
        {
            SetCursorCaptured(false);
            Move(null);
            return;
        }

        bool clicked = mouse?.leftButton.wasPressedThisFrame == true;
        if (Cursor.lockState != CursorLockMode.Locked)
        {
            if (clicked)
                SetCursorCaptured(true);
            Move(null);
            return;
        }

        UpdateControls(keyboard, mouse, clicked);
    }

    private void UpdateControls(Keyboard keyboard, Mouse mouse, bool firePressed)
    {
        if (mouse != null)
            Look(mouse.delta.ReadValue());

        Move(keyboard);

        if (firePressed)
            Fire();
    }

    private void Look(Vector2 mouseDelta)
    {
        transform.Rotate(0f, mouseDelta.x * lookSensitivity, 0f, Space.World);
        pitch = Mathf.Clamp(pitch - mouseDelta.y * lookSensitivity, -85f, 85f);
        view.transform.localRotation = Quaternion.Euler(pitch, 0f, 0f);
    }

    private void Move(Keyboard keyboard)
    {
        Vector2 input = Vector2.zero;
        bool isRunning = false;
        if (keyboard != null)
        {
            input.x = (keyboard.dKey.isPressed ? 1f : 0f) - (keyboard.aKey.isPressed ? 1f : 0f);
            input.y = (keyboard.wKey.isPressed ? 1f : 0f) - (keyboard.sKey.isPressed ? 1f : 0f);
            input = Vector2.ClampMagnitude(input, 1f);
            isRunning = keyboard.leftShiftKey.isPressed || keyboard.rightShiftKey.isPressed;
        }

        float deltaTime = Time.deltaTime;
        verticalSpeed = character.isGrounded ? -2f : verticalSpeed + Physics.gravity.y * deltaTime;
        float speed = isRunning ? runSpeed : moveSpeed;
        Vector3 velocity = (transform.right * input.x + transform.forward * input.y) * speed;
        velocity.y = verticalSpeed;
        character.Move(velocity * deltaTime);

        Vector3 actualVelocity = character.velocity;
        bool movingOnGround = character.isGrounded && input != Vector2.zero &&
            new Vector2(actualVelocity.x, actualVelocity.z).sqrMagnitude > 0.01f;
        SetMovementAudio(walkAudio, walkShuffle, movingOnGround && !isRunning);
        SetMovementAudio(runAudio, runShuffle, movingOnGround && isRunning);

        if (transform.position.y < spawnPosition.y - 6f)
        {
            character.enabled = false;
            transform.position = spawnPosition;
            character.enabled = true;
            verticalSpeed = 0f;
        }
    }

    private FpsDemoProjectile CreateProjectile()
    {
        var projectile = Instantiate(projectilePrefab, projectileRoot.transform);
        projectile.gameObject.SetActive(false);
        projectile.Initialize(projectilePool);
        return projectile;
    }

    private void Fire()
    {
        Transform aim = view.transform;
        Vector3 origin = muzzle != null ? muzzle.position : aim.position;
        Quaternion rotation = aim.rotation;

        if (muzzle != null)
        {
            if (Physics.Linecast(aim.position, origin, Physics.AllLayers, QueryTriggerInteraction.Ignore))
                return;

            float range = projectileSpeed * projectileLifetime;
            Vector3 aimPoint = Physics.Raycast(aim.position, aim.forward, out var hit, range,
                Physics.AllLayers, QueryTriggerInteraction.Ignore)
                ? hit.point
                : aim.position + aim.forward * range;
            Vector3 direction = aimPoint - origin;
            if (Vector3.Dot(direction, aim.forward) > 0f)
                rotation = Quaternion.LookRotation(direction, aim.up);
        }

        LaunchProjectile(origin, rotation, character);

        if (fireAudio != null && fireAudio.isActiveAndEnabled)
        {
            AudioClip clip = fireShuffle.Next() ?? fireAudio.clip;
            if (clip != null)
                fireAudio.PlayOneShot(clip);
        }
    }

    internal void LaunchProjectile(Vector3 origin, Quaternion rotation, Collider shooter)
    {
        var projectile = projectilePool.Get();
        projectile.Launch(origin, rotation, shooter, projectileSpeed, projectileLifetime);
    }

    private static void SetMovementAudio(AudioSource source, AudioClipShuffle shuffle, bool shouldPlay)
    {
        if (source == null || !source.isActiveAndEnabled)
            return;

        if (!shouldPlay)
        {
            if (source.isPlaying)
                source.Stop();
        }
        else if (!source.isPlaying)
        {
            AudioClip clip = shuffle.Next();
            if (clip != null)
                source.PlayOneShot(clip);
            else if (source.clip != null)
                source.Play();
        }
    }

    private static void SetCursorCaptured(bool captured)
    {
        Cursor.lockState = captured ? CursorLockMode.Locked : CursorLockMode.None;
        Cursor.visible = !captured;
    }
}
