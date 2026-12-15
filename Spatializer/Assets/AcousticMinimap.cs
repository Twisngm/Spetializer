using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.UI;

[DefaultExecutionOrder(-50)]
public sealed class AcousticMinimap : MaskableGraphic
{
    private const int TextureSize = 384;
    private static readonly Quaternion TopDown = Quaternion.Euler(90f, 0f, 0f);
    private static readonly Color32 Frame = new(23, 23, 23, 235);
    private static readonly Color32 Player = new(245, 245, 245, 255);

    [SerializeField] private Camera observationCamera;
    [SerializeField] private Camera playerView;
    [SerializeField] private RawImage mapImage;
    [SerializeField, Min(1f)] private float cameraHeight = 10f;

    private RenderTexture mapTexture;
    private RenderTexture previousTarget;
    private Texture previousImageTexture;
    private bool previousCameraEnabled;
    private bool previousImageEnabled;
    private Vector2 heading = Vector2.up;

    internal Camera ObservationCamera => observationCamera;

    protected override void OnEnable()
    {
        base.OnEnable();
        if (!Application.isPlaying || observationCamera == null || playerView == null ||
            observationCamera == playerView || mapImage == null)
            return;

        mapTexture = new RenderTexture(TextureSize, TextureSize, 24)
        {
            name = "Acoustic minimap",
            hideFlags = HideFlags.HideAndDontSave,
            filterMode = FilterMode.Bilinear
        };
        if (!mapTexture.Create())
        {
            Destroy(mapTexture);
            mapTexture = null;
            return;
        }

        previousTarget = observationCamera.targetTexture;
        previousCameraEnabled = observationCamera.enabled;
        previousImageTexture = mapImage.texture;
        previousImageEnabled = mapImage.enabled;
        observationCamera.targetTexture = mapTexture;
        mapImage.texture = mapTexture;
        FollowPlayer();
        SetMapVisible(true);
    }

    protected override void OnDisable()
    {
        if (mapTexture != null)
        {
            if (observationCamera != null)
            {
                observationCamera.targetTexture = previousTarget;
                observationCamera.enabled = previousCameraEnabled;
            }
            if (mapImage != null)
            {
                mapImage.texture = previousImageTexture;
                mapImage.enabled = previousImageEnabled;
            }

            mapTexture.Release();
            Destroy(mapTexture);
            mapTexture = null;
        }
        base.OnDisable();
    }

    private void Update()
    {
        if (mapTexture != null && observationCamera != null && mapImage != null &&
            Keyboard.current?.tabKey.wasPressedThisFrame == true)
            SetMapVisible(!mapImage.enabled);
    }

    private void LateUpdate()
    {
        if (mapTexture != null && observationCamera != null && mapImage != null &&
            mapImage.enabled && playerView != null)
            FollowPlayer();
    }

    private void SetMapVisible(bool visible)
    {
        observationCamera.enabled = visible;
        mapImage.enabled = visible;
        SetVerticesDirty();
    }

    private void FollowPlayer()
    {
        Transform view = playerView.transform;
        observationCamera.transform.SetPositionAndRotation(view.position + Vector3.up * cameraHeight, TopDown);

        Vector3 right = view.right;
        Vector2 currentHeading = new Vector2(-right.z, right.x).normalized;
        if (currentHeading == heading)
            return;
        heading = currentHeading;
        SetVerticesDirty();
    }

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        if (mapTexture == null || mapImage == null || !mapImage.enabled)
            return;

        Rect rect = GetPixelAdjustedRect();
        const float border = 2f;
        AddStrip(mesh, rect.xMin, rect.yMin, rect.xMax, rect.yMin + border);
        AddStrip(mesh, rect.xMin, rect.yMax - border, rect.xMax, rect.yMax);
        AddStrip(mesh, rect.xMin, rect.yMin + border, rect.xMin + border, rect.yMax - border);
        AddStrip(mesh, rect.xMax - border, rect.yMin + border, rect.xMax, rect.yMax - border);

        AddHeading(mesh, rect.center, 1.35f, Frame);
        AddHeading(mesh, rect.center, 1f, Player);
    }

    private static void AddStrip(VertexHelper mesh, float left, float bottom, float right, float top)
    {
        int start = mesh.currentVertCount;
        mesh.AddVert(new Vector2(left, bottom), Frame, Vector2.zero);
        mesh.AddVert(new Vector2(left, top), Frame, Vector2.zero);
        mesh.AddVert(new Vector2(right, top), Frame, Vector2.zero);
        mesh.AddVert(new Vector2(right, bottom), Frame, Vector2.zero);
        mesh.AddTriangle(start, start + 1, start + 2);
        mesh.AddTriangle(start, start + 2, start + 3);
    }

    private void AddHeading(VertexHelper mesh, Vector2 center, float scale, Color32 tint)
    {
        Vector2 sideways = new Vector2(heading.y, -heading.x);
        int start = mesh.currentVertCount;
        mesh.AddVert(center + heading * (10f * scale), tint, Vector2.zero);
        mesh.AddVert(center + (-heading * 7f - sideways * 6f) * scale, tint, Vector2.zero);
        mesh.AddVert(center - heading * (3f * scale), tint, Vector2.zero);
        mesh.AddVert(center + (-heading * 7f + sideways * 6f) * scale, tint, Vector2.zero);
        mesh.AddTriangle(start, start + 1, start + 2);
        mesh.AddTriangle(start, start + 2, start + 3);
    }
}
