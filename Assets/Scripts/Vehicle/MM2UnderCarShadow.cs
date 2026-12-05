using UnityEngine;
using UnityEngine.Rendering;

namespace MM2.Vehicle
{
    /// <summary>
    /// URP-native ground-hugging contact shadow beneath player and AI vehicles.
    /// Raycasts directly below the vehicle to match road elevation and slope, fades smoothly
    /// while airborne, and uses a shared procedural feathered rounded-rectangle texture so
    /// every vehicle (MM2, MM1, and community mods) stays grounded without breaking URP batching.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MM2UnderCarShadow : MonoBehaviour
    {
        private static Mesh sharedQuadMesh;
        private static Texture2D sharedShadowTex;
        private static Material sharedBaseMaterial;

        private Transform shadowTf;
        private MeshRenderer shadowRenderer;
        private MaterialPropertyBlock propBlock;

        private Vector2 footprintSize = new Vector2(2.0f, 4.4f);
        private Vector2 footprintCenterXZ = Vector2.zero;
        private bool isPlayerVehicle;
        private float nextProbeTime;
        private bool hasGroundHit;
        private Vector3 cachedHitPoint;
        private Vector3 cachedHitNormal = Vector3.up;
        private float cachedHeight;

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly RaycastHit[] RayBuffer = new RaycastHit[8];

        public void ConfigureForVehicle(Transform visualRoot, bool isPlayer)
        {
            isPlayerVehicle = isPlayer;
            ComputeFootprintBounds(visualRoot != null ? visualRoot : transform);
            EnsureShadowQuad();
        }

        private void Awake()
        {
            isPlayerVehicle = GetComponent<ArcadeVehicleController>() != null;
            EnsureShadowQuad();
        }

        private void OnEnable()
        {
            if (shadowTf == null) EnsureShadowQuad();
        }

        private void OnDisable()
        {
            if (shadowRenderer != null) shadowRenderer.enabled = false;
        }

        private void OnDestroy()
        {
            if (shadowTf != null)
            {
                Destroy(shadowTf.gameObject);
                shadowTf = null;
                shadowRenderer = null;
            }
        }

        private void ComputeFootprintBounds(Transform root)
        {
            bool hasBounds = false;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            MeshFilter[] filters = root.GetComponentsInChildren<MeshFilter>(true);
            Matrix4x4 rootInv = transform.worldToLocalMatrix;

            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter mf = filters[i];
                if (mf == null || mf.sharedMesh == null) continue;
                string goName = mf.gameObject.name;
                if (goName.IndexOf("Shadow", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    goName.IndexOf("Glow", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    goName.IndexOf("Cockpit", System.StringComparison.OrdinalIgnoreCase) >= 0 ||
                    goName.IndexOf("Dash", System.StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                Bounds lb = mf.sharedMesh.bounds;
                Matrix4x4 toSelf = rootInv * mf.transform.localToWorldMatrix;
                Vector3 c = lb.center;
                Vector3 e = lb.extents;
                for (int sx = -1; sx <= 1; sx += 2)
                {
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 pt = toSelf.MultiplyPoint3x4(c + new Vector3(e.x * sx, e.y * sy, e.z * sz));
                            min = Vector3.Min(min, pt);
                            max = Vector3.Max(max, pt);
                            hasBounds = true;
                        }
                    }
                }
            }

            if (hasBounds)
            {
                float w = Mathf.Clamp((max.x - min.x) * 1.12f, 1.45f, 3.6f);
                float l = Mathf.Clamp((max.z - min.z) * 1.08f, 2.8f, 15.5f);
                footprintSize = new Vector2(w, l);
                footprintCenterXZ = new Vector2((min.x + max.x) * 0.5f, (min.z + max.z) * 0.5f);
            }
            else
            {
                footprintSize = new Vector2(2.0f, 4.4f);
                footprintCenterXZ = Vector2.zero;
            }
        }

        private void EnsureShadowQuad()
        {
            if (shadowTf != null && shadowRenderer != null) return;

            Transform existing = transform.Find("MM2_UnderCarShadow");
            GameObject go;
            if (existing != null)
            {
                go = existing.gameObject;
            }
            else
            {
                go = new GameObject("MM2_UnderCarShadow");
                go.transform.SetParent(transform, false);
            }

            shadowTf = go.transform;

            MeshFilter mf = go.GetComponent<MeshFilter>();
            if (mf == null) mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = GetOrCreateQuadMesh();

            shadowRenderer = go.GetComponent<MeshRenderer>();
            if (shadowRenderer == null) shadowRenderer = go.AddComponent<MeshRenderer>();
            shadowRenderer.sharedMaterial = GetOrCreateBaseMaterial();
            shadowRenderer.shadowCastingMode = ShadowCastingMode.Off;
            shadowRenderer.receiveShadows = false;
            shadowRenderer.enabled = false;

            if (propBlock == null) propBlock = new MaterialPropertyBlock();
        }

        private void LateUpdate()
        {
            long _pt = MM2.UI.MM2PerfProfiler.Begin();
            LateUpdateImpl();
            MM2.UI.MM2PerfProfiler.End("UnderCarShadow.LateUpdate", _pt);
        }

        private void LateUpdateImpl()
        {
            if (shadowTf == null || shadowRenderer == null) return;

            // Hide when vehicle body is hidden (e.g. POV cockpit mode) or rolled steeply upside-down
            if (transform.up.y < 0.35f)
            {
                if (shadowRenderer.enabled) shadowRenderer.enabled = false;
                return;
            }

            // Throttle raycasts slightly on non-player AI vehicles for high FPS
            bool shouldProbe = isPlayerVehicle || Time.time >= nextProbeTime;
            if (shouldProbe)
            {
                if (!isPlayerVehicle)
                {
                    nextProbeTime = Time.time + 0.08f;
                }
                ProbeGroundUnderVehicle();
            }

            if (!hasGroundHit || cachedHeight > 4.2f)
            {
                if (shadowRenderer.enabled) shadowRenderer.enabled = false;
                return;
            }

            if (!shadowRenderer.enabled) shadowRenderer.enabled = true;

            Vector3 fwdProjected = Vector3.ProjectOnPlane(transform.forward, cachedHitNormal);
            if (fwdProjected.sqrMagnitude < 0.0001f) fwdProjected = Vector3.forward;
            Quaternion worldRot = Quaternion.LookRotation(fwdProjected.normalized, cachedHitNormal);

            // Place quad slightly above the road surface (0.045m) to prevent any Z-fighting on slopes
            Vector3 worldPos = cachedHitPoint + cachedHitNormal * 0.045f;
            float spread = 1f + Mathf.Clamp01(cachedHeight / 4.0f) * 0.28f;

            shadowTf.SetPositionAndRotation(worldPos, worldRot);
            shadowTf.localScale = new Vector3(footprintSize.x * spread, 1f, footprintSize.y * spread);

            // Fade smoothly with altitude and dim slightly at night
            float heightFade = 1f - Mathf.Clamp01((cachedHeight - 0.12f) / 3.8f);
            float nightFactor = MM2.Archive.MM2EnvironmentManager.CurrentTimeOfDayIndex == 3 ? 0.52f : 0.72f;
            float alpha = heightFade * heightFade * nightFactor;

            if (propBlock == null) propBlock = new MaterialPropertyBlock();
            Color col = new Color(0f, 0f, 0f, alpha);
            propBlock.SetColor(BaseColorId, col);
            propBlock.SetColor(ColorId, col);
            shadowRenderer.SetPropertyBlock(propBlock);
        }

        private void ProbeGroundUnderVehicle()
        {
            Vector3 probeWorld = transform.TransformPoint(new Vector3(footprintCenterXZ.x, 0.85f, footprintCenterXZ.y));
            int count = Physics.RaycastNonAlloc(
                probeWorld,
                Vector3.down,
                RayBuffer,
                5.4f,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore);

            float bestDist = float.MaxValue;
            hasGroundHit = false;

            for (int i = 0; i < count; i++)
            {
                Collider col = RayBuffer[i].collider;
                if (col == null) continue;
                if (col.transform.root == transform.root) continue;
                if (col.attachedRigidbody != null) continue;
                if (RayBuffer[i].normal.y < 0.45f) continue;

                if (RayBuffer[i].distance < bestDist)
                {
                    bestDist = RayBuffer[i].distance;
                    cachedHitPoint = RayBuffer[i].point;
                    cachedHitNormal = RayBuffer[i].normal;
                    cachedHeight = Mathf.Max(0f, RayBuffer[i].distance - 0.85f);
                    hasGroundHit = true;
                }
            }
        }

        private static Mesh GetOrCreateQuadMesh()
        {
            if (sharedQuadMesh != null) return sharedQuadMesh;

            sharedQuadMesh = new Mesh { name = "MM2_UnderCarShadowQuad" };
            sharedQuadMesh.vertices = new[]
            {
                new Vector3(-0.5f, 0f, -0.5f),
                new Vector3( 0.5f, 0f, -0.5f),
                new Vector3( 0.5f, 0f,  0.5f),
                new Vector3(-0.5f, 0f,  0.5f)
            };
            sharedQuadMesh.normals = new[]
            {
                Vector3.up, Vector3.up, Vector3.up, Vector3.up
            };
            sharedQuadMesh.uv = new[]
            {
                new Vector2(0f, 0f),
                new Vector2(1f, 0f),
                new Vector2(1f, 1f),
                new Vector2(0f, 1f)
            };
            sharedQuadMesh.triangles = new[] { 0, 2, 1, 0, 3, 2 };
            sharedQuadMesh.RecalculateBounds();
            return sharedQuadMesh;
        }

        private static Texture2D GetOrCreateShadowTexture()
        {
            if (sharedShadowTex != null) return sharedShadowTex;

            const int res = 64;
            sharedShadowTex = new Texture2D(res, res, TextureFormat.RGBA32, false)
            {
                name = "MM2_UnderCarShadowTex",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            Color32[] pixels = new Color32[res * res];
            for (int y = 0; y < res; y++)
            {
                float ny = ((y + 0.5f) / res) * 2f - 1f;
                for (int x = 0; x < res; x++)
                {
                    float nx = ((x + 0.5f) / res) * 2f - 1f;
                    // Signed distance to a soft rounded rectangle inside [-1, 1]^2
                    float qx = Mathf.Max(Mathf.Abs(nx) - 0.52f, 0f);
                    float qy = Mathf.Max(Mathf.Abs(ny) - 0.56f, 0f);
                    float dist = Mathf.Sqrt(qx * qx + qy * qy);
                    float edge = Mathf.Clamp01(1f - dist / 0.44f);
                    float alpha = edge * edge * (3f - 2f * edge);
                    byte a = (byte)Mathf.RoundToInt(Mathf.Clamp01(alpha) * 255f);
                    pixels[y * res + x] = new Color32(0, 0, 0, a);
                }
            }

            sharedShadowTex.SetPixels32(pixels);
            sharedShadowTex.Apply(false, true);
            return sharedShadowTex;
        }

        private static Material GetOrCreateBaseMaterial()
        {
            if (sharedBaseMaterial != null) return sharedBaseMaterial;

            Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
            if (shader == null) shader = Shader.Find("Sprites/Default");

            Texture2D tex = GetOrCreateShadowTexture();
            sharedBaseMaterial = new Material(shader)
            {
                name = "MM2_UnderCarShadowMat",
                mainTexture = tex
            };
            if (sharedBaseMaterial.HasProperty("_BaseMap")) sharedBaseMaterial.SetTexture("_BaseMap", tex);
            if (sharedBaseMaterial.HasProperty("_MainTex")) sharedBaseMaterial.SetTexture("_MainTex", tex);
            if (sharedBaseMaterial.HasProperty("_BaseColor")) sharedBaseMaterial.SetColor("_BaseColor", new Color(0f, 0f, 0f, 0.72f));
            sharedBaseMaterial.color = new Color(0f, 0f, 0f, 0.72f);

            if (sharedBaseMaterial.HasProperty("_Cull")) sharedBaseMaterial.SetFloat("_Cull", 2f);
            if (sharedBaseMaterial.HasProperty("_Surface")) sharedBaseMaterial.SetFloat("_Surface", 1f);
            if (sharedBaseMaterial.HasProperty("_Blend")) sharedBaseMaterial.SetFloat("_Blend", 0f);
            if (sharedBaseMaterial.HasProperty("_SrcBlend")) sharedBaseMaterial.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (sharedBaseMaterial.HasProperty("_DstBlend")) sharedBaseMaterial.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (sharedBaseMaterial.HasProperty("_SrcBlendAlpha")) sharedBaseMaterial.SetFloat("_SrcBlendAlpha", (float)BlendMode.One);
            if (sharedBaseMaterial.HasProperty("_DstBlendAlpha")) sharedBaseMaterial.SetFloat("_DstBlendAlpha", (float)BlendMode.OneMinusSrcAlpha);
            if (sharedBaseMaterial.HasProperty("_ZWrite")) sharedBaseMaterial.SetFloat("_ZWrite", 0f);
            if (sharedBaseMaterial.HasProperty("_AlphaClip")) sharedBaseMaterial.SetFloat("_AlphaClip", 0f);
            sharedBaseMaterial.DisableKeyword("_ALPHATEST_ON");
            sharedBaseMaterial.DisableKeyword("_ALPHAPREMULTIPLY_ON");
            sharedBaseMaterial.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            sharedBaseMaterial.SetOverrideTag("RenderType", "Transparent");
            sharedBaseMaterial.SetShaderPassEnabled("DepthOnly", false);
            sharedBaseMaterial.SetShaderPassEnabled("ShadowCaster", false);
            sharedBaseMaterial.renderQueue = (int)RenderQueue.Transparent - 50;
            return sharedBaseMaterial;
        }
    }
}
