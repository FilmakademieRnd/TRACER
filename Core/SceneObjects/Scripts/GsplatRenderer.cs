using System;
using System.Collections.Generic;
using tracer;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;

[ExecuteAlways]
public class GsplatRenderer : MonoBehaviour
{
    //!
    //! Manages shared fallback dummy buffers for GPU Radix Sort and projection.
    //!
    internal static class SortResource
    {
        private static GraphicsBuffer s_dummyBuffer;
        public static GraphicsBuffer DummyBuffer
        {
            get
            {
                if (s_dummyBuffer == null || !s_dummyBuffer.IsValid())
                    s_dummyBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 16, 16);
                return s_dummyBuffer;
            }
        }

        private static GraphicsBuffer s_dummyRWBuffer;
        public static GraphicsBuffer DummyRWBuffer
        {
            get
            {
                if (s_dummyRWBuffer == null || !s_dummyRWBuffer.IsValid())
                    s_dummyRWBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 16, 16);
                return s_dummyRWBuffer;
            }
        }

        //!
        //! Releases all shared fallback dummy GPU buffers.
        //!
        public static void Dispose()
        {
            if (s_dummyBuffer != null && s_dummyBuffer.IsValid()) s_dummyBuffer.Dispose();
            if (s_dummyRWBuffer != null && s_dummyRWBuffer.IsValid()) s_dummyRWBuffer.Dispose();
            s_dummyBuffer = null;
            s_dummyRWBuffer = null;
        }
    }

    //!
    //! Manages persistent GPU structured buffers and per-object Radix Sort scratch buffers for a Gaussian Splat asset.
    //!
    public class RenderResource : IDisposable
    {
        public uint SplatCount { get; private set; }
        public Bounds Bounds { get; private set; }
        public GraphicsBuffer LodArgsBuffer { get; private set; }

        public GraphicsBuffer PositionBuffer { get; private set; }
        public GraphicsBuffer ScaleBuffer { get; private set; }
        public GraphicsBuffer OrderBuffer { get; private set; }
        public GraphicsBuffer DistanceBuffer { get; private set; }
        public GraphicsBuffer SHCentroidsBuffer { get; private set; }
        public GraphicsBuffer EvaluatedColorBuffer { get; private set; }
        public GraphicsBuffer ProjectedSplatBuffer { get; private set; }

        // Per-resource scratch buffers for LSD Radix Sort
        public GraphicsBuffer AltKeysBuffer { get; private set; }
        public GraphicsBuffer AltPayloadBuffer { get; private set; }
        public GraphicsBuffer PassHistBuffer { get; private set; }
        public GraphicsBuffer GlobalHistBuffer { get; private set; }

        //!
        //! Allocates persistent source VRAM buffers (PositionBuffer and optional SH buffers) and uploads packed splat data.
        //! Sorting and projection scratch buffers are allocated lazily via EnsureSortAndProjectBuffers().
        //!
        //! @param packedSplats Native array of 16-byte packed uint4 splat structs.
        //! @param shLabels Native array of per-splat SH cluster indices.
        //! @param shCentroids Native array of SH cluster centroid coefficients.
        //! @param count Total number of valid splats to upload.
        //! @param bounds Local-space bounding box of the splat cloud.
        //!
        public RenderResource(
            NativeArray<uint4> packedSplats,
            NativeArray<uint> shLabels,
            NativeArray<float4> shCentroids,
            int count,
            Bounds bounds)
        {
            SplatCount = (uint)count;
            Bounds = bounds;

            PositionBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, count, sizeof(uint) * 4);
            PositionBuffer.SetData(packedSplats, 0, 0, count);

            // Allocate SH buffers ONLY if higher SH bands (1-3) are present
            if (shLabels.IsCreated && shLabels.Length > 0 && shCentroids.IsCreated && shCentroids.Length > 0)
            {
                ScaleBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, count, sizeof(uint));
                ScaleBuffer.SetData(shLabels, 0, 0, count);

                SHCentroidsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, shCentroids.Length, sizeof(float) * 4);
                SHCentroidsBuffer.SetData(shCentroids);

                EvaluatedColorBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, count, sizeof(uint));
            }
        }

        //!
        //! Lazily allocates per-resource Radix Sort and screen-space projection buffers when needed for rendering.
        //!
        public void EnsureSortAndProjectBuffers()
        {
            if (OrderBuffer != null && OrderBuffer.IsValid())
                return;

            int count = (int)SplatCount;
            OrderBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, count, sizeof(uint));
            DistanceBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, count, sizeof(uint));
            ProjectedSplatBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, GraphicsBuffer.UsageFlags.None, count * 2, sizeof(uint) * 4);

            int threadBlocksCount = (count + 3839) / 3840;
            GlobalHistBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 256 * 4, sizeof(uint));
            PassHistBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, Mathf.Max(1, 256 * threadBlocksCount), sizeof(uint));
            AltKeysBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, sizeof(uint));
            AltPayloadBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, count, sizeof(uint));

            LodArgsBuffer = new GraphicsBuffer(
                GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.Structured,
                6,
                sizeof(uint)
            );
            uint[] initArgs = new uint[] { 768u, (SplatCount + 127u) / 128u, 0u, 0u, 0u, SplatCount };
            LodArgsBuffer.SetData(initArgs);

            NativeArray<uint> initialOrder = new NativeArray<uint>(count, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
            try
            {
                for (int i = 0; i < count; i++) initialOrder[i] = (uint)i;
                OrderBuffer.SetData(initialOrder);
            }
            finally
            {
                if (initialOrder.IsCreated) initialOrder.Dispose();
            }
        }

        //!
        //! Releases sorting and projection buffers while keeping source splat data intact (saves ~48 MB per 1M splats in multi-object mode).
        //!
        public void ReleaseSortAndProjectBuffers()
        {
            DisposeBuffer(OrderBuffer); OrderBuffer = null;
            DisposeBuffer(DistanceBuffer); DistanceBuffer = null;
            DisposeBuffer(ProjectedSplatBuffer); ProjectedSplatBuffer = null;
            DisposeBuffer(AltKeysBuffer); AltKeysBuffer = null;
            DisposeBuffer(AltPayloadBuffer); AltPayloadBuffer = null;
            DisposeBuffer(PassHistBuffer); PassHistBuffer = null;
            DisposeBuffer(GlobalHistBuffer); GlobalHistBuffer = null;
            DisposeBuffer(LodArgsBuffer); LodArgsBuffer = null;
        }

        //!
        //! Releases all owned GPU structured buffers and Radix Sort scratch buffers.
        //!
        public void Dispose()
        {
            DisposeBuffer(PositionBuffer); PositionBuffer = null;
            DisposeBuffer(ScaleBuffer); ScaleBuffer = null;
            DisposeBuffer(SHCentroidsBuffer); SHCentroidsBuffer = null;
            DisposeBuffer(EvaluatedColorBuffer); EvaluatedColorBuffer = null;
            ReleaseSortAndProjectBuffers();
        }

        private static void DisposeBuffer(GraphicsBuffer buf)
        {
            if (buf != null && buf.IsValid()) buf.Dispose();
        }
    }

    //!
    //! Holds instanced batching constants and manages the shared procedural quad mesh for splat rendering.
    //!
    private class GsplatSettings
    {
        public const uint SplatInstanceSize = 128;
        private static Mesh s_instancedMesh;

        //!
        //! Retrieves or lazily creates the shared procedural batch mesh containing 128 instanced splat quads.
        //!
        //! @return Reusable Mesh instance configured for procedural instanced drawing.
        //!
        public static Mesh GetBatchMesh()
        {
            if (s_instancedMesh != null) return s_instancedMesh;

            int vertexCount = 4 * (int)SplatInstanceSize;
            int indexCount = 6 * (int)SplatInstanceSize;

            Vector3[] meshPositions = new Vector3[vertexCount];
            int[] meshIndices = new int[indexCount];

            for (uint i = 0; i < SplatInstanceSize; ++i)
            {
                float subInstanceId = i;
                int vIdx = (int)i * 4;
                meshPositions[vIdx + 0] = new Vector3(-1f, -1f, subInstanceId);
                meshPositions[vIdx + 1] = new Vector3(1f, -1f, subInstanceId);
                meshPositions[vIdx + 2] = new Vector3(-1f, 1f, subInstanceId);
                meshPositions[vIdx + 3] = new Vector3(1f, 1f, subInstanceId);

                int iIdx = (int)i * 6;
                meshIndices[iIdx + 0] = 0 + vIdx;
                meshIndices[iIdx + 1] = 1 + vIdx;
                meshIndices[iIdx + 2] = 2 + vIdx;
                meshIndices[iIdx + 3] = 1 + vIdx;
                meshIndices[iIdx + 4] = 3 + vIdx;
                meshIndices[iIdx + 5] = 2 + vIdx;
            }

            s_instancedMesh = new Mesh
            {
                name = "Gsplat_MeshInstance",
                vertices = meshPositions,
                triangles = meshIndices,
                hideFlags = HideFlags.HideAndDontSave
            };
            s_instancedMesh.RecalculateBounds();
            return s_instancedMesh;
        }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SceneLightData
    {
        public Vector4 posAndRange;
        public Vector4 colorAndType;
        public Vector4 dirAndSpot;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SplatObjectInstanceData
    {
        public Matrix4x4 matrixM;
        public Matrix4x4 matrixMV;
        public Vector4 paramsVec;      // x = scaleFactor, y = brightness, z = asfloat(shDegree), w = asfloat(shCentroidOffset)
        public Vector4 highlightColor; // rgb = color, a = strength
        public Vector4 flagsVec;       // x = asfloat(enableRelighting), y = asfloat(receiveShadows), z = relightStrength, w = shadowStrength
        public Vector4 selectableId;   // object IDs
    }

    private const int k_maxMultiObjects = 64;
    private const int k_maxSceneLights = 16;

    // Shared static rendering, sorting, lighting, and shadow state
    private static readonly List<GsplatRenderer> s_activeRenderers = new List<GsplatRenderer>();
    private static int s_activeInstanceCount = 0;
    private static bool s_registeredPreCull = false;

    private static bool s_multiPoolDirty = true;
    private static RenderResource s_multiResource;
    private static GraphicsBuffer s_multiObjectIndexBuffer;
    private static GraphicsBuffer s_multiObjectsBuffer;
    private static MaterialPropertyBlock s_multiPropertyBlock;
    private static Material s_multiMaterial;
    private static int s_multiMaxSHBands = 0;
    private static int s_multiActiveCount = 0;
    private static float s_multiLastSortTime = -10f;
    private static Camera s_multiLastSortCam;
    private static Vector3 s_multiLastCamPos;
    private static Quaternion s_multiLastCamRot;
    private static readonly SplatObjectInstanceData[] s_multiObjectDataArray = new SplatObjectInstanceData[k_maxMultiObjects];
    private static readonly uint[] s_multiShCentroidOffsets = new uint[k_maxMultiObjects];
    private static readonly uint[] s_multiSplatStartOffsets = new uint[k_maxMultiObjects];
    private static readonly uint[] s_zeroCounter = new uint[1] { 0u };

    private static GraphicsBuffer s_sceneLightsBuffer;
    private static readonly SceneLightData[] s_lightDataArray = new SceneLightData[k_maxSceneLights];
    private static int s_cachedLightCount = 0;
    private static int s_lastLightFrame = -1;
    private static List<Light> s_cachedLights;

    private static Light s_primaryShadowLight;
    private static int s_shadowLightIndex = -1;
    private static Shader s_shadowDepthShader;
    private static Camera s_shadowCam;
    private static RenderTexture s_shadowRT;
    private static int s_lastShadowFrame = -1;
    private static Vector3 s_lastShadowCamPos;
    private static Quaternion s_lastShadowCamRot;
    private static UnityEngine.Rendering.CommandBuffer s_selfShadowCmd;
    private static UnityEngine.Rendering.CommandBuffer s_idCmd;

    // Cached shader property IDs
    private static readonly int k_splatCount = Shader.PropertyToID("_SplatCount");
    private static readonly int k_matrixMV = Shader.PropertyToID("_MatrixMV");
    private static readonly int k_posBuffer = Shader.PropertyToID("_PositionBuffer");
    private static readonly int k_numKeys = Shader.PropertyToID("e_numKeys");
    private static readonly int k_threadBlocks = Shader.PropertyToID("e_threadBlocks");
    private static readonly int k_radixShift = Shader.PropertyToID("e_radixShift");
    private static readonly int k_globalHist = Shader.PropertyToID("b_globalHist");
    private static readonly int k_passHist = Shader.PropertyToID("b_passHist");
    private static readonly int k_sort = Shader.PropertyToID("b_sort");
    private static readonly int k_sortPayload = Shader.PropertyToID("b_sortPayload");
    private static readonly int k_alt = Shader.PropertyToID("b_alt");
    private static readonly int k_altPayload = Shader.PropertyToID("b_altPayload");
    private static readonly int k_orderBuffer = Shader.PropertyToID("_OrderBuffer");
    private static readonly int k_projectBuffer = Shader.PropertyToID("_ProjectedSplatBuffer");
    private static readonly int k_scaleBuffer = Shader.PropertyToID("_ScaleBuffer");
    private static readonly int k_evalColorBuffer = Shader.PropertyToID("_EvaluatedColorBuffer");
    private static readonly int k_shCentroidsBuffer = Shader.PropertyToID("_SHCentroidsBuffer");
    private static readonly int k_shDegree = Shader.PropertyToID("_SHDegree");
    private static readonly int k_brightness = Shader.PropertyToID("_Brightness");
    private static readonly int k_scaleFactor = Shader.PropertyToID("_ScaleFactor");
    private static readonly int k_matrixM = Shader.PropertyToID("_MATRIX_M");
    private static readonly int k_highlightColor = Shader.PropertyToID("_HighlightColor");
    private static readonly int k_matrixMCompute = Shader.PropertyToID("_MatrixM");
    private static readonly int k_shadowViewMatrix = Shader.PropertyToID("_ShadowViewMatrix");
    private static readonly int k_shadowProjMatrix = Shader.PropertyToID("_ShadowProjMatrix");
    private static readonly int k_shadowMapSize = Shader.PropertyToID("_ShadowMapSize");
    private static readonly int k_useEvaluatedColor = Shader.PropertyToID("_UseEvaluatedColor");
    private static readonly int k_gammaToLinear = Shader.PropertyToID("_GammaToLinear");
    private static readonly int k_enableRelighting = Shader.PropertyToID("_EnableRelighting");
    private static readonly int k_relightStrength = Shader.PropertyToID("_RelightStrength");
    private static readonly int k_lightCount = Shader.PropertyToID("_LightCount");
    private static readonly int k_ambientColor = Shader.PropertyToID("_AmbientColor");
    private static readonly int k_worldSpaceCameraPos = Shader.PropertyToID("_WorldSpaceCameraPos");
    private static readonly int k_receiveShadows = Shader.PropertyToID("_ReceiveShadows");
    private static readonly int k_shadowLightIndex = Shader.PropertyToID("_ShadowLightIndex");
    private static readonly int k_reversedZ = Shader.PropertyToID("_ReversedZ");
    private static readonly int k_shadowBias = Shader.PropertyToID("_ShadowBias");
    private static readonly int k_shadowStrength = Shader.PropertyToID("_ShadowStrength");
    private static readonly int k_shadowMatrixVP = Shader.PropertyToID("_ShadowMatrixVP");
    private static readonly int k_screenParams = Shader.PropertyToID("_ScreenParams");
    private static readonly int k_orthoParams = Shader.PropertyToID("_OrthoParams");
    private static readonly int k_matrixP = Shader.PropertyToID("_MatrixP");
    private static readonly int k_sceneLightsBuffer = Shader.PropertyToID("_SceneLightsBuffer");
    private static readonly int k_splatShadowMap = Shader.PropertyToID("_SplatShadowMap");
    private static readonly int k_useMultiObject = Shader.PropertyToID("_UseMultiObject");
    private static readonly int k_splatObjectIndexBuffer = Shader.PropertyToID("_SplatObjectIndexBuffer");
    private static readonly int k_splatObjectsBuffer = Shader.PropertyToID("_SplatObjectsBuffer");
    private static readonly int k_copyCount = Shader.PropertyToID("_CopyCount");
    private static readonly int k_dstOffset = Shader.PropertyToID("_DstOffset");
    private static readonly int k_copySrc16 = Shader.PropertyToID("_CopySrc16");
    private static readonly int k_copyDst16 = Shader.PropertyToID("_CopyDst16");
    private static readonly int k_copySrc4 = Shader.PropertyToID("_CopySrc4");
    private static readonly int k_copyDst4 = Shader.PropertyToID("_CopyDst4");
    private static readonly int k_activeSplatCount = Shader.PropertyToID("_ActiveSplatCount");
    private static readonly int k_activeCounter = Shader.PropertyToID("b_activeCounter");
    private static readonly int k_lodArgsBuffer = Shader.PropertyToID("_LodArgsBuffer");


    [Header("GSplat settings")]
    public float m_Brightness = 1.0f;
    public float m_ScaleFactor = 1.0f;

    [Header("Sorting Precision")]
    [Tooltip("Minimum camera movement in meters before re-sorting (default: 0.05m = 5cm)")]
    [SerializeField] private float m_positionThreshold = 0.05f;

    [Tooltip("Minimum camera rotation in degrees before re-sorting (default: 1.5 degrees)")]
    [SerializeField] private float m_rotationThreshold = 1.5f;

    [Tooltip("Minimum time in seconds between two GPU sorts to protect framerate (default: 0.03s = ~30Hz)")]
    [SerializeField] private float m_minSortInterval = 0.03f;

    [Header("Dynamic Camera-Distance LOD")]
    public bool EnableDynamicLOD = true;
    [Range(0.1f, 1.0f)] public float MinLodRatio = 0.25f;

    [Header("Dynamic Lighting & Shadows (Toggleable)")]
    public bool EnableRelighting = false;
    [Range(0f, 1f)] public float RelightStrength = 0.75f;
    public bool CastShadows = false;
    public bool ReceiveShadows = false;
    public bool SelfShadows = false;
    [Range(0f, 1f)] public float ShadowStrength = 0.75f;
    [Range(0.005f, 0.6f)] public float ShadowBias = 0.3f;
    public float ShadowRange = 50f;

#if UNITY_EDITOR
    [Header("Editor Authoring Asset (Stripped in Builds)")]
    public GsplatEditorAsset EditorSplatAsset;
    private bool m_ownsEditorResource = false;
#endif

    private Core m_core;
    private Material SplatMaterial;
    private ComputeShader SortCompute;
    private ComputeShader ProjectCompute;
    private RenderResource m_gpuResource;
    private MaterialPropertyBlock m_propertyBlock;
    private Color m_highlightColor = Color.clear;
    private Color m_packedIdColor = Color.clear;
    private Camera m_mainCamera;
    private Camera m_lastSortCamera;
    private Vector3 m_lastCameraPos;
    private Quaternion m_lastCameraRot;
    private float m_lastSortTime;
    private int m_shBands;
    private bool m_isSelectable = false;

    public RenderResource GpuResource => m_gpuResource;
    public int SHBands => m_shBands;

    //!
    //! Registers this renderer instance, binds global camera and core events, and loads editor preview assets if present.
    //!
    private void OnEnable()
    {
        s_activeInstanceCount++;
        if (!s_activeRenderers.Contains(this))
            s_activeRenderers.Add(this);

        if (!s_registeredPreCull)
        {
            Camera.onPreCull += OnGlobalCameraPreCull;
            s_registeredPreCull = true;
        }

        if (s_cachedLights == null)
            s_cachedLights = new List<Light>(FindObjectsByType<Light>(FindObjectsSortMode.None));

        if (m_core == null)
            m_core = FindFirstObjectByType<Core>();

        if (m_core != null)
        {
            m_core.parameterObjectAdded += OnParameterObjectAdded;
            m_core.parameterObjectRemoved += OnParameterObjectRemoved;
        }

#if UNITY_EDITOR
        if (m_gpuResource == null && EditorSplatAsset != null)
        {
            RenderResource res = EditorSplatAsset.CreateRenderResource();
            if (res != null)
            {
                m_ownsEditorResource = true;
                Initialize(res, EditorSplatAsset.shBands);
            }
        }
#endif
        s_multiPoolDirty = true;
    }

    //!
    //! Unregisters this renderer instance, detaches event listeners, and releases editor-owned GPU resources.
    //!
    private void OnDisable()
    {
        s_activeRenderers.Remove(this);
        if (s_activeRenderers.Count == 0 && s_registeredPreCull)
        {
            Camera.onPreCull -= OnGlobalCameraPreCull;
            s_registeredPreCull = false;
        }

        if (m_core != null)
        {
            m_core.parameterObjectAdded -= OnParameterObjectAdded;
            m_core.parameterObjectRemoved -= OnParameterObjectRemoved;
        }

#if UNITY_EDITOR
        if (m_ownsEditorResource && m_gpuResource != null)
        {
            m_gpuResource.Dispose();
            m_gpuResource = null;
            m_ownsEditorResource = false;
        }
#endif
        s_multiPoolDirty = true;
    }

    //!
    //! Disposes owned GPU buffers and cleans up shared static rendering resources when the last active renderer is destroyed.
    //!
    private void OnDestroy()
    {
        if (SplatMaterial != null)
        {
            DestroyImmediate(SplatMaterial);
            SplatMaterial = null;
        }

#if UNITY_EDITOR
        if (m_ownsEditorResource && m_gpuResource != null)
        {
            m_gpuResource.Dispose();
            m_gpuResource = null;
            m_ownsEditorResource = false;
        }
#endif

        s_multiPoolDirty = true;
        s_activeInstanceCount = Mathf.Max(0, s_activeInstanceCount - 1);

        if (s_activeInstanceCount == 0)
        {
            DisposeMultiObjectPool();
            SortResource.Dispose();

            if (s_sceneLightsBuffer != null && s_sceneLightsBuffer.IsValid())
            {
                s_sceneLightsBuffer.Dispose();
                s_sceneLightsBuffer = null;
            }

            if (s_shadowRT != null)
            {
                s_shadowRT.Release();
                DestroyImmediate(s_shadowRT);
                s_shadowRT = null;
            }

            if (s_shadowCam != null)
            {
                DestroyImmediate(s_shadowCam.gameObject);
                s_shadowCam = null;
            }

            if (s_selfShadowCmd != null) { s_selfShadowCmd.Release(); s_selfShadowCmd = null; }
            if (s_idCmd != null) { s_idCmd.Release(); s_idCmd = null; }

            s_cachedLights = null;
            s_primaryShadowLight = null;
            s_lastShadowFrame = -1;
            s_lastLightFrame = -1;
        }
    }

#if UNITY_EDITOR
    //!
    //! Draws an invisible selection volume in the Unity Scene View so splat objects can be clicked directly in the viewport.
    //!
    private void OnDrawGizmos()
    {
        if (m_gpuResource == null) return;
        Matrix4x4 prevMatrix = Gizmos.matrix;
        Gizmos.matrix = transform.localToWorldMatrix;
        Gizmos.color = new Color(1f, 1f, 1f, 0.001f);
        Gizmos.DrawCube(m_gpuResource.Bounds.center, m_gpuResource.Bounds.size);
        Gizmos.matrix = prevMatrix;
    }

    //!
    //! Draws a visible wireframe bounding box when the splat object is selected in the Unity Editor.
    //!
    private void OnDrawGizmosSelected()
    {
        if (m_gpuResource == null) return;
        Matrix4x4 prevMatrix = Gizmos.matrix;
        Gizmos.matrix = transform.localToWorldMatrix;
        Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.6f);
        Gizmos.DrawWireCube(m_gpuResource.Bounds.center, m_gpuResource.Bounds.size);
        Gizmos.matrix = prevMatrix;
    }
#endif

    //!
    //! Initialises the renderer with an allocated GPU resource, configures shaders, and triggers an initial depth sort.
    //!
    //! @param allocatedResource Pre-allocated GPU buffer container for this splat object.
    //! @param shBands Active Spherical Harmonics degree (0 to 4).
    //!
    public void Initialize(RenderResource allocatedResource, int shBands)
    {
        if (!SystemInfo.supportsComputeShaders)
        {
            Debug.LogWarning("[GsplatRenderer] Compute shaders / WebGPU not supported on this browser. Splat rendering disabled.");
            enabled = false;
            return;
        }

        m_gpuResource = allocatedResource ?? throw new ArgumentNullException(nameof(allocatedResource));

        bool hasSHData = m_gpuResource.EvaluatedColorBuffer != null && m_gpuResource.ScaleBuffer != null;
        m_shBands = hasSHData ? Mathf.Clamp(shBands, 0, 4) : 0;
        m_mainCamera = Camera.main;

        if (SplatMaterial == null)
        {
            Material baseMat = Resources.Load<Material>("Materials/Gsplat");
            if (baseMat != null)
                SplatMaterial = new Material(baseMat) { hideFlags = HideFlags.HideAndDontSave };
            else
                Debug.LogError("[GsplatRenderer] Critical: 'Gsplat' Material could not be loaded from Resources.");
        }

#if UNITY_WEBGL && !UNITY_EDITOR
        if (SortCompute == null) SortCompute = Resources.Load<ComputeShader>("Shader/GsplatSortWebGPU");
#else
        if (SortCompute == null) SortCompute = Resources.Load<ComputeShader>("Shader/GsplatSort");
#endif
        if (SortCompute == null)
            Debug.LogError("[GsplatRenderer] Critical: Sort ComputeShader could not be loaded from Resources.");

        if (ProjectCompute == null) ProjectCompute = Resources.Load<ComputeShader>("Shader/GsplatProject");

        if (m_mainCamera != null)
        {
            m_lastCameraPos = m_mainCamera.transform.position;
            m_lastCameraRot = m_mainCamera.transform.rotation;
        }

        m_propertyBlock = new MaterialPropertyBlock();
        m_propertyBlock.SetInt(k_splatCount, (int)m_gpuResource.SplatCount);
        m_propertyBlock.SetBuffer(k_posBuffer, m_gpuResource.PositionBuffer);

        if (SplatMaterial != null)
        {
            for (int i = 0; i <= 4; i++) SplatMaterial.DisableKeyword($"SH_BANDS_{i}");
            SplatMaterial.EnableKeyword($"SH_BANDS_{m_shBands}");
        }

        s_multiPoolDirty = true;
    }

    //!
    //! Assigns a packed 32-bit selection ID color to this splat object for GPU picking.
    //!
    //! @param selectableIdProperty Shader property ID for the selection color uniform.
    //! @param packedId Encoded RGBA32 object identifier.
    //!
    public void AssignSelectableId(int selectableIdProperty, Color32 packedId)
    {
        if (m_propertyBlock == null) m_propertyBlock = new MaterialPropertyBlock();
        m_propertyBlock.SetColor(selectableIdProperty, packedId);
        m_packedIdColor = packedId;
        m_isSelectable = true;
    }

    //!
    //! Renders all selectable splat objects into an off-screen ObjectID RenderTexture using a CommandBuffer.
    //!
    //! @param cam Active camera used for view and projection matrices.
    //! @param targetRT Destination RenderTexture storing packed object IDs.
    //! @param layerMask Layer filter determining which objects are included in the ID pass.
    //!
    public static void RenderSelectableIds(Camera cam, RenderTexture targetRT, LayerMask layerMask)
    {
        if (cam == null || targetRT == null || s_activeRenderers.Count == 0) return;

        int validCount = 0;
        GsplatRenderer singleRenderer = null;
        bool anySelectable = false;

        for (int i = 0; i < s_activeRenderers.Count; i++)
        {
            GsplatRenderer r = s_activeRenderers[i];
            if (r == null || !r.isActiveAndEnabled || r.m_gpuResource == null || r.m_gpuResource.SplatCount == 0)
                continue;

            validCount++;
            singleRenderer = r;
            if (r.m_isSelectable && (layerMask.value & (1 << r.gameObject.layer)) != 0)
                anySelectable = true;
        }

        if (validCount == 0 || !anySelectable) return;

        if (s_idCmd == null)
            s_idCmd = new UnityEngine.Rendering.CommandBuffer { name = "GsplatSelectableIds" };

        s_idCmd.Clear();
        s_idCmd.SetRenderTarget(targetRT.colorBuffer, targetRT.depthBuffer);
        Mesh batchMesh = GsplatSettings.GetBatchMesh();

        if (validCount == 1)
        {
            int idPass = singleRenderer.SplatMaterial != null ? singleRenderer.SplatMaterial.FindPass("SelectableId") : -1;
            if (idPass < 0) return;

            singleRenderer.m_gpuResource.EnsureSortAndProjectBuffers();
            singleRenderer.m_propertyBlock.SetBuffer(k_projectBuffer, singleRenderer.m_gpuResource.ProjectedSplatBuffer);
            singleRenderer.m_propertyBlock.SetBuffer(k_lodArgsBuffer, singleRenderer.m_gpuResource.LodArgsBuffer);
            singleRenderer.m_propertyBlock.SetBuffer(k_orderBuffer, singleRenderer.m_gpuResource.OrderBuffer);

            singleRenderer.m_propertyBlock.SetInt(k_useMultiObject, 0);
            singleRenderer.m_propertyBlock.SetBuffer(k_splatObjectIndexBuffer, SortResource.DummyBuffer);
            singleRenderer.m_propertyBlock.SetBuffer(k_splatObjectsBuffer, SortResource.DummyBuffer);

            s_idCmd.DrawMeshInstancedIndirect(batchMesh, 0, singleRenderer.SplatMaterial, idPass, singleRenderer.m_gpuResource.LodArgsBuffer, 0, singleRenderer.m_propertyBlock);
            Graphics.ExecuteCommandBuffer(s_idCmd);
            return;
        }

        if (s_multiResource == null || s_multiMaterial == null || s_multiPropertyBlock == null || s_multiObjectsBuffer == null || s_multiObjectIndexBuffer == null)
            return;

        int multiIdPass = s_multiMaterial.FindPass("SelectableId");
        if (multiIdPass < 0) return;

        s_multiPropertyBlock.SetInt(k_useMultiObject, 1);
        s_multiPropertyBlock.SetBuffer(k_lodArgsBuffer, s_multiResource.LodArgsBuffer);
        s_multiPropertyBlock.SetBuffer(k_orderBuffer, s_multiResource.OrderBuffer);
        s_multiPropertyBlock.SetBuffer(k_splatObjectIndexBuffer, s_multiObjectIndexBuffer);
        s_multiPropertyBlock.SetBuffer(k_splatObjectsBuffer, s_multiObjectsBuffer);

        s_idCmd.DrawMeshInstancedIndirect(batchMesh, 0, s_multiMaterial, multiIdPass, s_multiResource.LodArgsBuffer, 0, s_multiPropertyBlock);
        Graphics.ExecuteCommandBuffer(s_idCmd);
    }


    //!
    //! Renders world-space positions (xyz, 1.0) of active splat objects into a floating-point WorldPos RenderTexture.
    //! Works with any camera (perspective main camera or orthographic top-down camera) via world-space billboard quads.
    //!
    //! @param cam Active camera rendering the WorldPos pass.
    //! @param targetRT Destination RenderTexture (ARGBFloat or ARGBHalf) storing world positions.
    //! @param layerMask Layer filter determining which objects are included.
    //! @param excludeObject Optional GameObject to exclude from rendering (used for Height-over-Ground self-exclusion).
    //!
    public static void RenderWorldPositions(Camera cam, RenderTexture targetRT, LayerMask layerMask, GameObject excludeObject = null)
    {
        if (cam == null || targetRT == null || s_activeRenderers.Count == 0) return;

        int validCount = 0;
        GsplatRenderer singleRenderer = null;

        for (int i = 0; i < s_activeRenderers.Count; i++)
        {
            GsplatRenderer r = s_activeRenderers[i];
            if (r == null || !r.isActiveAndEnabled || r.m_gpuResource == null || r.m_gpuResource.SplatCount == 0)
                continue;
            if (excludeObject != null && (r.gameObject == excludeObject || r.transform.IsChildOf(excludeObject.transform)))
                continue;
            if ((layerMask.value & (1 << r.gameObject.layer)) == 0)
                continue;

            validCount++;
            singleRenderer = r;
        }

        if (validCount == 0) return;

        if (s_idCmd == null)
            s_idCmd = new UnityEngine.Rendering.CommandBuffer { name = "GsplatWorldPos" };

        s_idCmd.Clear();
        s_idCmd.SetRenderTarget(targetRT.colorBuffer, targetRT.depthBuffer);
        Mesh batchMesh = GsplatSettings.GetBatchMesh();

        // Single-object path (or if another renderer was excluded leaving 1 active splat object)
        if (validCount == 1 && (s_multiResource == null || excludeObject != null))
        {
            int wpPass = singleRenderer.SplatMaterial != null ? singleRenderer.SplatMaterial.FindPass("SplatWorldPos") : -1;
            if (wpPass < 0) return;

            singleRenderer.m_propertyBlock.SetInt(k_useMultiObject, 0);
            singleRenderer.m_propertyBlock.SetMatrix(k_matrixM, singleRenderer.transform.localToWorldMatrix);
            singleRenderer.m_propertyBlock.SetFloat(k_scaleFactor, singleRenderer.m_ScaleFactor);
            singleRenderer.m_propertyBlock.SetBuffer(k_posBuffer, singleRenderer.m_gpuResource.PositionBuffer);
            singleRenderer.m_propertyBlock.SetInt(k_splatCount, (int)singleRenderer.m_gpuResource.SplatCount);
            singleRenderer.m_propertyBlock.SetBuffer(k_splatObjectIndexBuffer, SortResource.DummyBuffer);
            singleRenderer.m_propertyBlock.SetBuffer(k_splatObjectsBuffer, SortResource.DummyBuffer);

            int instanceCount = ((int)singleRenderer.m_gpuResource.SplatCount + (int)GsplatSettings.SplatInstanceSize - 1) / (int)GsplatSettings.SplatInstanceSize;
            s_idCmd.DrawMeshInstancedProcedural(batchMesh, 0, singleRenderer.SplatMaterial, wpPass, instanceCount, singleRenderer.m_propertyBlock);
            Graphics.ExecuteCommandBuffer(s_idCmd);
            return;
        }

        if (s_multiResource == null || s_multiMaterial == null || s_multiPropertyBlock == null || s_multiObjectsBuffer == null || s_multiObjectIndexBuffer == null)
            return;

        int multiWpPass = s_multiMaterial.FindPass("SplatWorldPos");
        if (multiWpPass < 0) return;

        // If an object is excluded during Height-over-Ground, zero its scale in a temporary CPU copy so its splats cull immediately
        bool restoredScale = false;
        int excludedSlot = -1;
        float savedScale = 1f;

        if (excludeObject != null)
        {
            int slot = 0;
            for (int i = 0; i < s_activeRenderers.Count && slot < k_maxMultiObjects; i++)
            {
                GsplatRenderer r = s_activeRenderers[i];
                if (r == null || !r.isActiveAndEnabled || r.m_gpuResource == null || r.m_gpuResource.SplatCount == 0)
                    continue;

                if (r.gameObject == excludeObject || r.transform.IsChildOf(excludeObject.transform))
                {
                    excludedSlot = slot;
                    savedScale = s_multiObjectDataArray[slot].paramsVec.x;
                    s_multiObjectDataArray[slot].paramsVec.x = 0f;
                    restoredScale = true;
                    break;
                }
                slot++;
            }
            if (restoredScale)
                s_multiObjectsBuffer.SetData(s_multiObjectDataArray, excludedSlot, excludedSlot, 1);
        }

        s_multiPropertyBlock.SetInt(k_useMultiObject, 1);
        s_multiPropertyBlock.SetBuffer(k_posBuffer, s_multiResource.PositionBuffer);
        s_multiPropertyBlock.SetInt(k_splatCount, (int)s_multiResource.SplatCount);
        s_multiPropertyBlock.SetBuffer(k_splatObjectIndexBuffer, s_multiObjectIndexBuffer);
        s_multiPropertyBlock.SetBuffer(k_splatObjectsBuffer, s_multiObjectsBuffer);

        int totalSplats = (int)s_multiResource.SplatCount;
        int multiInstances = (totalSplats + (int)GsplatSettings.SplatInstanceSize - 1) / (int)GsplatSettings.SplatInstanceSize;
        s_idCmd.DrawMeshInstancedProcedural(batchMesh, 0, s_multiMaterial, multiWpPass, multiInstances, s_multiPropertyBlock);
        Graphics.ExecuteCommandBuffer(s_idCmd);

        if (restoredScale)
        {
            s_multiObjectDataArray[excludedSlot].paramsVec.x = savedScale;
            s_multiObjectsBuffer.SetData(s_multiObjectDataArray, excludedSlot, excludedSlot, 1);
        }
    }

    //!
    //! Activates a rim-weighted selection highlight tint on this splat object.
    //!
    //! @param color Highlight tint color in gamma space.
    //! @param strength Highlight blend intensity clamped between 0 and 1.
    //!
    public void SetHighlight(Color color, float strength = 0.35f)
    {
        Color lin = color.linear;
        m_highlightColor = new Color(lin.r, lin.g, lin.b, Mathf.Clamp01(strength));
    }

    //!
    //! Clears any active selection highlight tint on this splat object.
    //!
    public void ClearHighlight()
    {
        m_highlightColor = Color.clear;
    }

    //!
    //! Global camera callback that dispatches either single-object rendering or unified multi-object sorting and rendering.
    //!
    //! @param cam The camera currently preparing to render.
    //!
    private static void OnGlobalCameraPreCull(Camera cam)
    {
        if (cam == null || cam == s_shadowCam || s_activeRenderers.Count == 0) return;
        if (cam.cameraType != CameraType.Game && cam.cameraType != CameraType.SceneView) return;

        // Only render Splats for the primary main camera in Game mode (prevents multi-camera buffer overwrite & sort thrashing)
        if (cam.cameraType == CameraType.Game && cam != Camera.main)
            return;

        int validCount = 0;
        GsplatRenderer singleRenderer = null;
        for (int i = 0; i < s_activeRenderers.Count; i++)
        {
            GsplatRenderer r = s_activeRenderers[i];
            if (r != null && r.isActiveAndEnabled && r.m_gpuResource != null && r.m_gpuResource.SplatCount > 0)
            {
                validCount++;
                singleRenderer = r;
            }
        }

        if (validCount == 0) return;

        if (validCount == 1)
        {
            if (s_multiResource != null)
                DisposeMultiObjectPool();

            singleRenderer.RenderSingleObject(cam);
            return;
        }

        if (s_multiPoolDirty || s_multiResource == null)
            RebuildMultiObjectPool();

        RenderMultiObjectPool(cam);
    }

    //!
    //! Evaluates screen-space coverage of this splat object and computes importance-prefix count,
    //! area-preserving scale boost, and distance-scaled Spherical Harmonics degree.
    //!
    private void EvaluateObjectLod(Camera cam, out int activeCount, out float lodScaleBoost, out int activeSHBands)
    {
        int totalCount = (int)m_gpuResource.SplatCount;
        if (!EnableDynamicLOD || cam == null || totalCount <= 1024)
        {
            activeCount = totalCount;
            lodScaleBoost = 1f;
            activeSHBands = m_shBands;
            return;
        }

        Bounds wb = CalcWorldBounds(m_gpuResource.Bounds, transform);
        float radius = wb.extents.magnitude;
        float dist = Vector3.Distance(cam.transform.position, wb.center);

        // Inside bounding sphere -> full detail
        if (dist <= radius * 1.15f)
        {
            activeCount = totalCount;
            lodScaleBoost = 1f;
            activeSHBands = m_shBands;
            return;
        }

        // Projected screen coverage (ratio of bounding diameter to screen height)
        float fovRad = cam.fieldOfView * Mathf.Deg2Rad;
        float projHeight = cam.orthographic
            ? (cam.orthographicSize * 2f)
            : (2f * Mathf.Max(0.01f, dist - radius * 0.5f) * Mathf.Tan(fovRad * 0.5f));
        float coverage = (radius * 2f) / Mathf.Max(0.001f, projHeight);

        // Smoothly scale importance-prefix ratio between coverage 0.12 (MinLodRatio) and 0.65 (100%)
        float t = Mathf.InverseLerp(0.12f, 0.65f, coverage);
        float lodRatio = Mathf.Lerp(MinLodRatio, 1.0f, t);

        activeCount = Mathf.Clamp(Mathf.RoundToInt(totalCount * lodRatio), Mathf.Min(totalCount, 512), totalCount);
        lodScaleBoost = (lodRatio < 0.99f) ? Mathf.Pow(lodRatio, -0.48f) : 1f;

        // Distance-based SH band reduction (SH3 -> SH1 -> SH0)
        if (m_shBands == 0 || coverage >= 0.45f)
            activeSHBands = m_shBands;
        else if (coverage >= 0.22f)
            activeSHBands = Mathf.Min(m_shBands, 1);
        else
            activeSHBands = 0;
    }

    //!
    //! Sorts, projects, and submits the procedural draw call for a single active splat object.
    //!
    //! @param cam Target camera being rendered.
    //!
    private void RenderSingleObject(Camera cam)
    {
        if (m_gpuResource == null || SplatMaterial == null || ProjectCompute == null) return;

        m_gpuResource.EnsureSortAndProjectBuffers();
        m_propertyBlock.SetBuffer(k_projectBuffer, m_gpuResource.ProjectedSplatBuffer);

        EvaluateObjectLod(cam, out int activeCount, out float lodScaleBoost, out int activeSHBands);
        float effectiveScale = m_ScaleFactor * lodScaleBoost;

        Matrix4x4 mv = cam.worldToCameraMatrix * transform.localToWorldMatrix;

        bool cameraChanged = (cam != m_lastSortCamera);
        if (SortCompute != null && (cameraChanged || Time.unscaledTime - m_lastSortTime >= m_minSortInterval))
        {
            Vector3 currentPos = cam.transform.position;
            Quaternion currentRot = cam.transform.rotation;
            float posThresholdSqr = m_positionThreshold * m_positionThreshold;

            if (cameraChanged || (currentPos - m_lastCameraPos).sqrMagnitude > posThresholdSqr || Quaternion.Angle(m_lastCameraRot, currentRot) > m_rotationThreshold || transform.hasChanged)
            {
                m_lastSortCamera = cam;
                m_lastCameraPos = currentPos;
                m_lastCameraRot = currentRot;
                transform.hasChanged = false;
                m_lastSortTime = Time.unscaledTime;
                ExecuteRadixSort(SortCompute, m_gpuResource, activeSHBands, mv, false, activeCount);
            }
        }

        UpdateSceneLightsBuffer(EnableRelighting || ReceiveShadows);
        bool activeShadowRecv = UpdateShadowMap(cam, ReceiveShadows, ShadowRange, ShadowBias, out Matrix4x4 shadowVP, out float ndcShadowBias);

        if (activeShadowRecv && SelfShadows && s_shadowDepthShader != null)
        {
            int selfShadowPass = SplatMaterial.FindPass("SplatShadowDepth");
            if (selfShadowPass >= 0)
            {
                if (s_selfShadowCmd == null)
                    s_selfShadowCmd = new UnityEngine.Rendering.CommandBuffer { name = "GsplatSelfShadow" };

                s_selfShadowCmd.Clear();
                s_selfShadowCmd.SetRenderTarget(s_shadowRT);
                m_propertyBlock.SetMatrix(k_shadowViewMatrix, s_shadowCam.worldToCameraMatrix);
                m_propertyBlock.SetMatrix(k_shadowProjMatrix, GL.GetGPUProjectionMatrix(s_shadowCam.projectionMatrix, true));
                m_propertyBlock.SetVector(k_shadowMapSize, new Vector2(1024f, 1024f));

                int shadowInstances = (activeCount + (int)GsplatSettings.SplatInstanceSize - 1) / (int)GsplatSettings.SplatInstanceSize;
                s_selfShadowCmd.DrawMeshInstancedProcedural(GsplatSettings.GetBatchMesh(), 0, SplatMaterial, selfShadowPass, shadowInstances, m_propertyBlock);
                Graphics.ExecuteCommandBuffer(s_selfShadowCmd);
            }
        }

        DispatchProjection(
            ProjectCompute, m_gpuResource, cam,
            transform.localToWorldMatrix, mv,
            activeSHBands, effectiveScale, m_Brightness, m_highlightColor,
            EnableRelighting, RelightStrength,
            activeShadowRecv, ndcShadowBias, ShadowStrength, shadowVP,
            false
        );

        m_propertyBlock.SetMatrix(k_matrixM, transform.localToWorldMatrix);
        m_propertyBlock.SetFloat(k_scaleFactor, effectiveScale);
        m_propertyBlock.SetFloat(k_brightness, m_Brightness);
        m_propertyBlock.SetInt(k_useMultiObject, 0);
        m_propertyBlock.SetBuffer(k_splatObjectIndexBuffer, SortResource.DummyBuffer);
        m_propertyBlock.SetBuffer(k_splatObjectsBuffer, SortResource.DummyBuffer);
        m_propertyBlock.SetBuffer(k_lodArgsBuffer, m_gpuResource.LodArgsBuffer);

        RenderParams rp = new RenderParams(SplatMaterial)
        {
            camera = cam,
            worldBounds = CalcWorldBounds(m_gpuResource.Bounds, transform),
            matProps = m_propertyBlock,
            layer = gameObject.layer,
            shadowCastingMode = CastShadows ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off
        };

        Graphics.RenderMeshIndirect(rp, GsplatSettings.GetBatchMesh(), m_gpuResource.LodArgsBuffer, 1, 0);
    }


    //!
    //! Sorts, projects, and renders all active splat objects in a single unified draw call for true cross-object depth ordering.
    //!
    //! @param cam Target camera being rendered.
    //!
    private static void RenderMultiObjectPool(Camera cam)
    {
        if (s_multiResource == null || s_multiMaterial == null || s_multiObjectsBuffer == null || s_multiObjectIndexBuffer == null)
            return;

        GsplatRenderer primary = null;
        int slot = 0;
        bool anyTransformChanged = false;
        bool anyRelighting = false;
        bool anyReceiveShadows = false;
        bool anySelfShadows = false;
        bool anyCastShadows = false;
        float maxShadowRange = 50f;
        float shadowBias = 0.3f;
        float shadowStrength = 0.75f;
        int combinedLayer = 0;
        Matrix4x4 viewMatrix = cam.worldToCameraMatrix;

        for (int i = 0; i < s_activeRenderers.Count && slot < k_maxMultiObjects; i++)
        {
            GsplatRenderer r = s_activeRenderers[i];
            if (r == null || !r.isActiveAndEnabled || r.m_gpuResource == null || r.m_gpuResource.SplatCount == 0)
                continue;

            if (primary == null)
            {
                primary = r;
                combinedLayer = r.gameObject.layer;
                maxShadowRange = r.ShadowRange;
                shadowBias = r.ShadowBias;
                shadowStrength = r.ShadowStrength;
            }

            if (r.transform.hasChanged) { anyTransformChanged = true; r.transform.hasChanged = false; }
            if (r.EnableRelighting) anyRelighting = true;
            if (r.SelfShadows) anySelfShadows = true;
            if (r.CastShadows) anyCastShadows = true;

            if (r.ReceiveShadows)
            {
                anyReceiveShadows = true;
                maxShadowRange = Mathf.Max(maxShadowRange, r.ShadowRange);
                shadowBias = r.ShadowBias;
                shadowStrength = Mathf.Max(shadowStrength, r.ShadowStrength);
            }

            r.EvaluateObjectLod(cam, out int objActiveCount, out float lodScaleBoost, out int activeSHBands);
            uint activeEndIdx = s_multiSplatStartOffsets[slot] + (uint)objActiveCount;
            uint packedFlags0 = (activeEndIdx << 1) | (r.EnableRelighting ? 1u : 0u);

            Matrix4x4 matM = r.transform.localToWorldMatrix;
            s_multiObjectDataArray[slot] = new SplatObjectInstanceData
            {
                matrixM = matM,
                matrixMV = viewMatrix * matM,
                selectableId = r.m_isSelectable ? (Vector4)r.m_packedIdColor : Vector4.zero,
                paramsVec = new Vector4(
                    r.m_ScaleFactor * lodScaleBoost,
                    r.m_Brightness,
                    BitConverter.Int32BitsToSingle(activeSHBands),
                    BitConverter.Int32BitsToSingle((int)s_multiShCentroidOffsets[slot])
                ),
                highlightColor = r.m_highlightColor,
                flagsVec = new Vector4(
                    BitConverter.Int32BitsToSingle((int)packedFlags0),
                    BitConverter.Int32BitsToSingle(r.ReceiveShadows ? 1 : 0),
                    r.RelightStrength,
                    r.ShadowStrength
                )
            };
            slot++;
        }


        if (primary == null || slot == 0 || primary.SortCompute == null || primary.ProjectCompute == null)
            return;

        s_multiObjectsBuffer.SetData(s_multiObjectDataArray, 0, 0, slot);

        bool cameraChanged = (cam != s_multiLastSortCam);
        if (cameraChanged || anyTransformChanged || Time.unscaledTime - s_multiLastSortTime >= primary.m_minSortInterval)
        {
            Vector3 currentPos = cam.transform.position;
            Quaternion currentRot = cam.transform.rotation;
            float posThresholdSqr = primary.m_positionThreshold * primary.m_positionThreshold;

            if (cameraChanged || (currentPos - s_multiLastCamPos).sqrMagnitude > posThresholdSqr || Quaternion.Angle(s_multiLastCamRot, currentRot) > primary.m_rotationThreshold || anyTransformChanged)
            {
                s_multiLastSortCam = cam;
                s_multiLastCamPos = currentPos;
                s_multiLastCamRot = currentRot;
                s_multiLastSortTime = Time.unscaledTime;
                ExecuteRadixSort(primary.SortCompute, s_multiResource, s_multiMaxSHBands, viewMatrix, true, (int)s_multiResource.SplatCount);
            }
        }

        UpdateSceneLightsBuffer(anyRelighting || anyReceiveShadows);
        bool activeShadowRecv = UpdateShadowMap(cam, anyReceiveShadows, maxShadowRange, shadowBias, out Matrix4x4 shadowVP, out float ndcShadowBias);

        if (activeShadowRecv && anySelfShadows && s_shadowDepthShader != null)
        {
            int selfShadowPass = s_multiMaterial.FindPass("SplatShadowDepth");
            if (selfShadowPass >= 0)
            {
                if (s_selfShadowCmd == null)
                    s_selfShadowCmd = new UnityEngine.Rendering.CommandBuffer { name = "GsplatSelfShadow" };

                s_selfShadowCmd.Clear();
                s_selfShadowCmd.SetRenderTarget(s_shadowRT);

                s_multiPropertyBlock.SetInt(k_useMultiObject, 1);
                s_multiPropertyBlock.SetBuffer(k_splatObjectIndexBuffer, s_multiObjectIndexBuffer);
                s_multiPropertyBlock.SetBuffer(k_splatObjectsBuffer, s_multiObjectsBuffer);
                s_multiPropertyBlock.SetMatrix(k_shadowViewMatrix, s_shadowCam.worldToCameraMatrix);
                s_multiPropertyBlock.SetMatrix(k_shadowProjMatrix, GL.GetGPUProjectionMatrix(s_shadowCam.projectionMatrix, true));
                s_multiPropertyBlock.SetVector(k_shadowMapSize, new Vector2(1024f, 1024f));

                int totalSplats = (int)s_multiResource.SplatCount;
                int shadowInstances = (totalSplats + (int)GsplatSettings.SplatInstanceSize - 1) / (int)GsplatSettings.SplatInstanceSize;
                s_selfShadowCmd.DrawMeshInstancedProcedural(GsplatSettings.GetBatchMesh(), 0, s_multiMaterial, selfShadowPass, shadowInstances, s_multiPropertyBlock);
                Graphics.ExecuteCommandBuffer(s_selfShadowCmd);
            }
        }

        DispatchProjection(
            primary.ProjectCompute, s_multiResource, cam,
            Matrix4x4.identity, viewMatrix,
            s_multiMaxSHBands, 1f, 1f, Color.clear,
            anyRelighting, 1f,
            activeShadowRecv, ndcShadowBias, shadowStrength, shadowVP,
            true
        );

        s_multiPropertyBlock.SetMatrix(k_matrixM, Matrix4x4.identity);
        s_multiPropertyBlock.SetFloat(k_scaleFactor, 1f);
        s_multiPropertyBlock.SetFloat(k_brightness, 1f);

        RenderParams rp = new RenderParams(s_multiMaterial)
        {
            camera = cam,
            worldBounds = new Bounds(cam.transform.position, Vector3.one * 2000f),
            matProps = s_multiPropertyBlock,
            layer = combinedLayer,
            shadowCastingMode = anyCastShadows ? UnityEngine.Rendering.ShadowCastingMode.On : UnityEngine.Rendering.ShadowCastingMode.Off
        };

        s_multiPropertyBlock.SetInt(k_useMultiObject, 1);
        s_multiPropertyBlock.SetBuffer(k_splatObjectIndexBuffer, s_multiObjectIndexBuffer);
        s_multiPropertyBlock.SetBuffer(k_splatObjectsBuffer, s_multiObjectsBuffer);
        s_multiPropertyBlock.SetBuffer(k_lodArgsBuffer, s_multiResource.LodArgsBuffer);
        Graphics.RenderMeshIndirect(rp, GsplatSettings.GetBatchMesh(), s_multiResource.LodArgsBuffer, 1, 0);
    }

    //!
    //! Evaluates view-space depths and Spherical Harmonics on the GPU, then executes a 4-pass LSD Radix Sort.
    //!
    private static void ExecuteRadixSort(ComputeShader sortCompute, RenderResource res, int shBands, Matrix4x4 mv, bool multiObject, int activeSplatCount)
    {
        int count = (int)res.SplatCount;
        GraphicsBuffer srcKeys = res.DistanceBuffer;
        GraphicsBuffer dstKeys = res.AltKeysBuffer;
        GraphicsBuffer srcPayload = res.OrderBuffer;
        GraphicsBuffer dstPayload = res.AltPayloadBuffer;
        GraphicsBuffer globalHist = res.GlobalHistBuffer;
        GraphicsBuffer passHist = res.PassHistBuffer;

        if (srcKeys == null || dstKeys == null || srcPayload == null || dstPayload == null || globalHist == null || passHist == null || res.LodArgsBuffer == null)
            return;

        // Reset compacted active splat counter (slot 5) before CalcDepth
        res.LodArgsBuffer.SetData(s_zeroCounter, 0, 5, 1);

        int kernelCalcDepth = sortCompute.FindKernel("CalcDepth");
        int kernelFinalize = sortCompute.FindKernel("FinalizeLodArgs");
        int kernelInitSort = sortCompute.FindKernel("InitDeviceRadixSort");
        int kernelUpsweep = sortCompute.FindKernel("Upsweep");
        int kernelScan = sortCompute.FindKernel("Scan");
        int kernelDownsweep = sortCompute.FindKernel("Downsweep");
        int threadBlocksCount = (count + 3839) / 3840;

        bool hasSH = shBands > 0 && res.EvaluatedColorBuffer != null;
        GraphicsBuffer dummy = SortResource.DummyBuffer;
        GraphicsBuffer dummyRW = SortResource.DummyRWBuffer;

        sortCompute.SetInt(k_splatCount, count);
        sortCompute.SetInt(k_activeSplatCount, activeSplatCount);
        sortCompute.SetInt(k_shDegree, shBands);
        sortCompute.SetInt(k_useMultiObject, multiObject ? 1 : 0);
        sortCompute.SetMatrix(k_matrixMV, mv);

        sortCompute.SetBuffer(kernelCalcDepth, k_posBuffer, res.PositionBuffer);
        sortCompute.SetBuffer(kernelCalcDepth, k_sortPayload, srcPayload);
        sortCompute.SetBuffer(kernelCalcDepth, k_sort, srcKeys);
        sortCompute.SetBuffer(kernelCalcDepth, k_scaleBuffer, hasSH ? res.ScaleBuffer : dummy);
        sortCompute.SetBuffer(kernelCalcDepth, k_shCentroidsBuffer, hasSH ? res.SHCentroidsBuffer : dummy);
        sortCompute.SetBuffer(kernelCalcDepth, k_evalColorBuffer, hasSH ? res.EvaluatedColorBuffer : dummyRW);
        sortCompute.SetBuffer(kernelCalcDepth, k_splatObjectIndexBuffer, multiObject ? s_multiObjectIndexBuffer : dummy);
        sortCompute.SetBuffer(kernelCalcDepth, k_splatObjectsBuffer, multiObject ? s_multiObjectsBuffer : dummy);
        sortCompute.SetBuffer(kernelCalcDepth, k_activeCounter, res.LodArgsBuffer);

        sortCompute.Dispatch(kernelCalcDepth, (count + 255) / 256, 1, 1);

        sortCompute.SetBuffer(kernelFinalize, k_activeCounter, res.LodArgsBuffer);
        sortCompute.Dispatch(kernelFinalize, 1, 1, 1);

        sortCompute.SetInt(k_numKeys, count);
        sortCompute.SetInt(k_threadBlocks, threadBlocksCount);
        sortCompute.SetBuffer(kernelInitSort, k_globalHist, globalHist);
        sortCompute.Dispatch(kernelInitSort, 4, 1, 1);

        for (int shiftPass = 0; shiftPass < 32; shiftPass += 8)
        {
            sortCompute.SetInt(k_radixShift, shiftPass);

            sortCompute.SetBuffer(kernelUpsweep, k_sort, srcKeys);
            sortCompute.SetBuffer(kernelUpsweep, k_globalHist, globalHist);
            sortCompute.SetBuffer(kernelUpsweep, k_passHist, passHist);
            sortCompute.Dispatch(kernelUpsweep, threadBlocksCount, 1, 1);

            sortCompute.SetBuffer(kernelScan, k_passHist, passHist);
            sortCompute.Dispatch(kernelScan, 256, 1, 1);

            sortCompute.SetBuffer(kernelDownsweep, k_sort, srcKeys);
            sortCompute.SetBuffer(kernelDownsweep, k_sortPayload, srcPayload);
            sortCompute.SetBuffer(kernelDownsweep, k_alt, dstKeys);
            sortCompute.SetBuffer(kernelDownsweep, k_altPayload, dstPayload);
            sortCompute.SetBuffer(kernelDownsweep, k_globalHist, globalHist);
            sortCompute.SetBuffer(kernelDownsweep, k_passHist, passHist);
            sortCompute.Dispatch(kernelDownsweep, threadBlocksCount, 1, 1);

            (srcKeys, dstKeys) = (dstKeys, srcKeys);
            (srcPayload, dstPayload) = (dstPayload, srcPayload);
        }
    }

    //!
    //! Dispatches the screen-space ellipse projection and relighting compute kernel.
    //!
    private static void DispatchProjection(
        ComputeShader projectCompute, RenderResource res, Camera cam,
        Matrix4x4 matM, Matrix4x4 matMV,
        int shBands, float scaleFactor, float brightness, Color highlightColor,
        bool enableRelighting, float relightStrength,
        bool activeShadowRecv, float ndcShadowBias, float shadowStrength, Matrix4x4 shadowVP,
        bool multiObject)
    {
        int count = (int)res.SplatCount;
        Matrix4x4 proj = GL.GetGPUProjectionMatrix(cam.projectionMatrix, cam.targetTexture != null);
        GraphicsBuffer dummy = SortResource.DummyBuffer;

        projectCompute.SetInt(k_splatCount, count);
        projectCompute.SetInt(k_useMultiObject, multiObject ? 1 : 0);
        projectCompute.SetInt(k_useEvaluatedColor, (shBands > 0 && res.EvaluatedColorBuffer != null) ? 1 : 0);
        projectCompute.SetInt(k_gammaToLinear, QualitySettings.activeColorSpace == ColorSpace.Linear ? 1 : 0);
        projectCompute.SetFloat(k_scaleFactor, scaleFactor);
        projectCompute.SetFloat(k_brightness, brightness);
        projectCompute.SetVector(k_highlightColor, highlightColor);
        projectCompute.SetInt(k_enableRelighting, enableRelighting ? 1 : 0);
        projectCompute.SetFloat(k_relightStrength, relightStrength);
        projectCompute.SetInt(k_lightCount, enableRelighting ? s_cachedLightCount : 0);
        projectCompute.SetVector(k_ambientColor, RenderSettings.ambientLight.linear);
        projectCompute.SetVector(k_worldSpaceCameraPos, cam.transform.position);
        projectCompute.SetMatrix(k_matrixMCompute, matM);
        projectCompute.SetInt(k_receiveShadows, activeShadowRecv ? 1 : 0);
        projectCompute.SetInt(k_shadowLightIndex, s_shadowLightIndex);
        projectCompute.SetInt(k_reversedZ, SystemInfo.usesReversedZBuffer ? 1 : 0);
        projectCompute.SetFloat(k_shadowBias, ndcShadowBias);
        projectCompute.SetFloat(k_shadowStrength, shadowStrength);
        projectCompute.SetVector(k_shadowMapSize, new Vector2(1024f, 1024f));
        projectCompute.SetMatrix(k_shadowMatrixVP, shadowVP);
        projectCompute.SetVector(k_screenParams, new Vector4(cam.pixelWidth, cam.pixelHeight, 1f + 1f / cam.pixelWidth, 1f + 1f / cam.pixelHeight));
        projectCompute.SetVector(k_orthoParams, new Vector4(cam.orthographicSize * cam.aspect, cam.orthographicSize, 0f, cam.orthographic ? 1f : 0f));
        projectCompute.SetMatrix(k_matrixMV, matMV);
        projectCompute.SetMatrix(k_matrixP, proj);

        projectCompute.SetBuffer(0, k_orderBuffer, res.OrderBuffer);
        projectCompute.SetBuffer(0, k_posBuffer, res.PositionBuffer);
        projectCompute.SetBuffer(0, k_evalColorBuffer, (shBands > 0 && res.EvaluatedColorBuffer != null) ? res.EvaluatedColorBuffer : dummy);
        projectCompute.SetBuffer(0, k_sceneLightsBuffer, s_sceneLightsBuffer);
        projectCompute.SetTexture(0, k_splatShadowMap, activeShadowRecv ? (Texture)s_shadowRT : Texture2D.blackTexture);
        projectCompute.SetBuffer(0, k_projectBuffer, res.ProjectedSplatBuffer);
        projectCompute.SetBuffer(0, k_splatObjectIndexBuffer, multiObject ? s_multiObjectIndexBuffer : dummy);
        projectCompute.SetBuffer(0, k_splatObjectsBuffer, multiObject ? s_multiObjectsBuffer : dummy);

        projectCompute.SetBuffer(0, k_lodArgsBuffer, res.LodArgsBuffer);
        projectCompute.Dispatch(0, (count + 255) / 256, 1, 1);
    }

    //!
    //! Collects active scene lights once per frame and uploads them to the shared GPU lights buffer.
    //!
    private static void UpdateSceneLightsBuffer(bool needed)
    {
        if (s_sceneLightsBuffer == null || !s_sceneLightsBuffer.IsValid())
            s_sceneLightsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, k_maxSceneLights, 48);

        if (!needed || s_cachedLights == null)
        {
            s_cachedLightCount = 0;
            s_primaryShadowLight = null;
            s_shadowLightIndex = -1;
            return;
        }

        if (s_lastLightFrame == Time.frameCount)
            return;

        s_lastLightFrame = Time.frameCount;
        s_cachedLightCount = 0;
        s_primaryShadowLight = null;
        s_shadowLightIndex = -1;

        for (int i = 0; i < s_cachedLights.Count && s_cachedLightCount < k_maxSceneLights; i++)
        {
            Light l = s_cachedLights[i];
            if (l == null) { s_cachedLights.RemoveAt(i--); continue; }
            if (!l.enabled || !l.gameObject.activeInHierarchy || l.intensity <= 0.001f) continue;

            Color linCol = l.color.linear * l.intensity;
            if (l.type == LightType.Directional)
            {
                if (s_primaryShadowLight == null || s_primaryShadowLight.type != LightType.Directional)
                {
                    s_primaryShadowLight = l;
                    s_shadowLightIndex = s_cachedLightCount;
                }
                Vector3 dirToLight = -l.transform.forward;
                s_lightDataArray[s_cachedLightCount++] = new SceneLightData
                {
                    posAndRange = Vector4.zero,
                    colorAndType = new Vector4(linCol.r, linCol.g, linCol.b, 0f),
                    dirAndSpot = new Vector4(dirToLight.x, dirToLight.y, dirToLight.z, 0f)
                };
            }
            else if (l.type == LightType.Point || l.type == LightType.Spot)
            {
                if (l.type == LightType.Spot && s_primaryShadowLight == null)
                {
                    s_primaryShadowLight = l;
                    s_shadowLightIndex = s_cachedLightCount;
                }
                Vector3 pos = l.transform.position;
                float invRangeSqr = 1f / Mathf.Max(0.0001f, l.range * l.range);
                Vector3 dirToSpot = (l.type == LightType.Spot) ? -l.transform.forward : Vector3.zero;
                float cosHalfSpot = (l.type == LightType.Spot) ? Mathf.Cos(l.spotAngle * 0.5f * Mathf.Deg2Rad) : 0f;
                s_lightDataArray[s_cachedLightCount++] = new SceneLightData
                {
                    posAndRange = new Vector4(pos.x, pos.y, pos.z, invRangeSqr),
                    colorAndType = new Vector4(linCol.r, linCol.g, linCol.b, 1f),
                    dirAndSpot = new Vector4(dirToSpot.x, dirToSpot.y, dirToSpot.z, cosHalfSpot)
                };
            }
        }

        if (s_cachedLightCount > 0)
            s_sceneLightsBuffer.SetData(s_lightDataArray, 0, 0, s_cachedLightCount);
    }

    //!
    //! Renders scene shadow depth into the shared shadow map when shadow reception is enabled.
    //!
    private static bool UpdateShadowMap(Camera cam, bool receiveShadows, float shadowRange, float shadowBias, out Matrix4x4 shadowVP, out float ndcShadowBias)
    {
        shadowVP = Matrix4x4.identity;
        ndcShadowBias = 0.001f;

        if (!receiveShadows || s_primaryShadowLight == null)
            return false;

        if (s_shadowDepthShader == null)
        {
            s_shadowDepthShader = Shader.Find("Hidden/GsplatShadowDepth");
            if (s_shadowDepthShader == null)
                s_shadowDepthShader = Resources.Load<Shader>("Shader/GsplatShadowDepth");
        }

        if (s_shadowRT == null)
        {
            s_shadowRT = new RenderTexture(1024, 1024, 24, RenderTextureFormat.RFloat);
            s_shadowRT.filterMode = FilterMode.Point;
            s_shadowRT.Create();
        }

        if (s_shadowCam == null)
        {
            var go = new GameObject("_GsplatShadowCam") { hideFlags = HideFlags.HideAndDontSave };
            s_shadowCam = go.AddComponent<Camera>();
            s_shadowCam.enabled = false;
            s_shadowCam.clearFlags = CameraClearFlags.SolidColor;
            s_shadowCam.backgroundColor = SystemInfo.usesReversedZBuffer ? Color.black : Color.white;
            s_shadowCam.targetTexture = s_shadowRT;
        }

        if (s_primaryShadowLight.type == LightType.Directional)
        {
            const float fixedDepthSpan = 100f;
            const float shadowMapRes = 1024f;
            Vector3 focusCenter = cam.transform.position + cam.transform.forward * (shadowRange * 0.5f);
            Quaternion lightRot = s_primaryShadowLight.transform.rotation;
            Vector3 lightDir = s_primaryShadowLight.transform.forward;

            float texelSize = (shadowRange * 2f) / shadowMapRes;
            Vector3 lightSpacePos = Quaternion.Inverse(lightRot) * focusCenter;
            lightSpacePos.x = Mathf.Floor(lightSpacePos.x / texelSize) * texelSize;
            lightSpacePos.y = Mathf.Floor(lightSpacePos.y / texelSize) * texelSize;
            Vector3 snappedFocusCenter = lightRot * lightSpacePos;

            s_shadowCam.orthographic = true;
            s_shadowCam.orthographicSize = shadowRange;
            s_shadowCam.nearClipPlane = 0.1f;
            s_shadowCam.farClipPlane = fixedDepthSpan;
            s_shadowCam.transform.SetPositionAndRotation(snappedFocusCenter - lightDir * (fixedDepthSpan * 0.5f), lightRot);
            ndcShadowBias = shadowBias / fixedDepthSpan;
        }
        else
        {
            s_shadowCam.orthographic = false;
            s_shadowCam.fieldOfView = s_primaryShadowLight.spotAngle;
            s_shadowCam.nearClipPlane = 0.1f;
            s_shadowCam.farClipPlane = s_primaryShadowLight.range;
            s_shadowCam.transform.SetPositionAndRotation(s_primaryShadowLight.transform.position, s_primaryShadowLight.transform.rotation);
            ndcShadowBias = shadowBias * 0.01f;
        }

        Matrix4x4 gpuShadowProj = GL.GetGPUProjectionMatrix(s_shadowCam.projectionMatrix, false);
        shadowVP = gpuShadowProj * s_shadowCam.worldToCameraMatrix;

        Vector3 shadowPos = s_shadowCam.transform.position;
        Quaternion shadowRot = s_shadowCam.transform.rotation;
        if ((s_lastShadowFrame != Time.frameCount || s_lastShadowCamPos != shadowPos || s_lastShadowCamRot != shadowRot) && s_shadowDepthShader != null)
        {
            s_lastShadowFrame = Time.frameCount;
            s_lastShadowCamPos = shadowPos;
            s_lastShadowCamRot = shadowRot;
            s_shadowCam.RenderWithShader(s_shadowDepthShader, "RenderType");
        }

        return true;
    }

    //!
    //! Merges active splat objects into a unified GPU buffer pool using pure GPU-to-GPU compute copies (WebGPU-safe).
    //!
    private static void RebuildMultiObjectPool()
    {
        s_multiPoolDirty = false;
        s_multiActiveCount = 0;
        s_multiMaxSHBands = 0;

        int totalSplats = 0;
        int totalCentroids = 0;
        bool anySH = false;
        ComputeShader copyShader = null;

        for (int i = 0; i < s_activeRenderers.Count && s_multiActiveCount < k_maxMultiObjects; i++)
        {
            GsplatRenderer r = s_activeRenderers[i];
            if (r == null || !r.isActiveAndEnabled || r.m_gpuResource == null || r.m_gpuResource.SplatCount == 0)
                continue;

            if (copyShader == null)
                copyShader = r.ProjectCompute != null ? r.ProjectCompute : Resources.Load<ComputeShader>("Shader/GsplatProject");

            totalSplats += (int)r.m_gpuResource.SplatCount;
            if (r.m_shBands > 0 && r.m_gpuResource.ScaleBuffer != null && r.m_gpuResource.SHCentroidsBuffer != null)
            {
                anySH = true;
                s_multiMaxSHBands = Mathf.Max(s_multiMaxSHBands, r.m_shBands);
                totalCentroids += r.m_gpuResource.SHCentroidsBuffer.count;
            }
            s_multiActiveCount++;
        }

        DisposeMultiObjectPool();

        if (totalSplats <= 0 || s_multiActiveCount <= 1 || copyShader == null)
            return;

        using (NativeArray<uint4> emptySplats = new NativeArray<uint4>(totalSplats, Allocator.Temp, NativeArrayOptions.UninitializedMemory))
        using (NativeArray<uint> emptyLabels = anySH ? new NativeArray<uint>(totalSplats, Allocator.Temp, NativeArrayOptions.ClearMemory) : default)
        using (NativeArray<float4> emptyCentroids = anySH ? new NativeArray<float4>(Mathf.Max(1, totalCentroids), Allocator.Temp, NativeArrayOptions.ClearMemory) : default)
        {
            s_multiResource = new RenderResource(emptySplats, emptyLabels, emptyCentroids, totalSplats, new Bounds(Vector3.zero, Vector3.one * 1000f));
        }

        s_multiResource.EnsureSortAndProjectBuffers();

        int kernelCopy16 = copyShader.FindKernel("CopyBuffer16");
        int kernelCopy4 = copyShader.FindKernel("CopyBuffer4");

        NativeArray<uint> objIndices = new NativeArray<uint>(totalSplats, Allocator.Temp, NativeArrayOptions.UninitializedMemory);
        try
        {
            int splatOffset = 0;
            int centroidOffset = 0;
            int activeSlot = 0;

            for (int i = 0; i < s_activeRenderers.Count && activeSlot < k_maxMultiObjects; i++)
            {
                GsplatRenderer r = s_activeRenderers[i];
                if (r == null || !r.isActiveAndEnabled || r.m_gpuResource == null || r.m_gpuResource.SplatCount == 0)
                    continue;

                RenderResource src = r.m_gpuResource;
                int count = (int)src.SplatCount;

                // GPU-to-GPU copy of 16-byte packed splat structs
                copyShader.SetInt(k_copyCount, count);
                copyShader.SetInt(k_dstOffset, splatOffset);
                copyShader.SetBuffer(kernelCopy16, k_copySrc16, src.PositionBuffer);
                copyShader.SetBuffer(kernelCopy16, k_copyDst16, s_multiResource.PositionBuffer);
                copyShader.Dispatch(kernelCopy16, (count + 255) / 256, 1, 1);

                if (anySH && r.m_shBands > 0 && src.ScaleBuffer != null && src.SHCentroidsBuffer != null)
                {
                    // GPU-to-GPU copy of 4-byte SH cluster indices
                    copyShader.SetInt(k_copyCount, count);
                    copyShader.SetInt(k_dstOffset, splatOffset);
                    copyShader.SetBuffer(kernelCopy4, k_copySrc4, src.ScaleBuffer);
                    copyShader.SetBuffer(kernelCopy4, k_copyDst4, s_multiResource.ScaleBuffer);
                    copyShader.Dispatch(kernelCopy4, (count + 255) / 256, 1, 1);

                    // GPU-to-GPU copy of 16-byte SH centroids
                    int centCount = src.SHCentroidsBuffer.count;
                    copyShader.SetInt(k_copyCount, centCount);
                    copyShader.SetInt(k_dstOffset, centroidOffset);
                    copyShader.SetBuffer(kernelCopy16, k_copySrc16, src.SHCentroidsBuffer);
                    copyShader.SetBuffer(kernelCopy16, k_copyDst16, s_multiResource.SHCentroidsBuffer);
                    copyShader.Dispatch(kernelCopy16, (centCount + 255) / 256, 1, 1);

                    s_multiShCentroidOffsets[activeSlot] = (uint)centroidOffset;
                    centroidOffset += centCount;
                }
                else
                {
                    s_multiShCentroidOffsets[activeSlot] = 0u;
                }

                uint slotId = (uint)activeSlot;
                for (int k = 0; k < count; k++)
                    objIndices[splatOffset + k] = slotId;

                s_multiSplatStartOffsets[activeSlot] = (uint)splatOffset;

                splatOffset += count;
                activeSlot++;
                src.ReleaseSortAndProjectBuffers();
            }

            s_multiObjectIndexBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, totalSplats, sizeof(uint));
            s_multiObjectIndexBuffer.SetData(objIndices);
        }
        finally
        {
            if (objIndices.IsCreated)
                objIndices.Dispose();
        }

        s_multiObjectsBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, k_maxMultiObjects, 192);

        Material baseMat = Resources.Load<Material>("Materials/Gsplat");
        if (baseMat != null)
        {
            s_multiMaterial = new Material(baseMat) { hideFlags = HideFlags.HideAndDontSave };
            for (int b = 0; b <= 4; b++) s_multiMaterial.DisableKeyword($"SH_BANDS_{b}");
            s_multiMaterial.EnableKeyword($"SH_BANDS_{s_multiMaxSHBands}");
        }

        s_multiPropertyBlock = new MaterialPropertyBlock();
        s_multiPropertyBlock.SetInt(k_splatCount, totalSplats);
        s_multiPropertyBlock.SetBuffer(k_projectBuffer, s_multiResource.ProjectedSplatBuffer);
        s_multiPropertyBlock.SetBuffer(k_posBuffer, s_multiResource.PositionBuffer);
        s_multiLastSortCam = null;
    }


    //!
    //! Releases all GPU buffers and materials owned by the merged multi-object pool.
    //!
    private static void DisposeMultiObjectPool()
    {
        if (s_multiResource != null) { s_multiResource.Dispose(); s_multiResource = null; }
        if (s_multiObjectIndexBuffer != null && s_multiObjectIndexBuffer.IsValid()) { s_multiObjectIndexBuffer.Dispose(); s_multiObjectIndexBuffer = null; }
        if (s_multiObjectsBuffer != null && s_multiObjectsBuffer.IsValid()) { s_multiObjectsBuffer.Dispose(); s_multiObjectsBuffer = null; }
        if (s_multiMaterial != null) { DestroyImmediate(s_multiMaterial); s_multiMaterial = null; }
        s_multiPropertyBlock = null;
    }

    //!
    //! Transforms a local-space bounding box into an axis-aligned world-space bounding box.
    //!
    private Bounds CalcWorldBounds(Bounds localBounds, Transform trans)
    {
        Vector3 center = trans.TransformPoint(localBounds.center);
        Vector3 extents = localBounds.extents;
        Vector3 axisX = trans.TransformVector(new Vector3(extents.x, 0, 0));
        Vector3 axisY = trans.TransformVector(new Vector3(0, extents.y, 0));
        Vector3 axisZ = trans.TransformVector(new Vector3(0, 0, extents.z));
        return new Bounds(center, new Vector3(
            Mathf.Abs(axisX.x) + Mathf.Abs(axisY.x) + Mathf.Abs(axisZ.x),
                        Mathf.Abs(axisX.y) + Mathf.Abs(axisY.y) + Mathf.Abs(axisZ.y),
            Mathf.Abs(axisX.z) + Mathf.Abs(axisY.z) + Mathf.Abs(axisZ.z)
        ) * 2f);
    }

    //!
    //! Updates the cached scene light list whenever a new ParameterObject containing Light components is added at runtime.
    //!
    private static void OnParameterObjectAdded(object sender, ParameterObject obj)
    {
        if (obj == null || s_cachedLights == null) return;
        Light[] newLights = obj.GetComponentsInChildren<Light>(true);
        for (int i = 0; i < newLights.Length; i++)
        {
            if (newLights[i] != null && !s_cachedLights.Contains(newLights[i]))
                s_cachedLights.Add(newLights[i]);
        }
    }

    //!
    //! Removes Light components belonging to a deleted ParameterObject from the cached scene light list.
    //!
    private static void OnParameterObjectRemoved(object sender, ParameterObject obj)
    {
        if (obj == null || s_cachedLights == null) return;
        Light[] removedLights = obj.GetComponentsInChildren<Light>(true);
        for (int i = 0; i < removedLights.Length; i++)
        {
            if (removedLights[i] != null)
                s_cachedLights.Remove(removedLights[i]);
        }
    }
}
