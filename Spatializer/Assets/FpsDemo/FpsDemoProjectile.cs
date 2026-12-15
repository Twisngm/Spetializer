using UnityEngine;
using UnityEngine.Pool;

[DisallowMultipleComponent]
[RequireComponent(typeof(Rigidbody), typeof(CapsuleCollider))]
public sealed class FpsDemoProjectile : MonoBehaviour
{
    // Unity's capsule mesh points along local Y.
    private static readonly Quaternion CapsuleForward = Quaternion.Euler(90f, 0f, 0f);

    private Rigidbody body;
    private CapsuleCollider capsule;
    private Collider shooter;
    private IObjectPool<FpsDemoProjectile> pool;
    private float expiresAt;
    private bool inFlight;

    private void Awake()
    {
        body = GetComponent<Rigidbody>();
        capsule = GetComponent<CapsuleCollider>();
    }

    internal void Initialize(IObjectPool<FpsDemoProjectile> owner) => pool = owner;

    internal void Launch(Vector3 origin, Quaternion rotation, Collider shooter, float speed, float lifetime)
    {
        transform.SetPositionAndRotation(origin, rotation * CapsuleForward);
        this.shooter = shooter;
        expiresAt = Time.time + lifetime;
        inFlight = true;
        gameObject.SetActive(true);
        Physics.IgnoreCollision(capsule, shooter);
        body.linearVelocity = rotation * Vector3.forward * speed;
    }

    private void Update()
    {
        if (inFlight && Time.time >= expiresAt)
            ReturnToPool();
    }

    private void OnCollisionEnter(Collision collision)
    {
        if (inFlight)
            ReturnToPool();
    }

    private void ReturnToPool()
    {
        inFlight = false;
        if (shooter != null && shooter.enabled && shooter.gameObject.activeInHierarchy)
            Physics.IgnoreCollision(capsule, shooter, false);
        shooter = null;
        body.linearVelocity = Vector3.zero;
        body.angularVelocity = Vector3.zero;
        pool.Release(this);
    }
}
