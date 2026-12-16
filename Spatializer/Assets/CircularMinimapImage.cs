using UnityEngine;
using UnityEngine.UI;

public sealed class CircularMinimapImage : RawImage
{
    internal const int Segments = 64;

    internal static Vector2 RimDirection(int index)
    {
        float angle = index * (2f * Mathf.PI / Segments);
        return new Vector2(Mathf.Cos(angle), Mathf.Sin(angle));
    }

    protected override void OnPopulateMesh(VertexHelper mesh)
    {
        mesh.Clear();
        Rect rect = GetPixelAdjustedRect();
        float radius = Mathf.Min(rect.width, rect.height) * 0.5f;
        Rect uv = uvRect;
        mesh.AddVert(rect.center, color, uv.center);
        for (int i = 0; i < Segments; i++)
        {
            Vector2 direction = RimDirection(i);
            mesh.AddVert(rect.center + direction * radius, color,
                uv.center + Vector2.Scale(direction, uv.size) * 0.5f);
            mesh.AddTriangle(0, (i + 1) % Segments + 1, i + 1);
        }
    }
}
