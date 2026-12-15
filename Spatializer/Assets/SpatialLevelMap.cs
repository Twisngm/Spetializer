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
    private const CameraEvent SurfacePass = CameraEvent.AfterImageEffects;
    private const int ViewWidth = 15;
    private const int ViewHeight = 9;
    private const int ViewSlices = 11;
    private const int ViewCells = ViewWidth * ViewHeight * ViewSlices;
    private static readonly int ViewLevelDb = Shader.PropertyToID("_ViewLevelDb");
    private static readonly int ViewGridSize = Shader.PropertyToID("_ViewGridSize");
    private static readonly int SampledViewProjection = Shader.PropertyToID("_SampledViewProjection");
    private static readonly int SampledEyeRow = Shader.PropertyToID("_SampledEyeRow");
    private static readonly int SampledDepths = Shader.PropertyToID("_SampledDepths");
    private static readonly int ClipToWorld = Shader.PropertyToID("_ClipToWorld");
    private static readonly int LevelRange = Shader.PropertyToID("_LevelRange");

    [SerializeField] private Camera observationCamera;
    [SerializeField] private Shader surfaceShader;
    [SerializeField] private SpatializerOcclusion occlusion;
    [SerializeField, Min(1f)] private float viewProbeDepth = 30f;
    [SerializeField, Range(0f, 1f)] private float surfaceOpacity = 0.55f;
    [SerializeField, Range(-90f, -20f)] private float quietLevelDb = -48f;
    [SerializeField, Range(-36f, 0f)] private float loudLevelDb = -18f;
    [Tooltip("Response time in seconds when the displayed level rises. Set to 0 for an immediate response.")]
    [SerializeField, Min(0f)] private float levelAttackSeconds = 0.18f;
    [Tooltip("Response time in seconds when the displayed level falls. Set to 0 for an immediate response.")]
    [SerializeField, Min(0f)] private float levelReleaseSeconds = 0.45f;
    [SerializeField] private bool spaceTogglesSource;

    private readonly float[] positions = new float[ViewCells * 3];
    private readonly byte[] blockedPoints = new byte[ViewCells];
    private readonly float[] probePowers = new float[ViewCells];
    private readonly float[] targetLevelsDb = new float[ViewCells];
    private readonly float[] displayedLevelsDb = new float[ViewCells];
    private readonly float[] reprojectedLevelsDb = new float[ViewCells];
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
    private bool hasMeasurement;
    private bool captureRequested;
    private bool probeUnavailable;

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Spatializer_CreateLevelProbe();

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern void Spatializer_DestroyLevelProbe(int token);

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Spatializer_ReadLevelProbePoints(int token, ref uint revision,
        [In] float[] positions, [Out] float[] powers, int count);

    [DllImport("AudioPluginDemo", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Spatializer_ReadLevelProbePointsWithOcclusion(int token, ref uint revision,
        [In] float[] positions, [In] byte[] blocked, [Out] float[] powers, int count);

    private void OnEnable()
    {
        audioSource = GetComponent<AudioSource>();
        probeUnavailable = surfaceShader == null || !surfaceShader.isSupported ||
            !SystemInfo.supports3DTextures || !SystemInfo.SupportsTextureFormat(TextureFormat.RFloat);
        nextUpdate = Time.unscaledTime;
    }

    private void InitializeSurface()
    {
        if (occlusion == null)
            occlusion = FindAnyObjectByType<SpatializerOcclusion>();
        viewTexture = new Texture3D(ViewWidth, ViewHeight, ViewSlices, TextureFormat.RFloat, false)
        {
            name = "Acoustic probe levels (dB)",
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp
        };
        surfaceMaterial = new Material(surfaceShader) { hideFlags = HideFlags.HideAndDontSave };
        surfaceProperties ??= new MaterialPropertyBlock();
        surfaceDraw = new CommandBuffer { name = "Acoustic level on visible surfaces" };
        renderCamera.depthTextureMode |= DepthTextureMode.Depth;
        renderCamera.AddCommandBuffer(SurfacePass, surfaceDraw);
    }

    private void OnDisable()
    {
        StopCapture();
        ReleaseSurface();
    }

    private void ReleaseSurface()
    {
        if (surfaceDraw != null)
        {
            if (renderCamera != null)
                renderCamera.RemoveCommandBuffer(SurfacePass, surfaceDraw);
            surfaceDraw.Release();
            surfaceDraw = null;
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
        surfaceDraw?.Clear();
        if (probeUnavailable || surfaceOpacity <= 0f ||
            !audioSource.isPlaying || !audioSource.spatialize || audioSource.mute)
        {
            StopCapture();
            return;
        }

        float now = Time.unscaledTime;
        if (now >= nextUpdate)
        {
            nextUpdate = now + DisplayInterval;
            if (TryRequestCapture() && MeasureViewProbes())
            {
                lastMeasurement = now;
                hasMeasurement = true;
            }
        }

        if (!hasMeasurement || renderCamera == null || !renderCamera.isActiveAndEnabled)
            return;

        bool captureIsFresh = now - lastMeasurement <= CaptureTimeout;
        if (!UpdateDisplayTexture(Time.unscaledDeltaTime, captureIsFresh))
        {
            hasMeasurement = captureIsFresh;
            return;
        }

        float levelSpan = Mathf.Max(1f, loudLevelDb - quietLevelDb);
        surfaceProperties.SetVector(LevelRange, new Vector4(quietLevelDb, 1f / levelSpan, surfaceOpacity, 0f));
        surfaceProperties.SetTexture(ViewLevelDb, viewTexture);
        surfaceProperties.SetVector(ViewGridSize, new Vector3(ViewWidth, ViewHeight, ViewSlices));
        surfaceProperties.SetMatrix(SampledViewProjection, measuredViewProjection);
        surfaceProperties.SetVector(SampledEyeRow, measuredEyeRow);
        surfaceProperties.SetVector(SampledDepths, measuredDepths);
        surfaceProperties.SetMatrix(ClipToWorld, (renderCamera.projectionMatrix * renderCamera.worldToCameraMatrix).inverse);
        surfaceDraw.DrawProcedural(Matrix4x4.identity, surfaceMaterial, 0, MeshTopology.Triangles, 3, 1, surfaceProperties);
    }

    private bool TryRequestCapture()
    {
        if (renderCamera == null)
        {
            StopCapture();
            ReleaseSurface();
            renderCamera = observationCamera;
            if (renderCamera == null)
                renderCamera = FindAnyObjectByType<AcousticMinimap>()?.ObservationCamera;
        }
        if (renderCamera == null || !renderCamera.isActiveAndEnabled)
        {
            StopCapture();
            return false;
        }
        if (probeToken == 0)
        {
            try
            {
                probeToken = Spatializer_CreateLevelProbe();
            }
            catch (Exception exception) when (exception is DllNotFoundException ||
                exception is EntryPointNotFoundException || exception is BadImageFormatException)
            {
                probeUnavailable = true;
                Debug.LogWarning($"[Spatializer] The native level probe could not be loaded. {exception.Message}", this);
            }
            if (probeToken == 0)
                return false;

            revision = 0;
            if (surfaceDraw == null)
                InitializeSurface();
        }

        bool requested = audioSource.SetSpatializerFloat(ProbeTokenParameter, probeToken);
        captureRequested |= requested;
        return requested;
    }

    private void StopCapture()
    {
        if (captureRequested && audioSource != null && audioSource.spatialize)
            audioSource.SetSpatializerFloat(ProbeTokenParameter, 0f);
        captureRequested = false;
        hasMeasurement = false;
        if (probeToken != 0)
        {
            Spatializer_DestroyLevelProbe(probeToken);
            probeToken = 0;
        }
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

        bool tracePaths = occlusion != null && occlusion.IsOcclusionActive;
        Vector3 sourcePosition = audioSource.transform.position;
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
                    if (tracePaths)
                        blockedPoints[offset / 3] = occlusion.IsPathBlocked(sourcePosition, point) ? (byte)1 : (byte)0;
                    positions[offset++] = point.x;
                    positions[offset++] = point.y;
                    positions[offset++] = point.z;
                }
        }

        int result = tracePaths
            ? Spatializer_ReadLevelProbePointsWithOcclusion(probeToken, ref revision, positions, blockedPoints, probePowers, ViewCells)
            : Spatializer_ReadLevelProbePoints(probeToken, ref revision, positions, probePowers, ViewCells);
        if (result != 1)
            return false;

        Matrix4x4 view = renderCamera.worldToCameraMatrix;
        Matrix4x4 viewProjection = renderCamera.projectionMatrix * view;
        Vector4 depths = new Vector4(near, far, 1f / (far - near), 0f);
        if (!hasMeasurement)
            Array.Fill(displayedLevelsDb, quietLevelDb);
        else if (viewProjection != measuredViewProjection || depths != measuredDepths)
            ReprojectDisplayedLevels();

        for (int i = 0; i < ViewCells; i++)
            targetLevelsDb[i] = 10f * Mathf.Log10(Mathf.Max(1e-12f, probePowers[i]));

        measuredViewProjection = viewProjection;
        measuredEyeRow = view.GetRow(2);
        measuredDepths = depths;
        return true;
    }

    private bool UpdateDisplayTexture(float deltaTime, bool captureIsFresh)
    {
        float attack = levelAttackSeconds > 0f ? 1f - Mathf.Exp(-deltaTime / levelAttackSeconds) : 1f;
        float release = levelReleaseSeconds > 0f ? 1f - Mathf.Exp(-deltaTime / levelReleaseSeconds) : 1f;
        bool visible = false;

        for (int i = 0; i < ViewCells; i++)
        {
            // Keep measured levels on both sides of the display range for interpolation in the shader.
            float previous = displayedLevelsDb[i];
            float target = captureIsFresh ? targetLevelsDb[i] : Mathf.Min(previous, quietLevelDb);
            float level = Mathf.Lerp(previous, target, target > previous ? attack : release);
            if (target == quietLevelDb && level - quietLevelDb < 0.01f)
                level = quietLevelDb;

            displayedLevelsDb[i] = level;
            visible |= level > quietLevelDb;
        }

        if (visible)
        {
            viewTexture.SetPixelData(displayedLevelsDb, 0);
            viewTexture.Apply(false);
        }
        return visible;
    }

    private void ReprojectDisplayedLevels()
    {
        // Match the previous grid by world position when the camera moves or changes aspect ratio.
        for (int i = 0; i < ViewCells; i++)
        {
            int offset = i * 3;
            var world = new Vector4(positions[offset], positions[offset + 1], positions[offset + 2], 1f);
            reprojectedLevelsDb[i] = SampleDisplayedLevel(world);
        }
        Array.Copy(reprojectedLevelsDb, displayedLevelsDb, ViewCells);
    }

    private float SampleDisplayedLevel(Vector4 world)
    {
        Vector4 clip = measuredViewProjection * world;
        if (clip.w <= 0f)
            return quietLevelDb;

        float x = clip.x / clip.w * 0.5f + 0.5f;
        float y = clip.y / clip.w * 0.5f + 0.5f;
        float z = (-Vector4.Dot(measuredEyeRow, world) - measuredDepths.x) * measuredDepths.z;
        const float edgeTolerance = 0.0001f;
        if (x < -edgeTolerance || x > 1f + edgeTolerance || y < -edgeTolerance || y > 1f + edgeTolerance ||
            z < -edgeTolerance || z > 1f + edgeTolerance)
            return quietLevelDb;

        x = Mathf.Clamp01(x) * (ViewWidth - 1);
        y = Mathf.Clamp01(y) * (ViewHeight - 1);
        z = Mathf.Clamp01(z) * (ViewSlices - 1);
        int x0 = Mathf.Min((int)x, ViewWidth - 2);
        int y0 = Mathf.Min((int)y, ViewHeight - 2);
        int z0 = Mathf.Min((int)z, ViewSlices - 2);
        int index = x0 + ViewWidth * (y0 + ViewHeight * z0);
        float lower = SampleDisplayedLevelSlice(index, x - x0, y - y0);
        float upper = SampleDisplayedLevelSlice(index + ViewWidth * ViewHeight, x - x0, y - y0);
        return Mathf.Lerp(lower, upper, z - z0);
    }

    private float SampleDisplayedLevelSlice(int index, float x, float y)
    {
        float bottom = Mathf.Lerp(displayedLevelsDb[index], displayedLevelsDb[index + 1], x);
        float top = Mathf.Lerp(displayedLevelsDb[index + ViewWidth], displayedLevelsDb[index + ViewWidth + 1], x);
        return Mathf.Lerp(bottom, top, y);
    }
}
