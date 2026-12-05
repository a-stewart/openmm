using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace MM2.Vehicle
{
    /// <summary>
    /// Centralized world-space collision shatter VFX system for Open Madness:
    /// glittering glass shard bursts (storefronts, bus shelters, heavy crashes)
    /// and tumbling collision debris flecks.
    /// </summary>
    public sealed class MM2CollisionEffects : MonoBehaviour
    {
        private static MM2CollisionEffects _instance;

        private ParticleSystem glassShardSystem;
        private ParticleSystem debrisSystem;

        private static Material _glassShardMaterial;
        private static Material _debrisMaterial;
        private static Mesh _shardMesh;

        private static MM2CollisionEffects EnsureInstance()
        {
            if (_instance != null) return _instance;

            GameObject go = new GameObject("MM2_CollisionEffects");
            _instance = go.AddComponent<MM2CollisionEffects>();
            _instance.BuildSystems();
            return _instance;
        }

        private void OnEnable()
        {
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        private void OnDisable()
        {
            SceneManager.sceneLoaded -= OnSceneLoaded;
        }

        private void OnDestroy()
        {
            if (_instance == this) _instance = null;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (glassShardSystem != null) glassShardSystem.Clear(true);
            if (debrisSystem != null) debrisSystem.Clear(true);
        }

        /// <summary>
        /// Emits a glittering shower of fine translucent glass splinters (storefronts, bus stops, headlight/windshield crashes).
        /// </summary>
        public static void EmitGlassShards(
            Vector3 worldPoint,
            Vector3 launchDirection,
            float baseSpeedMs,
            int count = 26,
            float spreadRadius = 0.45f)
        {
            MM2CollisionEffects fx = EnsureInstance();
            if (fx == null || fx.glassShardSystem == null) return;

            Vector3 dir = launchDirection.sqrMagnitude > 0.01f ? launchDirection.normalized : Vector3.up;
            float speed = Mathf.Clamp(baseSpeedMs, 3.5f, 22f);

            var emitParams = new ParticleSystem.EmitParams();
            for (int i = 0; i < count; i++)
            {
                Vector3 spread = new Vector3(
                    Random.Range(-1f, 1f),
                    Random.Range(0.15f, 1.15f),
                    Random.Range(-1f, 1f)
                ).normalized;

                emitParams.position = worldPoint + Random.insideUnitSphere * spreadRadius;
                emitParams.velocity = dir * (speed * Random.Range(0.45f, 1.20f))
                                    + spread * Random.Range(2.2f, 6.8f);
                emitParams.startSize = Random.Range(0.08f, 0.24f);
                emitParams.startLifetime = Random.Range(0.65f, 1.45f);
                emitParams.rotation3D = new Vector3(
                    Random.Range(0f, 360f),
                    Random.Range(0f, 360f),
                    Random.Range(0f, 360f));
                emitParams.angularVelocity3D = Random.insideUnitSphere * 620f;

                float tint = Random.Range(0.84f, 1.0f);
                emitParams.startColor = new Color(tint * 0.88f, tint * 0.96f, 1.0f, Random.Range(0.62f, 0.88f));

                fx.glassShardSystem.Emit(emitParams, 1);
            }
        }

        /// <summary>
        /// Emits small tumbling dark/metallic debris flecks on heavy vehicle impacts.
        /// </summary>
        public static void EmitDebrisFlecks(
            Vector3 worldPoint,
            Vector3 worldNormal,
            Vector3 slideVelocity,
            float intensity01)
        {
            MM2CollisionEffects fx = EnsureInstance();
            if (fx == null || fx.debrisSystem == null) return;

            float clamped = Mathf.Clamp01(intensity01);
            int count = Mathf.RoundToInt(Mathf.Lerp(6f, 20f, clamped));
            Vector3 normal = worldNormal.sqrMagnitude > 0.01f ? worldNormal.normalized : Vector3.up;

            var emitParams = new ParticleSystem.EmitParams();
            for (int i = 0; i < count; i++)
            {
                Vector3 rand = Random.onUnitSphere;
                if (Vector3.Dot(rand, normal) < 0f) rand = -rand;

                emitParams.position = worldPoint + normal * 0.08f + Random.insideUnitSphere * 0.16f;
                emitParams.velocity = normal * Random.Range(2.5f, 7.5f)
                                    + rand * Random.Range(2.0f, 6.5f)
                                    + Vector3.ClampMagnitude(slideVelocity * 0.35f, 8f)
                                    + Vector3.up * Random.Range(1.5f, 4.5f);
                emitParams.startSize = Random.Range(0.06f, 0.17f);
                emitParams.startLifetime = Random.Range(0.55f, 1.25f);
                emitParams.rotation3D = new Vector3(Random.Range(0f, 360f), Random.Range(0f, 360f), Random.Range(0f, 360f));
                emitParams.angularVelocity3D = Random.insideUnitSphere * 540f;

                float shade = Random.Range(0.14f, 0.42f);
                emitParams.startColor = new Color(shade, shade, shade * 1.05f, 0.92f);

                fx.debrisSystem.Emit(emitParams, 1);
            }
        }

        private void BuildSystems()
        {
            glassShardSystem = CreateMeshShardParticleSystem("MM2_GlassShardBurst", GetOrCreateGlassShardMaterial(), 320);
            debrisSystem = CreateMeshShardParticleSystem("MM2_DebrisFlecks", GetOrCreateDebrisMaterial(), 240);
        }

        private ParticleSystem CreateMeshShardParticleSystem(string objName, Material mat, int maxParticles)
        {
            GameObject go = new GameObject(objName);
            go.transform.SetParent(transform, false);

            ParticleSystem ps = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.loop = false;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.gravityModifier = 1.65f;
            main.maxParticles = maxParticles;
            main.startRotation3D = true;
            main.startSpeed = 0f;
            main.startLifetime = 1.0f;
            main.startSize = 0.15f;

            var emission = ps.emission;
            emission.enabled = false;

            var colorOverLife = ps.colorOverLifetime;
            colorOverLife.enabled = true;
            Gradient grad = new Gradient();
            grad.SetKeys(
                new[]
                {
                    new GradientColorKey(Color.white, 0f),
                    new GradientColorKey(Color.white, 1f)
                },
                new[]
                {
                    new GradientAlphaKey(1f, 0f),
                    new GradientAlphaKey(1f, 0.65f),
                    new GradientAlphaKey(0f, 1f)
                }
            );
            colorOverLife.color = new ParticleSystem.MinMaxGradient(grad);

            var psr = go.GetComponent<ParticleSystemRenderer>();
            if (psr != null)
            {
                psr.renderMode = ParticleSystemRenderMode.Mesh;
                psr.mesh = GetOrCreateShardMesh();
                psr.sharedMaterial = mat;
                psr.shadowCastingMode = ShadowCastingMode.Off;
                psr.receiveShadows = false;
            }

            return ps;
        }

        private static Mesh GetOrCreateShardMesh()
        {
            if (_shardMesh != null) return _shardMesh;

            _shardMesh = new Mesh { name = "MM2_VfxShardMesh" };
            Vector3[] verts =
            {
                new Vector3(-0.55f, -0.35f, 0f),
                new Vector3( 0.62f, -0.18f, 0f),
                new Vector3( 0.25f,  0.58f, 0f),
                new Vector3(-0.42f,  0.30f, 0f),
                new Vector3(-0.55f, -0.35f, 0f),
                new Vector3( 0.62f, -0.18f, 0f),
                new Vector3( 0.25f,  0.58f, 0f),
                new Vector3(-0.42f,  0.30f, 0f)
            };
            Vector3[] norms =
            {
                Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward,
                Vector3.back, Vector3.back, Vector3.back, Vector3.back
            };
            Vector2[] uvs =
            {
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f),
                new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f)
            };
            int[] tris =
            {
                0, 2, 1, 0, 3, 2,
                4, 5, 6, 4, 6, 7
            };

            _shardMesh.vertices = verts;
            _shardMesh.normals = norms;
            _shardMesh.uv = uvs;
            _shardMesh.triangles = tris;
            _shardMesh.RecalculateBounds();
            return _shardMesh;
        }

        private static Material GetOrCreateGlassShardMaterial()
        {
            if (_glassShardMaterial != null) return _glassShardMaterial;

            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");

            _glassShardMaterial = new Material(shader)
            {
                name = "MM2_GlassShardParticleMat",
                mainTexture = Texture2D.whiteTexture
            };
            ConfigureTransparentMaterial(_glassShardMaterial);
            return _glassShardMaterial;
        }

        private static Material GetOrCreateDebrisMaterial()
        {
            if (_debrisMaterial != null) return _debrisMaterial;

            Shader shader = Shader.Find("Sprites/Default");
            if (shader == null) shader = Shader.Find("Universal Render Pipeline/Particles/Unlit");

            _debrisMaterial = new Material(shader)
            {
                name = "MM2_DebrisFleckMat",
                mainTexture = Texture2D.whiteTexture
            };
            ConfigureTransparentMaterial(_debrisMaterial);
            return _debrisMaterial;
        }

        private static void ConfigureTransparentMaterial(Material mat)
        {
            if (mat.HasProperty("_MainTex")) mat.SetTexture("_MainTex", Texture2D.whiteTexture);
            if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", Texture2D.whiteTexture);
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", Color.white);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", Color.white);
            if (mat.HasProperty("_Surface")) mat.SetFloat("_Surface", 1f);
            if (mat.HasProperty("_Blend")) mat.SetFloat("_Blend", 0f);
            if (mat.HasProperty("_SrcBlend")) mat.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            if (mat.HasProperty("_DstBlend")) mat.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 0f);
            if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", 0f);

            mat.DisableKeyword("_ALPHATEST_ON");
            mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            mat.SetOverrideTag("RenderType", "Transparent");
            mat.SetShaderPassEnabled("DepthOnly", false);
            mat.SetShaderPassEnabled("ShadowCaster", false);
            mat.renderQueue = (int)RenderQueue.Transparent;
        }
    }
}
