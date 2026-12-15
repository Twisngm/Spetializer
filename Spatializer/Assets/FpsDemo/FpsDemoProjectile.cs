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
    private IObjectPool<FpsDemoProjectile> pool;
    private float expiresAt;
    private bool inFlight;

    private void Awake()
    {
        body = GetComponent<Rigidbody>();
        capsule = GetComponent<CapsuleCollider>();
    }

    internal void Initialize(IObjectPool<FpsDemoProjectile> owner) => pool = owner;

    internal void Launch(Transform aim, Collider shooter, float speed, float lifetime)
    {
        transform.SetPositionAndRotation(aim.position, aim.rotation * CapsuleForward);
        expiresAt = Time.time + lifetime;
        inFlight = true;
        gameObject.SetActive(true);
        Physics.IgnoreCollision(capsule, shooter);
        body.linearVelocity = aim.forward * speed;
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
        body.linearVelocity = Vector3.zero;
        body.angularVelocity = Vector3.zero;
        pool.Release(this);
    }
}
