using UnityEngine;
using UnityEngine.InputSystem;

[DisallowMultipleComponent]
[RequireComponent(typeof(Camera))]
public sealed class ObservationViewToggle : MonoBehaviour
{
    [SerializeField] private Camera observationCamera;

    private Camera firstPersonCamera;

    private void Awake()
    {
        firstPersonCamera = GetComponent<Camera>();
    }

    private void Update()
    {
        if (observationCamera == null || Keyboard.current?.tabKey.wasPressedThisFrame != true)
            return;

        bool showObservation = !observationCamera.enabled;
        firstPersonCamera.enabled = !showObservation;
        observationCamera.enabled = showObservation;
    }
}
