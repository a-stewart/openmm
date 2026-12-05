using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using MM2.Archive;

namespace MM2.Vehicle
{
    /// <summary>
    /// Pooled world-space quad-ribbon tire skidmark renderer for Open Madness.
    /// Works with any <see cref="IVehiclePhysicsEngine"/> via per-wheel contact telemetry.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MM2SkidmarkSystem : MonoBehaviour
    {
        private const int WheelCount = 4;
        private const int MaxQuads = 1200;
        private const int MaxVertices = MaxQuads * 4;
        private const int MaxIndices = MaxQuads * 6;

        private const float SurfaceOffset = 0.045f;
        private const float MinSegmentDist = 0.16f;
        private const float MaxSegmentDist = 4.5f;
        private const float SkidStartThreshold = 0.14f;
        private const float MinSpeedMs = 0.6f;
        private const float UvTilingPerMeter = 0.55f;

        private struct WheelRibbonState
        {
            public bool Active;
            public Vector3 LastCenter;
            public Vector3 LastLeft;
            public Vector3 LastRight;
            public Vector3 LastNormal;
            public float LastAlpha;
            public float AccumulatedV;
        }

        private ArcadeVehicleController vehicleController;
        private Rigidbody rb;

        private GameObject meshHost;
        private Mesh skidMesh;
        private Material skidMaterial;

        private Vector3[] vertices;
        private Vector3[] normals;
        private Vector2[] uvs;
        private Color32[] colors;
        private int[] triangles;

        private int nextQuadIndex;
        private int activeQuadCount;
        private bool meshDirty;
        private bool buffersInitialized;

        private readonly WheelRibbonState[] wheelStates = new WheelRibbonState[WheelCount];

        private static Material _sharedSkidMaterial;
        private static Texture2D _sharedSkidTexture;

        private void Awake()
        {
            EnsureInitialized();
        }

        private void OnEnable()
        {
            SceneManager.sceneLoaded += OnSceneLoaded;
            EnsureInitialized();
        }

        private void OnDisable()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
            BreakAllRibbons();
        }

