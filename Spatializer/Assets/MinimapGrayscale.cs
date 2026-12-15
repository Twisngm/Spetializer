using UnityEngine;

[DisallowMultipleComponent]
[RequireComponent(typeof(Camera))]
public sealed class MinimapGrayscale : MonoBehaviour
{
    [SerializeField] private Shader grayscaleShader;

    private Material material;

    private void OnEnable()
    {
        if (grayscaleShader != null && grayscaleShader.isSupported)
            material = new Material(grayscaleShader) { hideFlags = HideFlags.HideAndDontSave };
    }

    private void OnDisable()
    {
        Destroy(material);
        material = null;
    }

    // SpatialLevelMap draws after image effects so its acoustic colors remain visible.
    private void OnRenderImage(RenderTexture source, RenderTexture destination)
    {
        if (material != null)
            Graphics.Blit(source, destination, material);
        else
            Graphics.Blit(source, destination);
    }
}
