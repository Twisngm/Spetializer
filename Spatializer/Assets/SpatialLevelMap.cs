using System;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;

[AddComponentMenu("Audio/Spatial Level Map")]
[DisallowMultipleComponent]
[RequireComponent(typeof(AudioSource))]
public sealed class SpatialLevelMap : MonoBehaviour
{
    private const float DisplayInterval = 1f / 20f;
    private const float CaptureTimeout = 0.25f;
    private const int ProbeTokenParameter = 22;
    private const int ViewWidth = 15;
    private const int ViewHeight = 9;
    private const int ViewSlices = 11;
    private const int ViewCells = ViewWidth * ViewHeight * ViewSlices;
    private static readonly int ViewPower = Shader.PropertyToID("_ViewPower");
    private static readonly int ViewGridSize = Shader.PropertyToID("_ViewGridSize");
    private static readonly int SampledViewProjection = Shader.PropertyToID("_SampledViewProjection");
    private static readonly int SampledEyeRow = Shader.PropertyToID("_SampledEyeRow");
    private static readonly int SampledDepths = Shader.PropertyToID("_SampledDepths");
    private static readonly int ClipToWorld = Shader.PropertyToID("_ClipToWorld");
    private static readonly int LevelRange = Shader.PropertyToID("_LevelRange");

    [SerializeField] private Camera observationCamera;
    [SerializeField] private Shader surfaceShader;
    [SerializeField, Min(1f)] private float viewProbeDepth = 30f;
    [SerializeField, Range(0f, 1f)] private float surfaceOpacity = 0.55f;
    [SerializeField, Range(-90f, -20f)] private float quietLevelDb = -48f;
    [SerializeField, Range(-36f, 0f)] private float loudLevelDb = -18f;
    [SerializeField] private bool spaceTogglesSource;

    private readonly float[] positions = new float[ViewCells * 3];
    private readonly float[] powers = new float[ViewCells];
    private AudioSource audioSource;
    private Camera renderCamera;
    private Material surfaceMaterial;
    private MaterialPropertyBlock surfaceProperties;
    private CommandBuffer surfaceDraw;
    private Texture3D viewTexture;
    private int probeToken;
    private uint revision;
    private float nextUpdate;
    private float lastMeasurement;
    private Matrix4x4 measuredViewProjection;
    private Vector4 measuredEyeRow;
    private Vector4 measuredDepths;
    private float peakPower;
    private bool hasMeasurement;
    private bool captureRequested;

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Spatializer_CreateLevelProbe();

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Spatializer_DestroyLevelProbe(int token);

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Spatializer_ReadLevelProbePoints(int token, ref uint revision,
        [In] float[] positions, [Out] float[] powers, int count);

    private void OnEnable()
    {
        audioSource = GetComponent<AudioSource>();
        renderCamera = observationCamera;
        if (renderCamera == null || surfaceShader == null || !surfaceShader.isSupported ||
            !SystemInfo.supports3DTextures || !SystemInfo.SupportsTextureFormat(TextureFormat.RFloat))
            return;

        try
        {
            probeToken = Spatializer_CreateLevelProbe();
        }
        catch (Exception exception) when (exception is DllNotFoundException ||
            exception is EntryPointNotFoundException || exception is BadImageFormatException)
        {
            Debug.LogWarning($"[Spatializer] The native level probe could not be loaded. {exception.Message}", this);
        }

        if (probeToken == 0)
            return;

        viewTexture = new Texture3D(ViewWidth, ViewHeight, ViewSlices, TextureFormat.RFloat, false)
        {
            name = "Acoustic probe powers",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        surfaceMaterial = new Material(surfaceShader) { hideFlags = HideFlags.HideAndDontSave };
        surfaceProperties ??= new MaterialPropertyBlock();
        surfaceDraw = new CommandBuffer { name = "Acoustic level on visible surfaces" };
        renderCamera.depthTextureMode |= DepthTextureMode.Depth;
        renderCamera.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, surfaceDraw);
        revision = 0;
        nextUpdate = Time.unscaledTime;
    }

