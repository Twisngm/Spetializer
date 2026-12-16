using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Serialization;
using UnityEngine.UI;

[DefaultExecutionOrder(-50)]
public sealed class AcousticMinimap : MaskableGraphic
{
    private const int TextureSize = 384;
    private const float SoundMarkerDrawRadius = 6f;
    private static readonly Quaternion TopDown = Quaternion.Euler(90f, 0f, 0f);
    private static readonly Color32 Frame = new(23, 23, 23, 235);
    private static readonly Color32 Player = new(245, 245, 245, 255);
    private static readonly Color32 SoundMarkerColor = new(255, 65, 65, 255);

    [SerializeField] private Camera observationCamera;
    [SerializeField] private Camera playerView;
    [SerializeField] private RawImage mapImage;
    [SerializeField, Min(1f)] private float cameraHeight = 10f;
    [SerializeField] private Transform localPlayer;
    [SerializeField, Min(0f)] private float soundMarkerRadius = 8f;
    [FormerlySerializedAs("soundMarkerHoldSeconds")]
    [SerializeField, Min(0f)] private float soundMarkerFadeSeconds = 2f;

    private sealed class SoundMarker
    {
        public readonly HashSet<AudioSource> Sources = new();
        public float LastSoundTime;
    }

    private readonly Dictionary<Transform, SoundMarker> soundMarkers = new();
    private readonly List<Transform> expiredMarkers = new();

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
        UnitSoundPlayback.Played += OnUnitSound;
        FollowPlayer();
        SetMapVisible(true);
    }

    protected override void OnDisable()
    {
        UnitSoundPlayback.Played -= OnUnitSound;
        soundMarkers.Clear();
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
        if (mapTexture == null || observationCamera == null || mapImage == null || playerView == null)
            return;

        if (mapImage.enabled)
            FollowPlayer();

        if (soundMarkers.Count == 0)
            return;

        float now = Time.unscaledTime;
        foreach (var entry in soundMarkers)
        {
            Transform unit = entry.Key;
            SoundMarker marker = entry.Value;
            if (unit == null || !unit.gameObject.activeInHierarchy || !IsInSoundRange(unit.position))
            {
                expiredMarkers.Add(unit);
                continue;
            }

            foreach (AudioSource source in marker.Sources)
            {
                if (!UnitSoundPlayback.IsAudible(source) || !source.isPlaying)
                    continue;
                marker.LastSoundTime = now;
                break;
            }

            float silentSeconds = now - marker.LastSoundTime;
            if (silentSeconds > 0f && silentSeconds >= soundMarkerFadeSeconds)
                expiredMarkers.Add(unit);
        }

        foreach (Transform unit in expiredMarkers)
            soundMarkers.Remove(unit);
        expiredMarkers.Clear();
        if (mapImage.enabled)
            SetVerticesDirty();
    }

    private void OnUnitSound(Transform unit, AudioSource source)
    {
        if (playerView == null ||
            (localPlayer != null && (unit.IsChildOf(localPlayer) || source.transform.IsChildOf(localPlayer))) ||
            !IsInSoundRange(unit.position))
            return;

        if (!soundMarkers.TryGetValue(unit, out SoundMarker marker))
        {
            marker = new SoundMarker();
            soundMarkers.Add(unit, marker);
        }
        marker.Sources.Add(source);
        marker.LastSoundTime = Time.unscaledTime;
        SetVerticesDirty();
    }

    private bool IsInSoundRange(Vector3 position)
    {
        Vector3 offset = position - playerView.transform.position;
        offset.y = 0f;
        return offset.sqrMagnitude <= soundMarkerRadius * soundMarkerRadius;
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
        if (mapTexture == null || observationCamera == null || mapImage == null || !mapImage.enabled)
            return;

        Rect rect = GetPixelAdjustedRect();
        float radius = Mathf.Min(rect.width, rect.height) * 0.5f;
        AddFrame(mesh, rect.center, radius);

        float markerRadius = Mathf.Min(radius, SoundMarkerDrawRadius);
        float now = Time.unscaledTime;
        foreach (var entry in soundMarkers)
        {
            Transform unit = entry.Key;
            if (unit == null)
                continue;

            Vector3 viewport = observationCamera.WorldToViewportPoint(unit.position);
            Vector2 offset = Vector2.Scale(new Vector2(viewport.x - 0.5f, viewport.y - 0.5f), rect.size);
            if (viewport.z <= 0f || offset.sqrMagnitude > radius * radius)
                continue;

            float opacity = soundMarkerFadeSeconds > 0f
                ? Mathf.Clamp01(1f - (now - entry.Value.LastSoundTime) / soundMarkerFadeSeconds)
                : 1f;
            Color32 tint = SoundMarkerColor;
            tint.a = (byte)Mathf.RoundToInt(tint.a * opacity);
            Vector2 center = rect.center + Vector2.ClampMagnitude(offset, radius - markerRadius);
            AddSoundMarker(mesh, center, markerRadius, tint);
        }

        AddHeading(mesh, rect.center, heading, 1.35f, Frame);
        AddHeading(mesh, rect.center, heading, 1f, Player);
    }

    private static void AddSoundMarker(VertexHelper mesh, Vector2 center, float radius, Color32 tint)
    {
        const int segments = 16;
        int start = mesh.currentVertCount;
        mesh.AddVert(center, tint, Vector2.zero);
        for (int i = 0; i < segments; i++)
        {
            Vector2 direction = CircularMinimapImage.RimDirection(i * CircularMinimapImage.Segments / segments);
            mesh.AddVert(center + direction * radius, tint, Vector2.zero);
            mesh.AddTriangle(start, start + (i + 1) % segments + 1, start + i + 1);
        }
    }

    private static void AddFrame(VertexHelper mesh, Vector2 center, float radius)
    {
        int start = mesh.currentVertCount;
        const float border = 2f;
        float innerRadius = Mathf.Max(0f, radius - border);
        for (int i = 0; i < CircularMinimapImage.Segments; i++)
        {
            Vector2 direction = CircularMinimapImage.RimDirection(i);
            mesh.AddVert(center + direction * radius, Frame, Vector2.zero);
            mesh.AddVert(center + direction * innerRadius, Frame, Vector2.zero);
            int outer = start + i * 2;
            int next = start + (i + 1) % CircularMinimapImage.Segments * 2;
            mesh.AddTriangle(outer, outer + 1, next + 1);
            mesh.AddTriangle(outer, next + 1, next);
        }
    }

    private static void AddHeading(VertexHelper mesh, Vector2 center, Vector2 direction, float scale, Color32 tint)
    {
        Vector2 sideways = new Vector2(direction.y, -direction.x);
        int start = mesh.currentVertCount;
        mesh.AddVert(center + direction * (10f * scale), tint, Vector2.zero);
        mesh.AddVert(center + (-direction * 7f - sideways * 6f) * scale, tint, Vector2.zero);
        mesh.AddVert(center - direction * (3f * scale), tint, Vector2.zero);
        mesh.AddVert(center + (-direction * 7f + sideways * 6f) * scale, tint, Vector2.zero);
        mesh.AddTriangle(start, start + 1, start + 2);
        mesh.AddTriangle(start, start + 2, start + 3);
    }
}