        private void OnDestroy()
        {
            if (meshHost != null)
            {
                Destroy(meshHost);
                meshHost = null;
            }
            if (skidMesh != null)
            {
                Destroy(skidMesh);
                skidMesh = null;
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            ClearAll();
        }

        public void EnsureInitialized()
        {
            if (vehicleController == null) vehicleController = GetComponent<ArcadeVehicleController>();
            if (rb == null) rb = GetComponent<Rigidbody>();

            if (!buffersInitialized)
            {
                vertices = new Vector3[MaxVertices];
                normals = new Vector3[MaxVertices];
                uvs = new Vector2[MaxVertices];
                colors = new Color32[MaxVertices];
                triangles = new int[MaxIndices];
                buffersInitialized = true;
            }

            if (meshHost == null)
            {
                meshHost = new GameObject("MM2_TireSkidmarks");
                meshHost.transform.position = Vector3.zero;
                meshHost.transform.rotation = Quaternion.identity;

                MeshFilter mf = meshHost.AddComponent<MeshFilter>();
                MeshRenderer mr = meshHost.AddComponent<MeshRenderer>();

                skidMesh = new Mesh
                {
                    name = "MM2_TireSkidmarksMesh",
                    indexFormat = IndexFormat.UInt16
                };
                skidMesh.MarkDynamic();
                skidMesh.vertices = vertices;
                skidMesh.normals = normals;
                skidMesh.uv = uvs;
                skidMesh.colors32 = colors;
                skidMesh.triangles = triangles;
                skidMesh.bounds = new Bounds(Vector3.zero, new Vector3(50000f, 10000f, 50000f));
                mf.sharedMesh = skidMesh;

                skidMaterial = GetOrCreateSkidMaterial();
                mr.sharedMaterial = skidMaterial;
                mr.shadowCastingMode = ShadowCastingMode.Off;
                mr.receiveShadows = false;
                mr.lightProbeUsage = LightProbeUsage.Off;
                mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
            }
        }

        /// <summary>
        /// Breaks all active wheel ribbons without erasing existing marks on the road.
        /// Call when resetting or teleporting the vehicle.
        /// </summary>
        public void BreakAllRibbons()
        {
            for (int i = 0; i < WheelCount; i++)
            {
                wheelStates[i].Active = false;
            }
        }

        /// <summary>
        /// Clears all skidmarks from the scene and resets all wheel ribbons.
        /// </summary>
        public void ClearAll()
        {
            BreakAllRibbons();
            if (!buffersInitialized) return;

            for (int i = 0; i < MaxIndices; i++)
            {
                triangles[i] = 0;
            }
            nextQuadIndex = 0;
            activeQuadCount = 0;
            meshDirty = true;
            UploadMeshIfDirty();
        }

        private void LateUpdate()
        {
            EnsureInitialized();
            if (vehicleController == null || rb == null) return;

            IVehiclePhysicsEngine engine = vehicleController.ActivePhysicsEngine;
            if (engine == null)
            {
                BreakAllRibbons();
                return;
            }

            bool totaled = vehicleController.VehicleDamage != null && vehicleController.VehicleDamage.IsTotaled;
            float speedMs = rb.linearVelocity.magnitude;
            if (totaled || speedMs < MinSpeedMs)
            {
                BreakAllRibbons();
                UploadMeshIfDirty();
                return;
            }

            Vector3 velocityDir = rb.linearVelocity / Mathf.Max(speedMs, 0.001f);

            for (int i = 0; i < WheelCount; i++)
            {
                UpdateWheelSkid(engine, i, velocityDir);
            }

            UploadMeshIfDirty();
        }

        private void UpdateWheelSkid(IVehiclePhysicsEngine engine, int wheelIndex, Vector3 velocityDir)
        {
            if (!engine.TryGetWheelContact(wheelIndex, out VehicleWheelContact contact) ||
                !contact.Grounded ||
                contact.SlipIntensity < SkidStartThreshold)
            {
                wheelStates[wheelIndex].Active = false;
                return;
            }

            Vector3 normal = contact.WorldNormal.sqrMagnitude > 0.01f ? contact.WorldNormal.normalized : Vector3.up;
            Vector3 center = contact.WorldPoint + normal * SurfaceOffset;
            float halfWidth = Mathf.Clamp(contact.Width * 0.58f, 0.12f, 0.34f);

            float normalizedSlip = Mathf.Clamp01((contact.SlipIntensity - SkidStartThreshold) / (1f - SkidStartThreshold));
            float alpha = Mathf.Lerp(0.62f, 0.94f, normalizedSlip);

            ref WheelRibbonState state = ref wheelStates[wheelIndex];

            if (!state.Active)
            {
                Vector3 fwd = Vector3.ProjectOnPlane(velocityDir, normal);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.ProjectOnPlane(transform.forward, normal);
                if (fwd.sqrMagnitude < 0.001f) fwd = Vector3.forward;
                fwd.Normalize();

                Vector3 right = Vector3.Cross(normal, fwd).normalized * halfWidth;

                state.Active = true;
                state.LastCenter = center;
                state.LastLeft = center - right;
                state.LastRight = center + right;
                state.LastNormal = normal;
                state.LastAlpha = 0f; // Fade in cleanly at ribbon start
                state.AccumulatedV = 0f;
                return;
            }

            Vector3 delta = center - state.LastCenter;
            float dist = delta.magnitude;

            if (dist < MinSegmentDist)
            {
                return;
            }

            if (dist > MaxSegmentDist)
            {
                // Discontinuity (teleport, big jump, or respawn) — restart ribbon cleanly
                state.Active = false;
                return;
            }

            Vector3 segDir = Vector3.ProjectOnPlane(delta, normal);
            if (segDir.sqrMagnitude < 0.0001f)
            {
                segDir = delta.normalized;
            }
            else
            {
                segDir.Normalize();
            }

            Vector3 curRight = Vector3.Cross(normal, segDir).normalized * halfWidth;
            Vector3 curLeftPt = center - curRight;
            Vector3 curRightPt = center + curRight;

            float nextV = state.AccumulatedV + dist * UvTilingPerMeter;

            EmitQuad(
                state.LastLeft, state.LastRight, curLeftPt, curRightPt,
                state.LastNormal, normal,
                state.AccumulatedV, nextV,
                state.LastAlpha, alpha);

            state.LastCenter = center;
            state.LastLeft = curLeftPt;
            state.LastRight = curRightPt;
            state.LastNormal = normal;
            state.LastAlpha = alpha;
            state.AccumulatedV = nextV;
        }

        private void EmitQuad(
            Vector3 p0Left, Vector3 p0Right,
            Vector3 p1Left, Vector3 p1Right,
            Vector3 n0, Vector3 n1,
            float v0, float v1,
            float a0, float a1)
        {
            int q = nextQuadIndex;
            nextQuadIndex = (nextQuadIndex + 1) % MaxQuads;
            if (activeQuadCount < MaxQuads) activeQuadCount++;

            int vBase = q * 4;
            int iBase = q * 6;

            vertices[vBase + 0] = p0Left;
            vertices[vBase + 1] = p0Right;
            vertices[vBase + 2] = p1Left;
            vertices[vBase + 3] = p1Right;

            normals[vBase + 0] = n0;
            normals[vBase + 1] = n0;
            normals[vBase + 2] = n1;
            normals[vBase + 3] = n1;

            uvs[vBase + 0] = new Vector2(0f, v0);
            uvs[vBase + 1] = new Vector2(1f, v0);
            uvs[vBase + 2] = new Vector2(0f, v1);
            uvs[vBase + 3] = new Vector2(1f, v1);

            byte c0Alpha = (byte)Mathf.Clamp(Mathf.RoundToInt(a0 * 255f), 0, 255);
            byte c1Alpha = (byte)Mathf.Clamp(Mathf.RoundToInt(a1 * 255f), 0, 255);
            Color32 col0 = new Color32(8, 8, 10, c0Alpha);
            Color32 col1 = new Color32(8, 8, 10, c1Alpha);

            colors[vBase + 0] = col0;
            colors[vBase + 1] = col0;
            colors[vBase + 2] = col1;
            colors[vBase + 3] = col1;

            triangles[iBase + 0] = vBase + 0;
            triangles[iBase + 1] = vBase + 2;
            triangles[iBase + 2] = vBase + 1;
            triangles[iBase + 3] = vBase + 1;
            triangles[iBase + 4] = vBase + 2;
            triangles[iBase + 5] = vBase + 3;

            meshDirty = true;
        }

        private void UploadMeshIfDirty()
        {
            if (!meshDirty || skidMesh == null) return;
            meshDirty = false;

            skidMesh.vertices = vertices;
            skidMesh.normals = normals;
            skidMesh.uv = uvs;
            skidMesh.colors32 = colors;
            skidMesh.SetTriangles(triangles, 0, false);
            skidMesh.bounds = new Bounds(transform.position, new Vector3(100000f, 20000f, 100000f));
        }

        private static Material GetOrCreateSkidMaterial()
        {
            if (_sharedSkidMaterial != null) return _sharedSkidMaterial;

            Texture2D tex = BuildSkidmarkTexture();

            // Prefer Sprites/Default: always included in standalone builds, supports per-vertex Color32 alpha,
            // double-sided (Cull Off), ZWrite Off, and never stripped by URP shader variant stripping.
            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Unlit");

            _sharedSkidMaterial = new Material(shader)
            {
                name = "MM2_TireSkidmarkMat",
                mainTexture = tex
            };
            if (_sharedSkidMaterial.HasProperty("_MainTex"))
                _sharedSkidMaterial.SetTexture("_MainTex", tex);
            if (_sharedSkidMaterial.HasProperty("_BaseMap"))
                _sharedSkidMaterial.SetTexture("_BaseMap", tex);
            if (_sharedSkidMaterial.HasProperty("_BaseColor"))
                _sharedSkidMaterial.SetColor("_BaseColor", Color.white);
            if (_sharedSkidMaterial.HasProperty("_Color"))
                _sharedSkidMaterial.SetColor("_Color", Color.white);

            if (_sharedSkidMaterial.HasProperty("_Surface"))
                _sharedSkidMaterial.SetFloat("_Surface", 1f);
            if (_sharedSkidMaterial.HasProperty("_Blend"))
                _sharedSkidMaterial.SetFloat("_Blend", 0f);
            if (_sharedSkidMaterial.HasProperty("_ColorMode"))
                _sharedSkidMaterial.SetFloat("_ColorMode", 0f);
            if (_sharedSkidMaterial.HasProperty("_SrcBlend"))
                _sharedSkidMaterial.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (_sharedSkidMaterial.HasProperty("_DstBlend"))
                _sharedSkidMaterial.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (_sharedSkidMaterial.HasProperty("_ZWrite"))
                _sharedSkidMaterial.SetFloat("_ZWrite", 0f);
            if (_sharedSkidMaterial.HasProperty("_AlphaClip"))
                _sharedSkidMaterial.SetFloat("_AlphaClip", 0f);
            if (_sharedSkidMaterial.HasProperty("_Cull"))
                _sharedSkidMaterial.SetFloat("_Cull", 0f);

            _sharedSkidMaterial.DisableKeyword("_ALPHATEST_ON");
            _sharedSkidMaterial.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            _sharedSkidMaterial.SetOverrideTag("RenderType", "Transparent");
            _sharedSkidMaterial.SetShaderPassEnabled("DepthOnly", false);
            _sharedSkidMaterial.SetShaderPassEnabled("ShadowCaster", false);
            _sharedSkidMaterial.renderQueue = (int)RenderQueue.Transparent - 10;

            return _sharedSkidMaterial;
        }

        private static Texture2D BuildSkidmarkTexture()
        {
            if (_sharedSkidTexture != null) return _sharedSkidTexture;

            // Try loading tire_track from mounted archives (e.g. texture/tire_track.tga)
            var loaded = MM2RuntimeDecoders.LoadTexture("tire_track");
            if (loaded.Texture != null)
            {
                try
                {
                    int w = loaded.Texture.width;
                    int h = loaded.Texture.height;
                    Color32[] src = loaded.Texture.GetPixels32();
                    if (src != null && src.Length == w * h)
                    {
                        byte minA = 255;
                        byte maxA = 0;
                        for (int i = 0; i < src.Length; i++)
                        {
                            byte pa = src[i].a;
                            if (pa < minA) minA = pa;
                            if (pa > maxA) maxA = pa;
                        }
                        bool hasAlphaVariation = (maxA - minA) > 10;

                        Color32[] dst = new Color32[src.Length];
                        for (int y = 0; y < h; y++)
                        {
                            for (int x = 0; x < w; x++)
                            {
                                int idx = y * w + x;
                                Color32 p = src[idx];
                                float u = (x + 0.5f) / w;
                                float edgeFade = Mathf.Clamp01(Mathf.Min(u, 1f - u) * 5.0f);

                                float a;
                                if (hasAlphaVariation)
                                {
                                    // Normalize low-opacity archive alpha (e.g. maxA=64 in tire_track.tga) to rich dark rubber contrast
                                    float normA = (p.a - minA) / Mathf.Max(1f, (float)(maxA - minA));
                                    a = Mathf.Clamp01(Mathf.Pow(normA, 0.45f)) * edgeFade;
                                }
                                else
                                {
                                    float lum = (p.r * 0.299f + p.g * 0.587f + p.b * 0.114f) / 255f;
                                    a = Mathf.Clamp01((1f - lum) * 1.15f) * edgeFade;
                                }

                                // Tint RGB white so vertex color controls rubber darkness cleanly
                                dst[idx] = new Color32(255, 255, 255, (byte)Mathf.Clamp(Mathf.RoundToInt(a * 255f), 0, 255));
                            }
                        }

                        Texture2D processed = new Texture2D(w, h, TextureFormat.RGBA32, true)
                        {
                            name = "MM2_TireSkidTex",
                            wrapModeU = TextureWrapMode.Clamp,
                            wrapModeV = TextureWrapMode.Repeat,
                            filterMode = FilterMode.Bilinear
                        };
                        processed.SetPixels32(dst);
                        processed.Apply(true, true);
                        _sharedSkidTexture = processed;
                        return _sharedSkidTexture;
                    }
                }
                catch
                {
                    // Fall through to procedural texture
                }
            }

            // Procedural fallback (e.g. MM1-only or missing archives): crisp tread grooves with feathered edges
            const int size = 64;
            Color32[] pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                float v = (y + 0.5f) / size;
                float lug = 0.86f + 0.14f * Mathf.Sin(v * Mathf.PI * 12f);
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size;
                    float edge = Mathf.Clamp01(Mathf.Min(u, 1f - u) * 5.0f);
                    // 3 subtle longitudinal tread grooves
                    float g1 = Mathf.Abs(u - 0.30f);
                    float g2 = Mathf.Abs(u - 0.50f);
                    float g3 = Mathf.Abs(u - 0.70f);
                    float groove = (g1 < 0.032f || g2 < 0.036f || g3 < 0.032f) ? 0.22f : 1.0f;
                    float alpha = Mathf.Clamp01(edge * groove * lug);
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)Mathf.RoundToInt(alpha * 255f));
                }
            }

            Texture2D fallback = new Texture2D(size, size, TextureFormat.RGBA32, true)
            {
                name = "MM2_TireSkidProceduralTex",
                wrapModeU = TextureWrapMode.Clamp,
                wrapModeV = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear
            };
            fallback.SetPixels32(pixels);
            fallback.Apply(true, true);
            _sharedSkidTexture = fallback;
            return _sharedSkidTexture;
        }
    }
}