    private void OnDisable()
    {
        StopCapture();
        if (surfaceDraw != null)
        {
            if (renderCamera != null)
                renderCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, surfaceDraw);
            surfaceDraw.Release();
            surfaceDraw = null;
        }
        if (probeToken != 0)
        {
            Spatializer_DestroyLevelProbe(probeToken);
            probeToken = 0;
        }
        Destroy(viewTexture);
        Destroy(surfaceMaterial);
        viewTexture = null;
        surfaceMaterial = null;
    }

    private void Update()
    {
        if (!spaceTogglesSource || Keyboard.current?.spaceKey.wasPressedThisFrame != true)
            return;

        if (audioSource.isPlaying)
            audioSource.Stop();
        else
            audioSource.Play();
    }

    private void LateUpdate()
    {
        if (surfaceDraw == null)
            return;

        surfaceDraw.Clear();
        if (renderCamera == null || !renderCamera.isActiveAndEnabled || surfaceOpacity <= 0f ||
            !audioSource.isPlaying || !audioSource.spatialize || audioSource.mute)
        {
            StopCapture();
            return;
        }

        float now = Time.unscaledTime;
        if (now >= nextUpdate)
        {
            nextUpdate = now + DisplayInterval;
            captureRequested = audioSource.SetSpatializerFloat(ProbeTokenParameter, probeToken);
            if (!captureRequested)
                hasMeasurement = false;
            else if (MeasureViewProbes())
            {
                lastMeasurement = now;
                hasMeasurement = true;
            }
        }

        float floorPower = Mathf.Pow(10f, quietLevelDb / 10f);
        if (!hasMeasurement || now - lastMeasurement > CaptureTimeout || peakPower <= floorPower)
            return;

        float levelSpan = Mathf.Max(1f, loudLevelDb - quietLevelDb);
        surfaceProperties.SetVector(LevelRange, new Vector4(quietLevelDb, 1f / levelSpan, surfaceOpacity, 0f));
        surfaceProperties.SetTexture(ViewPower, viewTexture);
        surfaceProperties.SetVector(ViewGridSize, new Vector3(ViewWidth, ViewHeight, ViewSlices));
        surfaceProperties.SetMatrix(SampledViewProjection, measuredViewProjection);
        surfaceProperties.SetVector(SampledEyeRow, measuredEyeRow);
        surfaceProperties.SetVector(SampledDepths, measuredDepths);
        surfaceProperties.SetMatrix(ClipToWorld, (renderCamera.projectionMatrix * renderCamera.worldToCameraMatrix).inverse);
        surfaceDraw.DrawProcedural(Matrix4x4.identity, surfaceMaterial, 0, MeshTopology.Triangles, 3, 1, surfaceProperties);
    }

    private void StopCapture()
    {
        if (captureRequested && audioSource != null && audioSource.spatialize)
            audioSource.SetSpatializerFloat(ProbeTokenParameter, 0f);
        captureRequested = false;
        hasMeasurement = false;
    }

    private bool MeasureViewProbes()
    {
        float near = renderCamera.nearClipPlane;
        float far = Mathf.Min(renderCamera.farClipPlane, Mathf.Max(near + 0.01f, viewProbeDepth));
        Vector3 nearCorner = renderCamera.ViewportToWorldPoint(new Vector3(0f, 0f, near));
        Vector3 farCorner = renderCamera.ViewportToWorldPoint(new Vector3(0f, 0f, far));
        Vector3 nearRight = renderCamera.ViewportToWorldPoint(new Vector3(1f, 0f, near)) - nearCorner;
        Vector3 farRight = renderCamera.ViewportToWorldPoint(new Vector3(1f, 0f, far)) - farCorner;
        Vector3 nearUp = renderCamera.ViewportToWorldPoint(new Vector3(0f, 1f, near)) - nearCorner;
        Vector3 farUp = renderCamera.ViewportToWorldPoint(new Vector3(0f, 1f, far)) - farCorner;

        int offset = 0;
        for (int z = 0; z < ViewSlices; z++)
        {
            float depthFraction = z / (float)(ViewSlices - 1);
            Vector3 corner = Vector3.Lerp(nearCorner, farCorner, depthFraction);
            Vector3 stepX = Vector3.Lerp(nearRight, farRight, depthFraction) / (ViewWidth - 1);
            Vector3 stepY = Vector3.Lerp(nearUp, farUp, depthFraction) / (ViewHeight - 1);
            for (int y = 0; y < ViewHeight; y++)
                for (int x = 0; x < ViewWidth; x++)
                {
                    Vector3 point = corner + x * stepX + y * stepY;
                    positions[offset++] = point.x;
                    positions[offset++] = point.y;
                    positions[offset++] = point.z;
                }
        }

        if (Spatializer_ReadLevelProbePoints(probeToken, ref revision, positions, powers, ViewCells) != 1)
            return false;

        peakPower = 0f;
        foreach (float power in powers)
            peakPower = Mathf.Max(peakPower, power);
        viewTexture.SetPixelData(powers, 0);
        viewTexture.Apply(false);
        Matrix4x4 view = renderCamera.worldToCameraMatrix;
        measuredViewProjection = renderCamera.projectionMatrix * view;
        measuredEyeRow = view.GetRow(2);
        measuredDepths = new Vector4(near, far, 1f / (far - near), 0f);
        return true;
    }
}
