using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

public sealed class GunshotDirectionHud : MaskableGraphic
{
    private const int MaxMarkers = 8;
    private static readonly Color32 Marker = new(255, 186, 115, 255);
    private static readonly Color32 Outline = new(24, 17, 16, 240);

    [SerializeField] private Transform view;
    [SerializeField] private Transform localPlayer;
    [SerializeField, Min(0.1f)] private float visibleSeconds = 1.25f;

    private struct Shot
    {
        public int EmitterId;
        public Vector3 Position;
        public float Time;
    }

    private readonly List<Shot> shots = new(MaxMarkers);

    protected override void OnEnable()
    {
        base.OnEnable();
        if (Application.isPlaying)
            GunshotEmitter.Fired += OnGunshot;
    }

    protected override void OnDisable()
    {
        GunshotEmitter.Fired -= OnGunshot;
        shots.Clear();
        base.OnDisable();
    }

    private void OnGunshot(GunshotEmitter emitter, Transform owner, Vector3 position)
    {
        if (localPlayer != null && (emitter.transform.IsChildOf(localPlayer) ||
            (owner != null && owner.IsChildOf(localPlayer))))
            return;

        var shot = new Shot { EmitterId = emitter.GetInstanceID(), Position = position, Time = Time.unscaledTime };
        for (int i = 0; i < shots.Count; i++)
        {
            if (shots[i].EmitterId != shot.EmitterId)
                continue;
            shots.RemoveAt(i);
            break;
        }
        if (shots.Count == MaxMarkers)
            shots.RemoveAt(0);
        shots.Add(shot);
        SetVerticesDirty();
    }

    private void LateUpdate()
    {
        if (shots.Count == 0)
            return;

        float now = Time.unscaledTime;
        while (shots.Count > 0 && now - shots[0].Time >= visibleSeconds)
            shots.RemoveAt(0);
        SetVerticesDirty();
    }

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        if (view == null || shots.Count == 0)
            return;

        Rect rect = GetPixelAdjustedRect();
        float radius = Mathf.Min(rect.width, rect.height) * 0.11f;
        Vector2 right = new Vector2(view.right.x, view.right.z).normalized;
        Vector2 forward = new Vector2(-right.y, right.x);
        float now = Time.unscaledTime;
        float fadeSeconds = visibleSeconds * 0.45f;
        foreach (Shot shot in shots)
        {
            Vector3 offset = shot.Position - view.position;
            Vector2 horizontal = new Vector2(offset.x, offset.z);
            if (horizontal.sqrMagnitude < 0.0001f)
                continue;

            Vector2 bearing = new Vector2(Vector2.Dot(horizontal, right), Vector2.Dot(horizontal, forward)).normalized;
            float opacity = Mathf.Clamp01((visibleSeconds - (now - shot.Time)) / fadeSeconds);
            Vector2 origin = rect.center + bearing * radius;
            AddChevron(mesh, origin, bearing, 1.30f, Faded(Outline, opacity));
            AddChevron(mesh, origin, bearing, 1f, Faded(Marker, opacity));
        }
    }

    private static Color32 Faded(Color32 tint, float opacity)
    {
        tint.a = (byte)(tint.a * opacity);
        return tint;
    }

    private static void AddChevron(VertexHelper mesh, Vector2 origin, Vector2 bearing, float scale, Color32 tint)
    {
        Vector2 outward = bearing * scale;
        Vector2 sideways = new Vector2(bearing.y, -bearing.x) * scale;
        int start = mesh.currentVertCount;
        mesh.AddVert(origin + outward * 8f, tint, Vector2.zero);
        mesh.AddVert(origin - outward * 4f - sideways * 14f, tint, Vector2.zero);
        mesh.AddVert(origin - outward * 8f - sideways * 11f, tint, Vector2.zero);
        mesh.AddVert(origin + outward, tint, Vector2.zero);
        mesh.AddVert(origin - outward * 8f + sideways * 11f, tint, Vector2.zero);
        mesh.AddVert(origin - outward * 4f + sideways * 14f, tint, Vector2.zero);
        mesh.AddTriangle(start, start + 1, start + 2);
        mesh.AddTriangle(start, start + 2, start + 3);
        mesh.AddTriangle(start, start + 3, start + 4);
        mesh.AddTriangle(start, start + 4, start + 5);
    }
}
