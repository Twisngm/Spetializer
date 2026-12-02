using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

[DisallowMultipleComponent]
[RequireComponent(typeof(Camera))]
public sealed class ObservationViewToggle : MonoBehaviour
{
    private const int PreviewWidth = 640;
    private const int PreviewHeight = 360;

    [SerializeField] private Camera observationCamera;
    [SerializeField] private RawImage previewImage;

    private Camera firstPersonCamera;
    private RenderTexture previewTexture;
    private RenderTexture previousFirstPersonTarget;
    private RenderTexture previousObservationTarget;
    private Texture previousPreviewTexture;
    private bool observationWasEnabled;
    private bool previewWasEnabled;
    private bool observationIsPrimary;

    private void OnEnable()
    {
        firstPersonCamera = GetComponent<Camera>();
        if (observationCamera == null || observationCamera == firstPersonCamera || previewImage == null)
            return;

        previewTexture = new RenderTexture(PreviewWidth, PreviewHeight, 24)
        {
            name = "Camera preview",
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        if (!previewTexture.Create())
        {
            Destroy(previewTexture);
            previewTexture = null;
            return;
        }

        previousFirstPersonTarget = firstPersonCamera.targetTexture;
        previousObservationTarget = observationCamera.targetTexture;
        previousPreviewTexture = previewImage.texture;
        observationWasEnabled = observationCamera.enabled;
        previewWasEnabled = previewImage.enabled;

        observationIsPrimary = false;
        ApplyViewTargets();
        observationCamera.enabled = true;
        previewImage.texture = previewTexture;
        previewImage.enabled = true;
    }

    private void OnDisable()
    {
        if (previewTexture == null)
            return;

        if (firstPersonCamera != null)
            firstPersonCamera.targetTexture = previousFirstPersonTarget;
        if (observationCamera != null)
        {
            observationCamera.targetTexture = previousObservationTarget;
            observationCamera.enabled = observationWasEnabled;
        }
        if (previewImage != null)
        {
            previewImage.texture = previousPreviewTexture;
            previewImage.enabled = previewWasEnabled;
        }

        previewTexture.Release();
        Destroy(previewTexture);
        previewTexture = null;
    }

    private void Update()
    {
        if (previewTexture == null || observationCamera == null || Keyboard.current?.tabKey.wasPressedThisFrame != true)
            return;

        observationIsPrimary = !observationIsPrimary;
        ApplyViewTargets();
    }

    private void ApplyViewTargets()
    {
        firstPersonCamera.targetTexture = observationIsPrimary ? previewTexture : null;
        observationCamera.targetTexture = observationIsPrimary ? null : previewTexture;
    }
}
