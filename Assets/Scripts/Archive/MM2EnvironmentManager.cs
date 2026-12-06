using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif
using MM2.AI;
using MM2.CameraSystem;
using MM2.UI;
using MM2.Vehicle;

namespace MM2.Archive
{
    /// <summary>
    /// Time-of-Day (Morning, Noon, Evening, Night) and Weather (Clear, Cloudy, Foggy, Rainy) manager:
    /// - Combined condition index `idx = Weather + TimeOfDay * 4` (`0..15`).
    /// - Parses `city/<map>.lt00` .. `city/<map>.lt15` (Key, Fill1, Fill2 headings/pitches/colors + packed ARGB Ambient).
    /// - Parses `city/<map>.sky` (`sky_dome` / `sky_dome_l` + rotation speed `0.005` rad/s) and
    ///   `city/<map>_fog.csv` (16 rows of RGB fog color + fog start/end distances), selecting sky texture
    ///   `sky_<w><t>_f` / `skylondon_<w><t>_l` (`<w>` in `c,p,f,r`, `<t>` in `m,a,d,n`).
    /// - Night & Rain texture variants:
    ///   Swaps `<tex>` -> `<tex>_fa` when `Weather == 3` (Rainy) and `<tex>` -> `<tex>_ni` when `TimeOfDay == 3` (Night).
    /// - Rain particle birth rule:
    ///   Loads `tune/rain.asBirthRule` and `texture/ptx_rain.tex`.
    /// - Weather audio:
    ///   Loops `rainexterior.22k` / `raininterior.22k` + `thunder.22k` in Rainy weather, and `foghorn.22k` in Foggy weather.
    /// - Weather physics & headlights:
    ///   Sets `WeatherFriction` to `0.75f` (Rainy Night) or `0.80f` (Rainy Day),
    ///   modulated by each car's `CarFrictionHandling`, and enables vehicle headlights in Evening, Night, Foggy, or Rainy.
    /// </summary>
    public sealed class MM2EnvironmentManager : MonoBehaviour
    {
        public static readonly string[] TimeOfDayNames = { "Morning", "Noon", "Evening", "Night" };
        public static readonly string[] WeatherNames = { "Clear", "Cloudy", "Foggy", "Rainy" };

        private static readonly char[] WeatherCodeChars = { 'c', 'p', 'f', 'r' };
        // Matches shader order in sky_dome.pkg (SF) and sky_dome_l.pkg (London):
        // 0 = Morning ('a' = AM), 1 = Noon ('n' = Noon), 2 = Evening ('d' = Dusk), 3 = Night ('m' = Midnight)
        private static readonly char[] TimeCodeChars = { 'a', 'n', 'd', 'm' };

        public struct LightConditionSpec
        {
            public float KeyHeading;
            public float KeyPitch;
            public Color KeyColor;

            public float Fill1Heading;
            public float Fill1Pitch;
            public Color Fill1Color;

            public float Fill2Heading;
            public float Fill2Pitch;
            public Color Fill2Color;

            public Color AmbientColor;
        }

        public struct FogConditionSpec
        {
            public Color FogColor;
            public float FogStart;
            public float FogEnd;
            public string Description;
        }

        public struct RainBirthRuleSpec
        {
            public Vector3 PositionVar;
            public Vector3 Velocity;
            public float SpewRate;
            public float Radius;
            public float Life;
        }

        private sealed class RegisteredMaterialEntry
        {
            public Material Material;
            public string BaseTextureName;
            public bool IsRoadOrSidewalk;
            public bool IsGlowOrLamp;
            public bool IsWater;
            public bool IsFacadeEligible;
            public float BaseSmoothness;
            public bool HasAnimatedSequence;
            public float AnimFps;
            public Texture2D[] ActiveFrames;
            public bool ActiveUsingNightFrames;
            public int LastFrameIndex = -1;
        }

        public static MM2EnvironmentManager Instance { get; private set; }

        /// <summary>
        /// Global surface friction multiplier for weather conditions.
        /// 1.0 in Clear/Cloudy, 0.92 in Foggy, 0.80 in daytime Rainy, 0.75 in Night Rainy.
        /// </summary>
        public static float WeatherFriction { get; private set; } = 1.0f;

        /// <summary>
        /// True when the active player vehicle or camera is underneath a static tunnel, overpass,
        /// or parking-garage ceiling.
        /// </summary>
        public static bool IsPlayerUnderground { get; private set; }

        /// <summary>
        /// Smooth [0..1] blend factor for subterranean acoustic attenuation &amp; reverb.
        /// </summary>
        public static float SubterraneanFactor01 { get; private set; }

        public static int CurrentTimeOfDayIndex { get; private set; } = 1; // Noon
        public static int CurrentWeatherIndex { get; private set; } = 0;   // Clear
        public static string CurrentMapName { get; private set; } = "sf";

        private static readonly List<RegisteredMaterialEntry> registeredMaterials = new List<RegisteredMaterialEntry>(512);
        private static readonly List<RegisteredMaterialEntry> animatedMaterials = new List<RegisteredMaterialEntry>(32);
        private static readonly List<RegisteredMaterialEntry> waterMaterials = new List<RegisteredMaterialEntry>(16);
        private static Texture2D proceduralWaterNormalMap;
        private static Texture2D proceduralAsphaltNormalMap;
        private static Texture2D proceduralFacadeNormalMap;
        private static Texture2D proceduralRainPuddleMap;
        private static Material cachedHorizonWaterMaterial;
        private static readonly Dictionary<Material, RegisteredMaterialEntry> registeredByMaterial =
            new Dictionary<Material, RegisteredMaterialEntry>();
        private static readonly Dictionary<string, bool> variantExistsCache =
            new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, float> movieFpsCache =
            new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, Texture2D[]> animatedFramesCache =
            new Dictionary<string, Texture2D[]>(StringComparer.OrdinalIgnoreCase);

        private float nextSubterraneanProbeTime;
        private readonly RaycastHit[] ceilingProbeHits = new RaycastHit[8];
        private ArcadeVehicleController cachedPlayerCar;

        private readonly LightConditionSpec[] lightSpecs = new LightConditionSpec[16];
        private readonly FogConditionSpec[] fogSpecs = new FogConditionSpec[16];
        private RainBirthRuleSpec rainSpec;
        private string loadedCityForSpecs = string.Empty;

        private string skyPkgName = "sky_dome";
        private float skyYOffset = 0f;
        private float skyScale = 0.95f;
        private float skyRotSpeedRad = 0.005f;

        // Scene Lights
        private Light keyLight;
        private Light fillLight1;
        private Light fillLight2;

        // Rain Particle System
        private GameObject rainRootGo;
        private ParticleSystem rainParticles;
        private ParticleSystemRenderer rainRenderer;
        private Material rainMaterial;

        // Weather & UI Audio
        private AudioSource rainExtSource;
        private AudioSource rainIntSource;
        private AudioSource windSource;
        private AudioSource sfxOneShotSource;
        private AudioClip clipRainExterior;
        private AudioClip clipRainInterior;
        private AudioClip clipThunder;
        private AudioClip clipFoghorn;
        private AudioClip clipWind;
        private float nextAmbientEventTime;
        private float lightningFlashIntensity;

        // Cruise Mode Toast Notification
        private string toastMessage = string.Empty;
        private float toastTimer;
        private GUIStyle toastBoxStyle;
        private GUIStyle toastTitleStyle;
        private GUIStyle toastSubStyle;

        public static MM2EnvironmentManager EnsureExists()
        {
            if (Instance != null) return Instance;

            Instance = FindFirstObjectByType<MM2EnvironmentManager>();
            if (Instance != null) return Instance;

            GameObject go = new GameObject("MM2_EnvironmentManager");
            Instance = go.AddComponent<MM2EnvironmentManager>();
            return Instance;
        }

        public static void ClearRegisteredMaterials()
        {
            registeredMaterials.Clear();
            animatedMaterials.Clear();
            waterMaterials.Clear();
            registeredByMaterial.Clear();
            cachedHorizonWaterMaterial = null;
        }

        public static void RegisterDynamicMaterial(Material mat, string baseTextureName)
        {
            if (mat == null || string.IsNullOrEmpty(baseTextureName)) return;

            string cleanBase = CleanTexName(baseTextureName);
            if (string.IsNullOrEmpty(cleanBase)) return;

            // Strip any existing _ni or _fa suffix so we always track the canonical base texture name
            if (cleanBase.EndsWith("_ni", StringComparison.OrdinalIgnoreCase))
            {
                cleanBase = cleanBase.Substring(0, cleanBase.Length - 3);
            }
            else if (cleanBase.EndsWith("_fa", StringComparison.OrdinalIgnoreCase))
            {
                cleanBase = cleanBase.Substring(0, cleanBase.Length - 3);
            }

            if (registeredByMaterial.TryGetValue(mat, out RegisteredMaterialEntry existing))
            {
                existing.BaseTextureName = cleanBase;
                return;
            }

            bool isRoadOrSw =
                cleanBase.StartsWith("r1_", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r2_", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r3_", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r4", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r6_", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r8_", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("rfwy", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("rxwalk", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r_alley", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("r_int", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.StartsWith("swalk", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.IndexOf("road", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cleanBase.IndexOf("asphalt", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cleanBase.IndexOf("asphlt", StringComparison.OrdinalIgnoreCase) >= 0;

            bool isGlowOrLamp =
                cleanBase.IndexOf("glow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cleanBase.Equals("sp_light", StringComparison.OrdinalIgnoreCase) ||
                cleanBase.IndexOf("lightpost", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cleanBase.IndexOf("glass_light", StringComparison.OrdinalIgnoreCase) >= 0;

            bool isWater = IsWaterTextureName(cleanBase);

            float baseSmooth = mat.HasProperty("_Smoothness") ? mat.GetFloat("_Smoothness") : 0.08f;

            bool hasAnim = VariantTextureExists($"{cleanBase}-0002") || VariantTextureExists($"{cleanBase}-0002_ni");
            float animFps = hasAnim ? ResolveMovieFps(cleanBase) : 0f;

            bool isFacadeEligible =
                !isRoadOrSw &&
                !isWater &&
                !isGlowOrLamp &&
                !hasAnim &&
                mat.renderQueue < 2500 &&
                !mat.IsKeywordEnabled("_ALPHATEST_ON") &&
                mat.HasProperty("_BumpMap") &&
                !IsNonMasonryTextureName(cleanBase);

            var entry = new RegisteredMaterialEntry
            {
                Material = mat,
                BaseTextureName = cleanBase,
                IsRoadOrSidewalk = isRoadOrSw,
                IsGlowOrLamp = isGlowOrLamp,
                IsWater = isWater,
                IsFacadeEligible = isFacadeEligible,
                BaseSmoothness = baseSmooth,
                HasAnimatedSequence = hasAnim,
                AnimFps = animFps
            };

            registeredMaterials.Add(entry);
            registeredByMaterial[mat] = entry;
            if (hasAnim)
            {
                animatedMaterials.Add(entry);
            }
            if (isWater)
            {
                waterMaterials.Add(entry);
            }
        }

        private static bool IsWaterTextureName(string cleanBase)
        {
            if (string.IsNullOrEmpty(cleanBase)) return false;
            return cleanBase.StartsWith("s_ocean", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.StartsWith("s_thames", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.StartsWith("s_pond", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.StartsWith("s_water", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.StartsWith("l3water", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.StartsWith("t_water", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.Equals("water", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.Equals("ocean", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsNonMasonryTextureName(string cleanBase)
        {
            if (string.IsNullOrEmpty(cleanBase)) return true;
            return cleanBase.StartsWith("sky", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.IndexOf("tree", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("leaf", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("foliage", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("bush", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("hedge", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("grass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("lawn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("glass", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("fence", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("sign", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.IndexOf("shadow", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   cleanBase.StartsWith("fx", StringComparison.OrdinalIgnoreCase) ||
                   cleanBase.StartsWith("ptx_", StringComparison.OrdinalIgnoreCase);
        }

        public static int ParseTimeOfDayIndex(string timeOfDay)
        {
            if (string.IsNullOrEmpty(timeOfDay)) return 1;
            for (int i = 0; i < TimeOfDayNames.Length; i++)
            {
                if (string.Equals(TimeOfDayNames[i], timeOfDay.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            if (timeOfDay.StartsWith("Morn", StringComparison.OrdinalIgnoreCase)) return 0;
            if (timeOfDay.StartsWith("Noon", StringComparison.OrdinalIgnoreCase) ||
                timeOfDay.StartsWith("Day", StringComparison.OrdinalIgnoreCase)) return 1;
            if (timeOfDay.StartsWith("Eve", StringComparison.OrdinalIgnoreCase) ||
                timeOfDay.StartsWith("Dusk", StringComparison.OrdinalIgnoreCase) ||
                timeOfDay.StartsWith("Sun", StringComparison.OrdinalIgnoreCase)) return 2;
            if (timeOfDay.StartsWith("Nig", StringComparison.OrdinalIgnoreCase)) return 3;
            return 1;
        }

        public static int ParseWeatherIndex(string weather)
        {
            if (string.IsNullOrEmpty(weather)) return 0;
            for (int i = 0; i < WeatherNames.Length; i++)
            {
                if (string.Equals(WeatherNames[i], weather.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }
            if (weather.StartsWith("Clo", StringComparison.OrdinalIgnoreCase) ||
                weather.StartsWith("Part", StringComparison.OrdinalIgnoreCase)) return 1;
            if (weather.StartsWith("Fog", StringComparison.OrdinalIgnoreCase)) return 2;
            if (weather.StartsWith("Rain", StringComparison.OrdinalIgnoreCase) ||
                weather.StartsWith("Snow", StringComparison.OrdinalIgnoreCase)) return 3;
            return 0;
        }

        /// <summary>
        /// Computes the effective tire friction multiplier from `WeatherFriction`
        /// and the vehicle's `CarFrictionHandling`.
        /// </summary>
        public static float GetEffectiveTireFrictionMultiplier(float carFrictionHandling)
        {
            float f = WeatherFriction;
            if (f >= 0.999f) return 1.0f;

            float handling = Mathf.Max(0.1f, carFrictionHandling);
            float effective;
            if (handling < 1.0f)
            {
                effective = f + (1.0f - f) * (1.0f - handling);
            }
            else
            {
                effective = (1.0f / handling) * f;
            }
            return Mathf.Clamp(effective, 0.55f, 1.0f);
        }

        /// <summary>
        /// Returns true when vehicle headlights should automatically turn on (Evening, Night, Foggy, or Rainy).
        /// </summary>
        public static bool ShouldHeadlightsBeOn(int timeOfDayIndex, int weatherIndex)
        {
            return timeOfDayIndex == 2 || timeOfDayIndex == 3 || weatherIndex == 2 || weatherIndex == 3;
        }

        public static void EnsureAndApply(string locationOrMapName, string timeOfDay, string weather, bool showBanner = false)
        {
            MM2EnvironmentManager mgr = EnsureExists();
            CitySpec spec = MM2RuntimeCityLoader.GetCitySpec(locationOrMapName);
            string mapName = spec != null && !string.IsNullOrEmpty(spec.MapName) ? spec.MapName : "sf";
            int todIdx = ParseTimeOfDayIndex(timeOfDay);
            int weathIdx = ParseWeatherIndex(weather);
            mgr.ApplyEnvironment(mapName, todIdx, weathIdx, showBanner);
        }

        /// <summary>
        /// Returns the directional main-light shadow mode corresponding to `MM2GameSession.ShadowQuality`:
        /// 0 = Off, 1 = Low (Hard), 2 = Medium (Soft, Default), 3 = High (Soft), 4 = Ultra (Soft).
        /// </summary>
        public static LightShadows GetConfiguredMainLightShadows()
        {
            int q = Mathf.Clamp(MM2GameSession.ShadowQuality, 0, 4);
            if (q == 0) return LightShadows.None;
            if (q == 1) return LightShadows.Hard;
            return LightShadows.Soft;
        }

        /// <summary>
        /// Returns the internal render scale for `MM2GameSession.FsrMode` (AMD FSR 1.0 standard presets):
        /// 0 = Off (Native 100%), 1 = Ultra Quality (77%), 2 = Quality (67%),
        /// 3 = Balanced (59%), 4 = Performance (50%).
        /// </summary>
        public static float GetFsrRenderScale(int fsrMode)
        {
            switch (fsrMode)
            {
                case 1: return 0.77f;
                case 2: return 0.67f;
                case 3: return 0.59f;
                case 4: return 0.50f;
                default: return 1.0f;
            }
        }

        /// <summary>
        /// Applies 4K-friendly URP pipeline settings, syncs the opt-in SSAO renderer feature
        /// with `MM2GameSession.EnableSsao` (default false), configures directional shadow
        /// quality (`MM2GameSession.ShadowQuality`, default 2 = Medium: 2048px, 2 cascades, 160m),
        /// and configures AMD FidelityFX Super Resolution 1.0 (`MM2GameSession.FsrMode`, default 0 = Off).
        ///
        /// Intentionally disabled URP features (see also `PC_RPAsset.asset` &amp; `PC_Renderer.asset`
        /// and `AGENTS.md` for re-enabling instructions if future shaders require them):
        /// - `supportsCameraDepthTexture = false`: No shaders currently sample `_CameraDepthTexture`;
        ///   disabling removes a full-resolution depth copy pass every frame.
        /// - `supportsCameraOpaqueTexture = false`: No shaders currently sample `_CameraOpaqueTexture`
        ///   (no refractive distortion); disabling removes a full-resolution color copy pass every frame.
        /// - `supportsHDR = false`: Open Madness renders LDR textures without HDR bloom or HDR display
        ///   output; disabling halves 4K color-buffer memory bandwidth (`RGBA8` vs `RGBA16F`).
        /// - `PC_Renderer.asset` `m_RenderingMode = 0` (Standard Forward instead of Forward+): avoids
        ///   clustered light-binning overhead when only directional + a few local lights are active.
        /// - `PC_RPAsset.asset` `m_AdditionalLightShadowsSupported = 0`: no spot/point lights in Open
        ///   Madness cast shadows (headlights, sirens, and fill lights all use `LightShadows.None`),
        ///   and `m_SoftShadowQuality = 1` (4-tap PCF) replaces expensive 7x7 tent filtering at 4K.
        /// - `ScreenSpaceAmbientOcclusion`: Full-res DepthNormals SSAO is very costly at 4K and adds a
        ///   full-scene DepthNormals prepass; gated behind `MM2GameSession.EnableSsao` (default off).
        /// </summary>
        public static int GetConfiguredAnisoLevel()
        {
            switch (MM2GameSession.AnisotropicMode)
            {
                case 0: return 0;
                case 2: return 8;
                case 3: return 16;
                case 1:
                default: return 4;
            }
        }

        public static void ApplyUrpPerformanceSettings()
        {
            bool enableSsao = MM2GameSession.EnableSsao;
            int shadowQuality = Mathf.Clamp(MM2GameSession.ShadowQuality, 0, 4);
            int fsrMode = Mathf.Clamp(MM2GameSession.FsrMode, 0, 4);
            bool enableFsr = fsrMode > 0;
            int anisoMode = Mathf.Clamp(MM2GameSession.AnisotropicMode, 0, 3);
            int aaMode = Mathf.Clamp(MM2GameSession.AntiAliasingMode, 0, 3);
            int hdrBloomMode = Mathf.Clamp(MM2GameSession.HdrBloomMode, 0, 3);
            bool enableHdr = hdrBloomMode > 0;
            bool enableAtmosphere = MM2GameSession.EnableAtmosphere;

            // Global Anisotropic Filtering (Off = 0 cost, 4x, 8x, or 16x for crisp grazing-angle roads & facades)
            switch (anisoMode)
            {
                case 0:
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.Disable;
                    Texture.SetGlobalAnisotropicFilteringLimits(1, 1);
                    break;
                case 2:
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
                    Texture.SetGlobalAnisotropicFilteringLimits(8, 8);
                    break;
                case 3:
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.ForceEnable;
                    Texture.SetGlobalAnisotropicFilteringLimits(16, 16);
                    break;
                case 1:
                default:
                    QualitySettings.anisotropicFiltering = AnisotropicFiltering.Enable;
                    Texture.SetGlobalAnisotropicFilteringLimits(4, 4);
                    break;
            }

            ApplyUrpSettingsToAsset(QualitySettings.renderPipeline as UniversalRenderPipelineAsset, enableSsao, shadowQuality, fsrMode, enableHdr);
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset gUrp &&
                gUrp != QualitySettings.renderPipeline)
            {
                ApplyUrpSettingsToAsset(gUrp, enableSsao, shadowQuality, fsrMode, enableHdr);
            }

            SyncPostProcessingVolume(hdrBloomMode, enableAtmosphere);

            // URP runs FSR 1.0, FXAA/SMAA/TAA, HDR ACES/Bloom, and Atmospheric Color Grading/Vignette
            // inside PostProcessPass / FinalPost, which requires renderPostProcessing = true on 3D display cameras.
            // Keep renderPostProcessing disabled when all post/upscaling/AA options are Off for zero pass overhead,
            // and never enable it on offscreen RenderTexture or UI-only cameras.
            bool needsPostProcessing = enableFsr || aaMode > 0 || enableHdr || enableAtmosphere;
            AntialiasingMode desiredAa = AntialiasingMode.None;
            switch (aaMode)
            {
                case 1: desiredAa = AntialiasingMode.FastApproximateAntialiasing; break;
                case 2: desiredAa = AntialiasingMode.SubpixelMorphologicalAntiAliasing; break;
                case 3: desiredAa = AntialiasingMode.TemporalAntiAliasing; break;
            }

            Camera[] cameras = UnityEngine.Object.FindObjectsByType<Camera>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            for (int i = 0; i < cameras.Length; i++)
            {
                Camera cam = cameras[i];
                if (cam == null || cam.targetTexture != null) continue;
                if (cam.name == "MM2_MenuDisplay1Camera") continue;

                UniversalAdditionalCameraData camData = cam.GetUniversalAdditionalCameraData();
                if (camData != null)
                {
                    camData.renderPostProcessing = needsPostProcessing;
                    camData.antialiasing = desiredAa;
                    camData.antialiasingQuality = AntialiasingQuality.Medium;
                }
            }

            LightShadows desiredShadows = GetConfiguredMainLightShadows();
            if (Instance != null && Instance.keyLight != null)
            {
                Instance.keyLight.shadows = desiredShadows;
            }
            else
            {
                Light[] lights = UnityEngine.Object.FindObjectsByType<Light>(FindObjectsSortMode.None);
                for (int i = 0; i < lights.Length; i++)
                {
                    Light l = lights[i];
                    if (l != null && l.type == LightType.Directional &&
                        l.name != "MM2_FillLight1" && l.name != "MM2_FillLight2")
                    {
                        l.shadows = desiredShadows;
                    }
                }
            }
            if (Instance != null)
            {
                if (Instance.playerCarReflectionProbe != null)
                {
                    Instance.playerCarReflectionProbe.hdr = enableHdr;
                }
            }
        }

        private static Volume globalPostVolume;
        private static VolumeProfile globalPostProfile;
        private static Tonemapping globalTonemapping;
        private static Bloom globalBloom;
        private static ColorAdjustments globalColorAdjustments;
        private static Vignette globalVignette;

        public static void RefreshAtmosphereAndFog()
        {
            ApplyUrpPerformanceSettings();
            if (Instance != null && !string.IsNullOrEmpty(Instance.loadedCityForSpecs))
            {
                int combinedIdx = CurrentWeatherIndex + CurrentTimeOfDayIndex * 4;
                if (combinedIdx >= 0 && combinedIdx < Instance.fogSpecs.Length)
                {
                    Instance.ApplyFogSettings(
                        Instance.fogSpecs[combinedIdx],
                        CurrentTimeOfDayIndex,
                        CurrentWeatherIndex,
                        out _,
                        out _,
                        out _
                    );
                }
            }
        }

        private static void SyncPostProcessingVolume(int hdrBloomMode, bool enableAtmosphere)
        {
            bool enableHdr = hdrBloomMode > 0;
            if (!enableHdr && !enableAtmosphere)
            {
                if (globalPostVolume != null)
                {
                    globalPostVolume.enabled = false;
                }
                return;
            }

            if (globalPostVolume == null)
            {
                GameObject volGo = new GameObject("MM2_GlobalPostVolume");
                UnityEngine.Object.DontDestroyOnLoad(volGo);
                globalPostVolume = volGo.AddComponent<Volume>();
                globalPostVolume.isGlobal = true;
                globalPostVolume.priority = 10f;
                globalPostProfile = ScriptableObject.CreateInstance<VolumeProfile>();
                globalPostProfile.name = "MM2_RuntimePostProfile";
                globalPostVolume.profile = globalPostProfile;

                globalTonemapping = globalPostProfile.Add<Tonemapping>(true);
                globalTonemapping.mode.overrideState = true;
                globalTonemapping.mode.value = TonemappingMode.ACES;

                globalBloom = globalPostProfile.Add<Bloom>(true);
                globalBloom.threshold.overrideState = true;
                globalBloom.intensity.overrideState = true;
                globalBloom.scatter.overrideState = true;
                globalBloom.clamp.overrideState = true;
                globalBloom.highQualityFiltering.overrideState = true;

                globalColorAdjustments = globalPostProfile.Add<ColorAdjustments>(true);
                globalColorAdjustments.postExposure.overrideState = true;
                globalColorAdjustments.contrast.overrideState = true;
                globalColorAdjustments.colorFilter.overrideState = true;
                globalColorAdjustments.saturation.overrideState = true;

                globalVignette = globalPostProfile.Add<Vignette>(true);
                globalVignette.color.overrideState = true;
                globalVignette.intensity.overrideState = true;
                globalVignette.smoothness.overrideState = true;
            }

            globalPostVolume.enabled = true;
            if (globalTonemapping != null)
            {
                globalTonemapping.active = enableHdr;
                globalTonemapping.mode.value = TonemappingMode.ACES;
            }
            if (globalBloom != null)
            {
                globalBloom.active = enableHdr;
                if (enableHdr)
                {
                    globalBloom.threshold.value = 1.05f;
                    globalBloom.clamp.value = 6.5f;
                    switch (hdrBloomMode)
                    {
                        case 1: // Low
                            globalBloom.intensity.value = 0.28f;
                            globalBloom.scatter.value = 0.62f;
                            globalBloom.highQualityFiltering.value = false;
                            break;
                        case 2: // Medium
                            globalBloom.intensity.value = 0.50f;
                            globalBloom.scatter.value = 0.68f;
                            globalBloom.highQualityFiltering.value = false;
                            break;
                        case 3: // High
                        default:
                            globalBloom.intensity.value = 0.80f;
                            globalBloom.scatter.value = 0.74f;
                            globalBloom.highQualityFiltering.value = true;
                            break;
                    }
                }
            }

            if (globalColorAdjustments != null)
            {
                globalColorAdjustments.active = enableAtmosphere;
                if (enableAtmosphere)
                {
                    int tod = CurrentTimeOfDayIndex;
                    int weath = CurrentWeatherIndex;

                    float exposure = 0.04f;
                    float contrast = 7f;
                    float saturation = 8f;
                    Color filter = Color.white;

                    switch (tod)
                    {
                        case 0: // Morning: warm crisp sunrise
                            exposure = 0.06f;
                            contrast = 5f;
                            saturation = 6f;
                            filter = new Color(1.03f, 0.99f, 0.94f, 1f);
                            break;
                        case 1: // Noon: clear daylight pop
                            exposure = 0.04f;
                            contrast = 7f;
                            saturation = 8f;
                            filter = new Color(1.00f, 1.00f, 1.01f, 1f);
                            break;
                        case 2: // Evening: golden-hour sunset warmth
                            exposure = 0.05f;
                            contrast = 8f;
                            saturation = 10f;
                            filter = new Color(1.07f, 0.96f, 0.88f, 1f);
                            break;
                        case 3: // Night: deep cool midnight cinema
                            exposure = 0.08f;
                            contrast = 10f;
                            saturation = 5f;
                            filter = new Color(0.92f, 0.96f, 1.06f, 1f);
                            break;
                    }

                    if (weath == 1) // Cloudy
                    {
                        contrast -= 2f;
                        saturation -= 4f;
                        filter *= new Color(0.98f, 0.99f, 1.01f, 1f);
                    }
                    else if (weath == 2) // Foggy
                    {
                        exposure += 0.04f;
                        contrast -= 5f;
                        saturation -= 12f;
                        filter *= new Color(0.97f, 0.99f, 1.02f, 1f);
                    }
                    else if (weath == 3) // Rainy
                    {
                        contrast += 4f;
                        saturation -= 8f;
                        filter *= new Color(0.95f, 0.98f, 1.04f, 1f);
                    }

                    globalColorAdjustments.postExposure.value = exposure;
                    globalColorAdjustments.contrast.value = contrast;
                    globalColorAdjustments.saturation.value = saturation;
                    globalColorAdjustments.colorFilter.value = filter;
                }
            }

            if (globalVignette != null)
            {
                globalVignette.active = enableAtmosphere;
                if (enableAtmosphere)
                {
                    float vig = CurrentTimeOfDayIndex == 3 ? 0.21f : (CurrentTimeOfDayIndex == 2 ? 0.18f : 0.13f);
                    if (CurrentWeatherIndex >= 2) vig = Mathf.Max(vig, 0.19f);
                    globalVignette.color.value = new Color(0.02f, 0.03f, 0.05f, 1f);
                    globalVignette.intensity.value = vig;
                    globalVignette.smoothness.value = 0.48f;
                }
            }
        }

        private static void ApplyUrpSettingsToAsset(UniversalRenderPipelineAsset urp, bool enableSsao, int shadowQuality, int fsrMode, bool enableHdr)
        {
            if (urp == null) return;

            // Keep depth & opaque copies disabled for 4K fillrate/bandwidth savings;
            // HDR is opt-in via HdrBloomMode (0 = Off -> RGBA8 LDR for half color-buffer bandwidth).
            urp.supportsCameraDepthTexture = false;
            urp.supportsCameraOpaqueTexture = false;
            urp.supportsHDR = enableHdr;

            // AMD FidelityFX Super Resolution 1.0 (EASU spatial upsampling + RCAS sharpening)
            if (fsrMode > 0)
            {
                urp.renderScale = GetFsrRenderScale(fsrMode);
                urp.upscalingFilter = UpscalingFilterSelection.FSR;
                urp.fsrOverrideSharpness = false; // Uses AMD's recommended default 0.92 RCAS sharpness
            }
            else
            {
                urp.renderScale = 1.0f;
                urp.upscalingFilter = UpscalingFilterSelection.Auto;
                urp.fsrOverrideSharpness = false;
            }

            // Shadow quality tiers:
            //   0 = Off    : 0m distance (relies on MM2UnderCarShadow grounded contact shadows)
            //   1 = Low    : 1024px, 1 cascade, 90m, hard shadows
            //   2 = Medium : 2048px, 2 cascades (split 0.28 -> crisp 0..45m near car), 160m, 4-tap soft (Default)
            //   3 = High   : 2048px, 4 cascades, 240m, soft shadows
            //   4 = Ultra  : 4096px, 4 cascades, 380m, soft shadows
            switch (shadowQuality)
            {
                case 0:
                    urp.shadowDistance = 0f;
                    urp.shadowCascadeCount = 1;
                    urp.mainLightShadowmapResolution = 512;
                    break;
                case 1:
                    urp.mainLightShadowmapResolution = 1024;
                    urp.shadowCascadeCount = 1;
                    urp.shadowDistance = 90f;
                    break;
                case 3:
                    urp.mainLightShadowmapResolution = 2048;
                    urp.shadowCascadeCount = 4;
                    urp.cascade4Split = new Vector3(0.08f, 0.22f, 0.50f);
                    urp.shadowDistance = 240f;
                    break;
                case 4:
                    urp.mainLightShadowmapResolution = 4096;
                    urp.shadowCascadeCount = 4;
                    urp.cascade4Split = new Vector3(0.06f, 0.18f, 0.45f);
                    urp.shadowDistance = 380f;
                    break;
                case 2:
                default:
                    urp.mainLightShadowmapResolution = 2048;
                    urp.shadowCascadeCount = 2;
                    urp.cascade2Split = 0.28f;
                    urp.shadowDistance = 160f;
                    break;
            }

            ReadOnlySpan<ScriptableRendererData> renderers = urp.rendererDataList;
            for (int r = 0; r < renderers.Length; r++)
            {
                ScriptableRendererData rd = renderers[r];
                if (rd == null || rd.rendererFeatures == null) continue;

                bool changed = false;
                var features = rd.rendererFeatures;
                for (int f = 0; f < features.Count; f++)
                {
                    ScriptableRendererFeature feat = features[f];
                    if (feat == null) continue;
                    string fName = feat.name ?? string.Empty;
                    string tName = feat.GetType().Name;
                    if (fName.IndexOf("AmbientOcclusion", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        tName.IndexOf("AmbientOcclusion", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        if (feat.isActive != enableSsao)
                        {
                            feat.SetActive(enableSsao);
                            changed = true;
                        }
                    }
                }
                if (changed)
                {
                    rd.SetDirty();
                }
            }
        }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            ApplyUrpPerformanceSettings();
            EnsureAudioSources();
        }

        private void Update()
        {
            long _pt = MM2PerfProfiler.Begin();
            UpdateImpl();
            MM2PerfProfiler.End("Environment.Update", _pt);
        }

        private void UpdateImpl()
        {
            float dt = Time.deltaTime;

            // Handle Cruise Mode real-time '[' (Time of Day) and ']' (Weather) hotkeys
            CheckCruiseHotkeys();

            // Probe for static tunnel/overpass/garage ceilings for subterranean audio zones
            UpdateSubterraneanProbe(dt);

            // Cycle animated city & water .movie texture sequences (e.g. s_ocean, s_thames, billboards)
            UpdateAnimatedTextures(Time.time);

            // Scroll procedural wave normals on reflective water materials (zero cost when disabled)
            if (MM2GameSession.EnableEnhancedWater)
            {
                UpdateEnhancedWaterScroll(Time.time);
            }

            // Pooled nearby AI traffic/police/opponent headlight beams (zero cost when mode < 2)
            if (MM2GameSession.DynamicVehicleLightsMode >= 2)
            {
                UpdatePooledAiHeadlights();
            }
            else if (pooledAiHeadlightsActive)
            {
                DisablePooledAiHeadlights();
            }

            // Update rain particle follower and audio crossfade
            UpdateWeatherEffectsAndAudio(dt);

            // Lazily attach real-time car reflection probe once PlayerVehicle is ready (zero cost when mode != 2)
            if (MM2GameSession.VehicleReflectionMode == 2 && playerCarReflectionProbe == null)
            {
                carProbeRetryTimer -= dt;
                if (carProbeRetryTimer <= 0f)
                {
                    carProbeRetryTimer = 0.5f;
                    SyncCarReflectionProbe();
                }
            }

            if (toastTimer > 0f)
            {
                toastTimer = Mathf.Max(0f, toastTimer - Time.unscaledDeltaTime);
            }
        }

        private void CheckCruiseHotkeys()
        {
            // Only allow '[' and ']' cycling in Cruise mode while actively driving (menu closed)
            bool isCruise = string.Equals(MM2GameSession.RaceType, "Cruise", StringComparison.OrdinalIgnoreCase);
            if (!isCruise) return;
            if (MM2RaceManager.Instance != null && MM2RaceManager.Instance.IsRaceActive) return;
            if (MM2MenuController.IsMenuOpen) return;

            bool cycleTod = false;
            bool cycleWeather = false;

#if ENABLE_INPUT_SYSTEM
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.leftBracketKey.wasPressedThisFrame) cycleTod = true;
                if (kb.rightBracketKey.wasPressedThisFrame) cycleWeather = true;
            }
#else
            if (Input.GetKeyDown(KeyCode.LeftBracket)) cycleTod = true;
            if (Input.GetKeyDown(KeyCode.RightBracket)) cycleWeather = true;
#endif

            if (cycleTod)
            {
                int nextTod = (CurrentTimeOfDayIndex + 1) % TimeOfDayNames.Length;
                MM2GameSession.TimeOfDay = TimeOfDayNames[nextTod];
                PlayUiConditionSound(nextTod, -1);
                ApplyEnvironment(CurrentMapName, nextTod, CurrentWeatherIndex, showBanner: true);
            }
            else if (cycleWeather)
            {
                int nextWeath = (CurrentWeatherIndex + 1) % WeatherNames.Length;
                MM2GameSession.Weather = WeatherNames[nextWeath];
                PlayUiConditionSound(-1, nextWeath);
                ApplyEnvironment(CurrentMapName, CurrentTimeOfDayIndex, nextWeath, showBanner: true);
            }
        }

        public void ApplyEnvironment(string mapName, int timeOfDayIndex, int weatherIndex, bool showBanner = false)
        {
            MM2ArchiveSystem.EnsureInitialized();

            if (string.IsNullOrEmpty(mapName)) mapName = "sf";
            mapName = mapName.Trim().ToLowerInvariant();

            timeOfDayIndex = Mathf.Clamp(timeOfDayIndex, 0, 3);
            weatherIndex = Mathf.Clamp(weatherIndex, 0, 3);

            CurrentMapName = mapName;
            CurrentTimeOfDayIndex = timeOfDayIndex;
            CurrentWeatherIndex = weatherIndex;

            MM2GameSession.TimeOfDay = TimeOfDayNames[timeOfDayIndex];
            MM2GameSession.Weather = WeatherNames[weatherIndex];

            ApplyUrpPerformanceSettings();

            if (!string.Equals(loadedCityForSpecs, mapName, StringComparison.OrdinalIgnoreCase))
            {
                LoadCityEnvironmentSpecs(mapName);
                loadedCityForSpecs = mapName;
            }

            int combinedIdx = weatherIndex + timeOfDayIndex * 4;
            LightConditionSpec lt = lightSpecs[combinedIdx];
            FogConditionSpec fg = fogSpecs[combinedIdx];

            // 1. Update global WeatherFriction
            if (weatherIndex == 3) // Rainy
            {
                WeatherFriction = (timeOfDayIndex == 3) ? 0.75f : 0.80f;
            }
            else if (weatherIndex == 2) // Foggy
            {
                WeatherFriction = 0.92f;
            }
            else
            {
                WeatherFriction = 1.0f;
            }

            // 2. Apply Fog & Camera Clear Color
            ApplyFogSettings(fg, timeOfDayIndex, weatherIndex, out Color activeFogColor, out float activeFogStart, out float activeFogEnd);

            // 3. Apply 3-Point Directional Lighting & Ambient
            ApplyLightingSettings(lt, activeFogColor, timeOfDayIndex, weatherIndex);

            // 4. Apply Sky Dome Texture & Parameters
            ApplySkyDomeSettings(mapName, timeOfDayIndex, weatherIndex, activeFogColor, activeFogStart, activeFogEnd);

            // 5. Apply Horizon Water Plane Tint & Smoothness
            ApplyHorizonWaterSettings(lt, activeFogColor, timeOfDayIndex, weatherIndex);

            // 6. Swap City & Banger Textures (_ni for Night, _fa for Rainy) & Wet Road Specular
            ApplyDynamicMaterialVariants(timeOfDayIndex, weatherIndex);

            // 7. Configure Rain Particle System & Weather Audio
            ConfigureWeatherParticlesAndAudio(timeOfDayIndex, weatherIndex);

            // 8. Refresh Playable & AI Vehicle Headlights and Wet-Road Wheel Grip
            RefreshAllVehiclesInScene(timeOfDayIndex, weatherIndex);

            if (showBanner)
            {
                toastMessage = $"TIME: {TimeOfDayNames[timeOfDayIndex].ToUpperInvariant()}   |   WEATHER: {WeatherNames[weatherIndex].ToUpperInvariant()}";
                toastTimer = 3.2f;
            }

            Debug.Log(
                $"[MM2EnvironmentManager] Applied [{combinedIdx:D2}] {TimeOfDayNames[timeOfDayIndex]} / {WeatherNames[weatherIndex]} " +
                $"for city '{mapName}' (Fog={activeFogStart:F0}..{activeFogEnd:F0}m, WeatherFriction={WeatherFriction:F2})"
            );
        }

        // =====================================================================
        // ARCHIVE PARSERS (.lt00..15, _fog.csv, .sky, rain.asBirthRule)
        // =====================================================================
        private void LoadCityEnvironmentSpecs(string mapName)
        {
            string fallbackMap = (mapName == "london") ? "london" : "sf";

            // 1. Parse .sky
            skyPkgName = (mapName == "london") ? "sky_dome_l" : "sky_dome";
            skyYOffset = 0f;
            skyScale = 0.95f;
            skyRotSpeedRad = 0.005f;

            string skyText = MM2ArchiveSystem.ReadFileText($"city/{mapName}.sky");
            if (string.IsNullOrEmpty(skyText))
            {
                skyText = MM2ArchiveSystem.ReadFileText($"city/{fallbackMap}.sky");
            }
            if (!string.IsNullOrEmpty(skyText))
            {
                string[] lines = skyText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string raw in lines)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    string[] tok = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (tok.Length >= 1) skyPkgName = tok[0].Trim();
                    if (tok.Length >= 2) float.TryParse(tok[1], NumberStyles.Float, CultureInfo.InvariantCulture, out skyYOffset);
                    if (tok.Length >= 3) float.TryParse(tok[2], NumberStyles.Float, CultureInfo.InvariantCulture, out skyScale);
                    if (tok.Length >= 4) float.TryParse(tok[3], NumberStyles.Float, CultureInfo.InvariantCulture, out skyRotSpeedRad);
                    break;
                }
            }

            // 2. Parse _fog.csv (16 rows after header)
            InitializeDefaultFogSpecs();
            string fogCsv = MM2ArchiveSystem.ReadFileText($"city/{mapName}_fog.csv");
            if (string.IsNullOrEmpty(fogCsv))
            {
                fogCsv = MM2ArchiveSystem.ReadFileText($"city/{fallbackMap}_fog.csv");
            }
            if (!string.IsNullOrEmpty(fogCsv))
            {
                string[] lines = fogCsv.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                int rowIdx = 0;
                for (int i = 0; i < lines.Length && rowIdx < 16; i++)
                {
                    string line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("fog", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string[] cols = line.Split(',');
                    if (cols.Length >= 5 &&
                        float.TryParse(cols[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float r) &&
                        float.TryParse(cols[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float g) &&
                        float.TryParse(cols[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float b) &&
                        float.TryParse(cols[3].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fStart) &&
                        float.TryParse(cols[4].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float fEnd))
                    {
                        fogSpecs[rowIdx] = new FogConditionSpec
                        {
                            FogColor = new Color(Mathf.Clamp01(r / 255f), Mathf.Clamp01(g / 255f), Mathf.Clamp01(b / 255f), 1f),
                            FogStart = Mathf.Max(0f, fStart),
                            FogEnd = Mathf.Max(fStart + 10f, fEnd),
                            Description = cols.Length >= 6 ? cols[5].Trim() : $"{rowIdx}"
                        };
                        rowIdx++;
                    }
                }
            }

            // 3. Parse .lt00 .. .lt15
            for (int idx = 0; idx < 16; idx++)
            {
                string ltText = MM2ArchiveSystem.ReadFileText($"city/{mapName}.lt{idx:D2}");
                if (string.IsNullOrEmpty(ltText))
                {
                    ltText = MM2ArchiveSystem.ReadFileText($"city/{fallbackMap}.lt{idx:D2}");
                }
                lightSpecs[idx] = ParseLtFile(ltText, idx);
            }

            // 4. Parse tune/rain.asBirthRule
            rainSpec = new RainBirthRuleSpec
            {
                PositionVar = new Vector3(25f, 0f, 25f),
                Velocity = new Vector3(2f, -35f, 0f),
                SpewRate = 200f,
                Radius = 0.5f,
                Life = 1.0f
            };
            string rainText = MM2ArchiveSystem.ReadFileText("tune/rain.asBirthRule");
            if (!string.IsNullOrEmpty(rainText))
            {
                string[] lines = rainText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (string raw in lines)
                {
                    string[] tok = raw.Trim().Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                    if (tok.Length < 2) continue;
                    if (string.Equals(tok[0], "PositionVar", StringComparison.OrdinalIgnoreCase) && tok.Length >= 4)
                    {
                        rainSpec.PositionVar = new Vector3(
                            ParseFloat(tok[1], 25f),
                            ParseFloat(tok[2], 0f),
                            ParseFloat(tok[3], 25f));
                    }
                    else if (string.Equals(tok[0], "Velocity", StringComparison.OrdinalIgnoreCase) && tok.Length >= 4)
                    {
                        rainSpec.Velocity = new Vector3(
                            ParseFloat(tok[1], 2f),
                            ParseFloat(tok[2], -35f),
                            ParseFloat(tok[3], 0f));
                    }
                    else if (string.Equals(tok[0], "SpewRate", StringComparison.OrdinalIgnoreCase))
                    {
                        rainSpec.SpewRate = ParseFloat(tok[1], 200f);
                    }
                    else if (string.Equals(tok[0], "Radius", StringComparison.OrdinalIgnoreCase))
                    {
                        rainSpec.Radius = ParseFloat(tok[1], 0.5f);
                    }
                    else if (string.Equals(tok[0], "Life", StringComparison.OrdinalIgnoreCase))
                    {
                        rainSpec.Life = ParseFloat(tok[1], 1.0f);
                    }
                }
            }
        }

        private void InitializeDefaultFogSpecs()
        {
            for (int i = 0; i < 16; i++)
            {
                int tod = i / 4;
                int weath = i % 4;
                Color c = tod == 3
                    ? new Color(0.06f, 0.07f, 0.12f, 1f)
                    : (tod == 2 ? new Color(0.85f, 0.65f, 0.50f, 1f) : new Color(0.62f, 0.68f, 0.78f, 1f));
                float start = (weath == 2) ? 5f : (weath == 3 ? 40f : 600f);
                float end = (weath == 2) ? 100f : (weath == 3 ? 220f : 1000f);
                fogSpecs[i] = new FogConditionSpec
                {
                    FogColor = c,
                    FogStart = start,
                    FogEnd = end,
                    Description = $"{WeatherNames[weath]}-{TimeOfDayNames[tod]}"
                };
            }
        }

        private static LightConditionSpec ParseLtFile(string text, int idx)
        {
            var spec = new LightConditionSpec
            {
                KeyHeading = 2.2f,
                KeyPitch = -0.8f,
                KeyColor = Color.white,
                Fill1Heading = 1.5f,
                Fill1Pitch = -0.5f,
                Fill1Color = new Color(0.5f, 0.5f, 0.6f, 1f),
                Fill2Heading = 4.5f,
                Fill2Pitch = -0.3f,
                Fill2Color = new Color(0.6f, 0.6f, 0.7f, 1f),
                AmbientColor = new Color(0.2f, 0.2f, 0.25f, 1f)
            };

            if (string.IsNullOrEmpty(text)) return spec;

            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                string[] tok = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (tok.Length < 2) continue;

                string key = tok[0];
                if (string.Equals(key, "KeyHeading", StringComparison.OrdinalIgnoreCase))
                {
                    spec.KeyHeading = ParseFloat(tok[1], spec.KeyHeading);
                }
                else if (string.Equals(key, "KeyPitch", StringComparison.OrdinalIgnoreCase))
                {
                    spec.KeyPitch = ParseFloat(tok[1], spec.KeyPitch);
                }
                else if (string.Equals(key, "KeyColor", StringComparison.OrdinalIgnoreCase) && tok.Length >= 4)
                {
                    spec.KeyColor = new Color(
                        Mathf.Clamp01(ParseFloat(tok[1], 1f)),
                        Mathf.Clamp01(ParseFloat(tok[2], 1f)),
                        Mathf.Clamp01(ParseFloat(tok[3], 1f)),
                        1f);
                }
                else if (string.Equals(key, "Fill1Heading", StringComparison.OrdinalIgnoreCase))
                {
                    spec.Fill1Heading = ParseFloat(tok[1], spec.Fill1Heading);
                }
                else if (string.Equals(key, "Fill1Pitch", StringComparison.OrdinalIgnoreCase))
                {
                    spec.Fill1Pitch = ParseFloat(tok[1], spec.Fill1Pitch);
                }
                else if (string.Equals(key, "Fill1Color", StringComparison.OrdinalIgnoreCase) && tok.Length >= 4)
                {
                    spec.Fill1Color = new Color(
                        Mathf.Clamp01(ParseFloat(tok[1], 0.5f)),
                        Mathf.Clamp01(ParseFloat(tok[2], 0.5f)),
                        Mathf.Clamp01(ParseFloat(tok[3], 0.5f)),
                        1f);
                }
                else if (string.Equals(key, "Fill2Heading", StringComparison.OrdinalIgnoreCase))
                {
                    spec.Fill2Heading = ParseFloat(tok[1], spec.Fill2Heading);
                }
                else if (string.Equals(key, "Fill2Pitch", StringComparison.OrdinalIgnoreCase))
                {
                    spec.Fill2Pitch = ParseFloat(tok[1], spec.Fill2Pitch);
                }
                else if (string.Equals(key, "Fill2Color", StringComparison.OrdinalIgnoreCase) && tok.Length >= 4)
                {
                    spec.Fill2Color = new Color(
                        Mathf.Clamp01(ParseFloat(tok[1], 0.5f)),
                        Mathf.Clamp01(ParseFloat(tok[2], 0.5f)),
                        Mathf.Clamp01(ParseFloat(tok[3], 0.5f)),
                        1f);
                }
                else if (string.Equals(key, "Ambient", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(tok[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int packedAmb))
                    {
                        uint u = unchecked((uint)packedAmb);
                        float ar = ((u >> 16) & 0xFF) / 255f;
                        float ag = ((u >> 8) & 0xFF) / 255f;
                        float ab = (u & 0xFF) / 255f;
                        spec.AmbientColor = new Color(ar, ag, ab, 1f);
                    }
                }
            }

            return spec;
        }

        // =====================================================================
        // FOG, LIGHTING, SKY DOME & HORIZON WATER APPLICATION
        // =====================================================================
        private void ApplyFogSettings(
            FogConditionSpec fg,
            int todIdx,
            int weathIdx,
            out Color activeFogColor,
            out float activeFogStart,
            out float activeFogEnd
        )
        {
            activeFogColor = fg.FogColor;

            // In Night conditions where the CSV fog color is near pure black (0,0,0),
            // give a subtle deep midnight blue-slate tint so distant silhouettes and fog horizon read cleanly.
            if (todIdx == 3)
            {
                activeFogColor = new Color(
                    Mathf.Max(activeFogColor.r, 0.035f),
                    Mathf.Max(activeFogColor.g, 0.045f),
                    Mathf.Max(activeFogColor.b, 0.085f),
                    1f
                );
            }
            else if (weathIdx == 3)
            {
                // Retail daytime/evening Rainy CSV fog rows (e.g. SF 30,25,20 or London 25,20,20) become
                // nearly pitch-black in Linear color space, turning distant bridges & buildings into dark
                // silhouettes against the cloudy storm sky dome. Lift overly dark daytime rain fog toward
                // an overcast misty grey-slate haze matching the sky horizon.
                float lum = activeFogColor.r * 0.299f + activeFogColor.g * 0.587f + activeFogColor.b * 0.114f;
                if (lum < 0.32f)
                {
                    Color targetStormHaze = todIdx == 2
                        ? new Color(0.30f, 0.25f, 0.26f, 1f)   // Rainy Evening: muted dusky purple-grey
                        : todIdx == 0
                            ? new Color(0.40f, 0.42f, 0.44f, 1f) // Rainy Morning: cool misty grey
                            : new Color(0.45f, 0.43f, 0.42f, 1f); // Rainy Noon: overcast warm storm grey
                    float liftBlend = Mathf.Clamp01((0.32f - lum) / 0.26f);
                    activeFogColor = Color.Lerp(activeFogColor, targetStormHaze, liftBlend * 0.85f);
                }
            }

            if (weathIdx == 2) // Foggy: thick, authentic near-camera fog
            {
                activeFogStart = Mathf.Clamp(fg.FogStart, 2f, 20f);
                activeFogEnd = Mathf.Clamp(Mathf.Max(fg.FogEnd * 1.35f, 95f), 90f, 180f);
            }
            else if (weathIdx == 3) // Rainy: misty rain visibility
            {
                activeFogStart = Mathf.Clamp(Mathf.Max(fg.FogStart, 45f), 35f, 95f);
                activeFogEnd = Mathf.Clamp(Mathf.Max(fg.FogEnd * 1.9f, 340f), 320f, 620f);
            }
            else if (weathIdx == 1) // Cloudy: overcast horizon haze
            {
                activeFogStart = Mathf.Max(150f, fg.FogStart * 1.15f);
                activeFogEnd = Mathf.Max(550f, fg.FogEnd * 1.45f);
            }
            else // Clear: long-distance atmospheric haze
            {
                activeFogStart = Mathf.Max(300f, fg.FogStart * 1.35f);
                activeFogEnd = Mathf.Max(850f, fg.FogEnd * 1.65f);
            }

            if (MM2GameSession.EnableAtmosphere && weathIdx <= 1)
            {
                // Opt-in aerial perspective: soften distant horizon transitions with gentle atmospheric depth haze
                activeFogStart *= 0.78f;
                activeFogEnd *= 0.88f;
                if (todIdx == 2) // Evening golden horizon glow
                {
                    activeFogColor = Color.Lerp(activeFogColor, new Color(0.76f, 0.54f, 0.42f, 1f), 0.18f);
                }
                else if (todIdx == 0) // Morning warm-blue mist
                {
                    activeFogColor = Color.Lerp(activeFogColor, new Color(0.66f, 0.70f, 0.78f, 1f), 0.15f);
                }
                else if (todIdx == 1) // Noon crisp azure aerial perspective
                {
                    activeFogColor = Color.Lerp(activeFogColor, new Color(0.62f, 0.72f, 0.86f, 1f), 0.14f);
                }
            }

            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.Linear;
            RenderSettings.fogColor = activeFogColor;
            RenderSettings.fogStartDistance = activeFogStart;
            RenderSettings.fogEndDistance = activeFogEnd;

            Camera cam = Camera.main;
            if (cam != null)
            {
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = activeFogColor;
                if (cam.farClipPlane < 2500f || cam.farClipPlane > 3500f)
                {
                    cam.farClipPlane = 3500f;
                }
            }
        }

        private void ApplyLightingSettings(
            LightConditionSpec lt,
            Color activeFogColor,
            int todIdx,
            int weathIdx
        )
        {
            EnsureSceneLights();

            // Street-grid-friendly diagonal sun/moon angles so tall downtown buildings cast crisp diagonal shadows
            // partway across streets (rather than blocking 100% of street-level light) and vehicles cast clear shadows.
            Quaternion keyRot;
            if (todIdx == 0) // Morning: warm sun from East-Southeast
            {
                keyRot = Quaternion.Euler(46f, -68f, 0f);
            }
            else if (todIdx == 1) // Noon: high overhead midday sun
            {
                keyRot = Quaternion.Euler(58f, -32f, 0f);
            }
            else if (todIdx == 2) // Evening: golden sunset sun from West-Southwest
            {
                keyRot = Quaternion.Euler(42f, 58f, 0f);
            }
            else // Night: diagonal moonlight casting crisp building shadows down hills
            {
                keyRot = Quaternion.Euler(52f, -72f, 0f);
            }

            if (keyLight != null)
            {
                keyLight.transform.rotation = keyRot;
                RenderSettings.sun = keyLight;
            }
            if (fillLight1 != null)
            {
                fillLight1.transform.rotation = HeadingPitchToRotation(lt.Fill1Heading, lt.Fill1Pitch, 0.35f);
            }
            if (fillLight2 != null)
            {
                fillLight2.transform.rotation = HeadingPitchToRotation(lt.Fill2Heading, lt.Fill2Pitch, 0.28f);
            }

            // Compute Time-of-Day & Weather balanced colors and intensities for Unity URP Lit materials
            Color keyCol = lt.KeyColor;
            Color fill1Col = lt.Fill1Color;
            Color fill2Col = lt.Fill2Color;
            Color ambCol = lt.AmbientColor;

            float keyIntensity;
            float fill1Intensity;
            float fill2Intensity;
            float shadowStrength;

            if (todIdx == 0) // Morning: warm golden-rose morning light
            {
                Color morningTint = new Color(1.0f, 0.91f, 0.78f, 1f);
                keyCol = Color.Lerp(keyCol, morningTint, 0.45f);
                keyIntensity = weathIdx == 0 ? 1.30f : (weathIdx == 1 ? 1.00f : (weathIdx == 2 ? 0.72f : 0.62f));
                fill1Intensity = 0.40f;
                fill2Intensity = 0.30f;
                shadowStrength = weathIdx == 0 ? 0.68f : (weathIdx == 1 ? 0.48f : 0.25f);

                Color minAmb = new Color(0.48f, 0.45f, 0.50f, 1f);
                ambCol = Color.Lerp(MaxColor(ambCol, minAmb), activeFogColor, 0.30f);
            }
            else if (todIdx == 1) // Noon: bright sunny overhead daylight with crisp shadows
            {
                Color noonSun = new Color(1.0f, 0.98f, 0.92f, 1f);
                keyCol = weathIdx == 0 ? noonSun : Color.Lerp(keyCol, noonSun, 0.50f);
                keyIntensity = weathIdx == 0 ? 1.50f : (weathIdx == 1 ? 1.15f : (weathIdx == 2 ? 0.82f : 0.70f));
                fill1Intensity = 0.45f;
                fill2Intensity = 0.35f;
                shadowStrength = weathIdx == 0 ? 0.72f : (weathIdx == 1 ? 0.50f : 0.28f);

                Color minAmb = new Color(0.56f, 0.58f, 0.64f, 1f);
                ambCol = Color.Lerp(MaxColor(ambCol, minAmb), activeFogColor, 0.25f);
            }
            else if (todIdx == 2) // Evening: warm sunset amber/coral glow and dusk shadows
            {
                Color sunsetTint = new Color(1.0f, 0.68f, 0.42f, 1f);
                keyCol = Color.Lerp(keyCol, sunsetTint, 0.55f);
                fill1Col = Color.Lerp(fill1Col, new Color(0.58f, 0.45f, 0.70f, 1f), 0.40f);
                keyIntensity = weathIdx == 0 ? 1.18f : (weathIdx == 1 ? 0.90f : (weathIdx == 2 ? 0.60f : 0.52f));
                fill1Intensity = 0.35f;
                fill2Intensity = 0.28f;
                shadowStrength = weathIdx == 0 ? 0.70f : (weathIdx == 1 ? 0.48f : 0.25f);

                Color duskAmb = new Color(0.40f, 0.32f, 0.38f, 1f);
                ambCol = Color.Lerp(MaxColor(ambCol, duskAmb), activeFogColor, 0.28f);
            }
            else // Night (todIdx == 3): crisp cool moonlight with visible building/car shadows and glowing _ni windows
            {
                Color moonTint = new Color(0.58f, 0.66f, 0.88f, 1f);
                keyCol = Color.Lerp(lt.KeyColor * 0.4f + moonTint * 0.6f, moonTint, 0.60f);
                fill1Col = new Color(0.32f, 0.38f, 0.56f, 1f);
                fill2Col = new Color(0.35f, 0.32f, 0.46f, 1f);

                keyIntensity = weathIdx == 0 ? 0.52f : (weathIdx == 1 ? 0.40f : (weathIdx == 2 ? 0.28f : 0.25f));
                fill1Intensity = 0.18f;
                fill2Intensity = 0.14f;
                shadowStrength = weathIdx == 0 ? 0.58f : (weathIdx == 1 ? 0.42f : 0.25f);

                ambCol = new Color(0.18f, 0.20f, 0.28f, 1f);
            }

            if (keyLight != null)
            {
                keyLight.color = keyCol;
                keyLight.intensity = keyIntensity;
                keyLight.shadows = GetConfiguredMainLightShadows();
                keyLight.shadowStrength = shadowStrength;
            }
            if (fillLight1 != null)
            {
                fillLight1.color = fill1Col;
                fillLight1.intensity = fill1Intensity;
                fillLight1.shadows = LightShadows.None;
            }
            if (fillLight2 != null)
            {
                fillLight2.color = fill2Col;
                fillLight2.intensity = fill2Intensity;
                fillLight2.shadows = LightShadows.None;
            }

            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = ambCol;
            RenderSettings.ambientIntensity = 1.0f;

            UpdateEnvironmentReflectionCubemap(todIdx, weathIdx, keyCol, ambCol);
        }

        private Cubemap envReflectionCubemap;
        private ReflectionProbe playerCarReflectionProbe;
        private float carProbeRetryTimer;

        public void RefreshReflectionSetting()
        {
            int mode = Mathf.Clamp(MM2GameSession.VehicleReflectionMode, 0, 2);
            if (mode == 0)
            {
                DestroyCarReflectionProbe();
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
                RenderSettings.customReflectionTexture = null;
                bool isRainy = CurrentWeatherIndex == 3;
                bool isFoggy = CurrentWeatherIndex == 2;
                RenderSettings.reflectionIntensity = isRainy ? 0.20f : (isFoggy ? 0.35f : 0.72f);
                return;
            }

            int combinedIdx = CurrentWeatherIndex + CurrentTimeOfDayIndex * 4;
            LightConditionSpec lt = lightSpecs[Mathf.Clamp(combinedIdx, 0, 15)];
            UpdateEnvironmentReflectionCubemap(CurrentTimeOfDayIndex, CurrentWeatherIndex, lt.KeyColor, lt.AmbientColor);
            SyncCarReflectionProbe();
        }

        private void DestroyCarReflectionProbe()
        {
            QualitySettings.realtimeReflectionProbes = false;
            if (playerCarReflectionProbe != null)
            {
                Destroy(playerCarReflectionProbe.gameObject);
                playerCarReflectionProbe = null;
            }
        }

        private void SyncCarReflectionProbe()
        {
            if (MM2GameSession.VehicleReflectionMode != 2)
            {
                DestroyCarReflectionProbe();
                return;
            }

            QualitySettings.realtimeReflectionProbes = true;

            if (playerCarReflectionProbe == null)
            {
                ArcadeVehicleController playerCar = FindFirstObjectByType<ArcadeVehicleController>();
                if (playerCar == null) return;

                GameObject probeGo = new GameObject("MM2_CarReflectionProbe");
                probeGo.transform.SetParent(playerCar.transform, false);
                probeGo.transform.localPosition = new Vector3(0f, 1.85f, 0f);
                probeGo.transform.localRotation = Quaternion.identity;

                playerCarReflectionProbe = probeGo.AddComponent<ReflectionProbe>();
                playerCarReflectionProbe.mode = ReflectionProbeMode.Realtime;
                playerCarReflectionProbe.refreshMode = ReflectionProbeRefreshMode.EveryFrame;
                playerCarReflectionProbe.timeSlicingMode = ReflectionProbeTimeSlicingMode.IndividualFaces;
                playerCarReflectionProbe.resolution = 128;
                playerCarReflectionProbe.nearClipPlane = 2.6f;
                playerCarReflectionProbe.farClipPlane = 800f;
                playerCarReflectionProbe.hdr = MM2GameSession.HdrBloomMode > 0;
                playerCarReflectionProbe.boxProjection = false;
                playerCarReflectionProbe.size = new Vector3(16f, 10f, 16f);
                playerCarReflectionProbe.importance = 10;
                playerCarReflectionProbe.cullingMask = ~(1 << 30 | 1 << 5);
                playerCarReflectionProbe.clearFlags = ReflectionProbeClearFlags.SolidColor;
            }

            playerCarReflectionProbe.backgroundColor = RenderSettings.fogColor;
            playerCarReflectionProbe.intensity = CurrentTimeOfDayIndex == 3 ? 0.75f : 1.0f;
            playerCarReflectionProbe.enabled = true;
        }

        private void UpdateEnvironmentReflectionCubemap(int todIdx, int weathIdx, Color keyCol, Color ambCol)
        {
            if (MM2GameSession.VehicleReflectionMode <= 0)
            {
                DestroyCarReflectionProbe();
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
                RenderSettings.customReflectionTexture = null;
                return;
            }

            const int Size = 32;
            if (envReflectionCubemap == null)
            {
                envReflectionCubemap = new Cubemap(Size, TextureFormat.RGBA32, true)
                {
                    name = "MM2_VehicleEnvReflectionCubemap",
                    filterMode = FilterMode.Bilinear
                };
            }

            // Pick crisp sky zenith, horizon band, and ground bounce colors per TimeOfDay & Weather
            Color skyZenith;
            Color skyHorizon;
            Color groundCol;
            float reflIntensity;

            if (todIdx == 0) // Morning
            {
                skyZenith = weathIdx >= 2 ? new Color(0.55f, 0.60f, 0.66f) : new Color(0.38f, 0.62f, 0.92f);
                skyHorizon = weathIdx >= 2 ? new Color(0.72f, 0.75f, 0.78f) : new Color(0.95f, 0.86f, 0.74f);
                groundCol = new Color(0.24f, 0.25f, 0.27f);
                reflIntensity = weathIdx >= 2 ? 0.58f : 0.82f;
            }
            else if (todIdx == 1) // Noon
            {
                skyZenith = weathIdx >= 2 ? new Color(0.50f, 0.55f, 0.60f) : new Color(0.22f, 0.54f, 0.96f);
                skyHorizon = weathIdx >= 2 ? new Color(0.70f, 0.73f, 0.76f) : new Color(0.84f, 0.92f, 1.00f);
                groundCol = new Color(0.26f, 0.27f, 0.29f);
                reflIntensity = weathIdx >= 2 ? 0.62f : 0.90f;
            }
            else if (todIdx == 2) // Evening
            {
                skyZenith = weathIdx >= 2 ? new Color(0.32f, 0.30f, 0.36f) : new Color(0.22f, 0.28f, 0.52f);
                skyHorizon = weathIdx >= 2 ? new Color(0.56f, 0.46f, 0.42f) : new Color(1.00f, 0.56f, 0.26f);
                groundCol = new Color(0.18f, 0.16f, 0.18f);
                reflIntensity = weathIdx >= 2 ? 0.55f : 0.85f;
            }
            else // Night
            {
                skyZenith = new Color(0.05f, 0.08f, 0.16f);
                skyHorizon = new Color(0.24f, 0.26f, 0.36f);
                groundCol = new Color(0.07f, 0.07f, 0.09f);
                reflIntensity = 0.55f;
            }

            Vector3 sunDir = keyLight != null ? -keyLight.transform.forward : new Vector3(0.4f, 0.7f, 0.5f).normalized;
            float sunBoost = weathIdx == 0 ? 1.0f : (weathIdx == 1 ? 0.45f : 0.12f);

            Color[] facePixels = new Color[Size * Size];
            CubemapFace[] faces =
            {
                CubemapFace.PositiveX, CubemapFace.NegativeX,
                CubemapFace.PositiveY, CubemapFace.NegativeY,
                CubemapFace.PositiveZ, CubemapFace.NegativeZ
            };

            for (int f = 0; f < faces.Length; f++)
            {
                CubemapFace face = faces[f];
                for (int y = 0; y < Size; y++)
                {
                    float v = ((y + 0.5f) / Size) * 2f - 1f;
                    for (int x = 0; x < Size; x++)
                    {
                        float u = ((x + 0.5f) / Size) * 2f - 1f;
                        Vector3 dir = CubemapTexelDirection(face, u, v);

                        Color col;
                        if (dir.y >= 0f)
                        {
                            float t = Mathf.Pow(Mathf.Clamp01(dir.y), 0.55f);
                            col = Color.Lerp(skyHorizon, skyZenith, t);
                        }
                        else
                        {
                            float t = Mathf.Clamp01(-dir.y * 3.5f);
                            col = Color.Lerp(skyHorizon * 0.65f, groundCol, t);
                        }

                        // Subtle specular sun/moon highlight band for crisp hood & roof reflections
                        float sunDot = Mathf.Max(0f, Vector3.Dot(dir, sunDir));
                        float sunGlow = Mathf.Pow(sunDot, 24f) * sunBoost;
                        col += keyCol * (sunGlow * 0.95f);
                        col.a = 1f;
                        facePixels[y * Size + x] = col;
                    }
                }
                envReflectionCubemap.SetPixels(facePixels, face);
            }

            envReflectionCubemap.Apply(updateMipmaps: true, makeNoLongerReadable: false);
            RenderSettings.defaultReflectionMode = DefaultReflectionMode.Custom;
            RenderSettings.customReflectionTexture = envReflectionCubemap;
            RenderSettings.reflectionIntensity = reflIntensity;
            SyncCarReflectionProbe();
        }

        private static Vector3 CubemapTexelDirection(CubemapFace face, float u, float v)
        {
            switch (face)
            {
                case CubemapFace.PositiveX: return new Vector3( 1f, -v, -u).normalized;
                case CubemapFace.NegativeX: return new Vector3(-1f, -v,  u).normalized;
                case CubemapFace.PositiveY: return new Vector3( u,  1f,  v).normalized;
                case CubemapFace.NegativeY: return new Vector3( u, -1f, -v).normalized;
                case CubemapFace.PositiveZ: return new Vector3( u, -v,  1f).normalized;
                default:                    return new Vector3(-u, -v, -1f).normalized;
            }
        }

        private void EnsureSceneLights()
        {
            const float TargetShadowDistance = 380f;
            QualitySettings.shadowDistance = TargetShadowDistance;
            if (QualitySettings.renderPipeline is UniversalRenderPipelineAsset qUrp)
            {
                qUrp.shadowDistance = TargetShadowDistance;
                qUrp.shadowCascadeCount = 4;
            }
            if (GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset gUrp)
            {
                gUrp.shadowDistance = TargetShadowDistance;
                gUrp.shadowCascadeCount = 4;
            }

            if (keyLight == null)
            {
                Light[] lights = FindObjectsByType<Light>(FindObjectsSortMode.None);
                foreach (Light l in lights)
                {
                    if (l != null && l.type == LightType.Directional &&
                        !l.name.StartsWith("MM2_FillLight", StringComparison.Ordinal))
                    {
                        keyLight = l;
                        break;
                    }
                }

                if (keyLight == null)
                {
                    GameObject keyGo = new GameObject("Directional Light");
                    keyLight = keyGo.AddComponent<Light>();
                    keyLight.type = LightType.Directional;
                }
            }

            if (fillLight1 == null)
            {
                Transform t = transform.Find("MM2_FillLight1");
                GameObject go = t != null ? t.gameObject : new GameObject("MM2_FillLight1");
                go.transform.SetParent(transform, false);
                fillLight1 = go.GetComponent<Light>();
                if (fillLight1 == null)
                {
                    fillLight1 = go.AddComponent<Light>();
                }
                fillLight1.type = LightType.Directional;
                fillLight1.shadows = LightShadows.None;
            }

            if (fillLight2 == null)
            {
                Transform t = transform.Find("MM2_FillLight2");
                GameObject go = t != null ? t.gameObject : new GameObject("MM2_FillLight2");
                go.transform.SetParent(transform, false);
                fillLight2 = go.GetComponent<Light>();
                if (fillLight2 == null)
                {
                    fillLight2 = go.AddComponent<Light>();
                }
                fillLight2.type = LightType.Directional;
                fillLight2.shadows = LightShadows.None;
            }
        }

        private static Color MaxColor(Color a, Color b)
        {
            return new Color(Mathf.Max(a.r, b.r), Mathf.Max(a.g, b.g), Mathf.Max(a.b, b.b), 1f);
        }

        private static Quaternion HeadingPitchToRotation(float headingRad, float pitchRad, float minDownwardSin)
        {
            // Convert spherical heading/pitch to Unity directional light rotation,
            // clamped downward so light always shines from above.
            float cosP = Mathf.Max(0.25f, Mathf.Abs(Mathf.Cos(pitchRad)));
            float downY = -Mathf.Max(minDownwardSin, Mathf.Abs(Mathf.Sin(pitchRad)));
            Vector3 lightDir = new Vector3(
                -Mathf.Cos(headingRad) * cosP,
                downY,
                Mathf.Sin(headingRad) * cosP
            ).normalized;

            return lightDir.sqrMagnitude > 0.001f ? Quaternion.LookRotation(lightDir, Vector3.up) : Quaternion.Euler(50f, -30f, 0f);
        }

        private void ApplySkyDomeSettings(
            string mapName,
            int todIdx,
            int weathIdx,
            Color activeFogColor,
            float activeFogStart,
            float activeFogEnd
        )
        {
            GameObject skyGo = GameObject.Find("Runtime_SkyDome");
            if (skyGo == null) return;

            var follower = skyGo.GetComponent<MM2SkyDomeFollower>();
            if (follower != null)
            {
                follower.ConfigureSkyParameters(skyYOffset, skyRotSpeedRad, activeFogStart, activeFogEnd);
            }

            var mr = skyGo.GetComponent<MeshRenderer>();
            if (mr == null || mr.sharedMaterial == null) return;

            char wChar = WeatherCodeChars[Mathf.Clamp(weathIdx, 0, 3)];
            char tChar = TimeCodeChars[Mathf.Clamp(todIdx, 0, 3)];

            // Candidate sky texture names from sky_dome.pkg (SF) and sky_dome_l.pkg (London)
            string[] candidates = string.Equals(mapName, "london", StringComparison.OrdinalIgnoreCase)
                ? new[]
                {
                    $"skylondon_{wChar}{tChar}_l",
                    $"sky_{wChar}{tChar}_l",
                    $"sky_{wChar}{tChar}_f"
                }
                : new[]
                {
                    $"sky_{wChar}{tChar}_f",
                    $"skylondon_{wChar}{tChar}_l",
                    $"sky_{wChar}{tChar}_l"
                };

            Texture2D skyTex = null;
            foreach (string cand in candidates)
            {
                var info = MM2RuntimeDecoders.LoadTexture(cand);
                if (info.Texture != null)
                {
                    skyTex = info.Texture;
                    break;
                }
            }

            Material mat = mr.sharedMaterial;
            if (skyTex != null)
            {
                mat.mainTexture = skyTex;
                if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", skyTex);
            }

            // Subtle sky tint so Night/Rain/Fog skies blend naturally with the horizon
            Color skyTint = Color.white;
            if (todIdx == 3)
            {
                skyTint = new Color(0.75f, 0.78f, 0.90f, 1f);
            }
            else if (weathIdx == 3)
            {
                skyTint = new Color(0.82f, 0.84f, 0.88f, 1f);
            }
            if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", skyTint);
            if (mat.HasProperty("_Color")) mat.SetColor("_Color", skyTint);
        }

        private static void ApplyHorizonWaterSettings(
            LightConditionSpec lt,
            Color activeFogColor,
            int todIdx,
            int weathIdx
        )
        {
            GameObject waterGo = GameObject.Find("Runtime_HorizonWater");
            if (waterGo == null) return;

            var mr = waterGo.GetComponent<MeshRenderer>();
            if (mr == null || mr.sharedMaterial == null) return;

            Material wMat = mr.sharedMaterial;
            Color waterTint;
            float waterSmoothness;

            if (todIdx == 3) // Night
            {
                waterTint = new Color(0.18f, 0.22f, 0.34f, 1f);
                waterSmoothness = 0.45f;
            }
            else if (todIdx == 2) // Evening
            {
                waterTint = new Color(0.85f, 0.68f, 0.58f, 1f);
                waterSmoothness = 0.40f;
            }
            else if (todIdx == 0) // Morning
            {
                waterTint = new Color(0.88f, 0.86f, 0.84f, 1f);
                waterSmoothness = 0.30f;
            }
            else // Noon
            {
                waterTint = weathIdx >= 2 ? new Color(0.72f, 0.76f, 0.80f, 1f) : Color.white;
                waterSmoothness = weathIdx == 3 ? 0.50f : 0.25f;
            }

            if (wMat.HasProperty("_BaseColor")) wMat.SetColor("_BaseColor", waterTint);
            if (wMat.HasProperty("_Color")) wMat.SetColor("_Color", waterTint);
            if (wMat.HasProperty("_Smoothness")) wMat.SetFloat("_Smoothness", waterSmoothness);

            cachedHorizonWaterMaterial = wMat;
            ApplyEnhancedWaterToMaterial(wMat, waterSmoothness, todIdx, isHorizonWater: true);
        }

        private static Texture2D GetOrCreateWaterNormalMap()
        {
            if (proceduralWaterNormalMap != null) return proceduralWaterNormalMap;

            const int Size = 128;
            Texture2D tex = new Texture2D(Size, Size, TextureFormat.RGBA32, mipChain: true, linear: true)
            {
                name = "MM2_ProceduralWaterNormal",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Bilinear,
                anisoLevel = Mathf.Max(1, GetConfiguredAnisoLevel())
            };

            Color[] pixels = new Color[Size * Size];
            const float TwoPi = Mathf.PI * 2f;

            for (int y = 0; y < Size; y++)
            {
                float v = y / (float)Size;
                for (int x = 0; x < Size; x++)
                {
                    float u = x / (float)Size;

                    // Sum 4 seamless periodic wave octaves (integer frequencies guarantee zero edge seams)
                    float p1 = TwoPi * (2f * u + 1f * v);
                    float p2 = TwoPi * (-3f * u + 2f * v + 0.17f);
                    float p3 = TwoPi * (4f * u - 5f * v + 0.41f);
                    float p4 = TwoPi * (7f * u + 6f * v + 0.73f);

                    float dhu =
                        0.28f * Mathf.Cos(p1) * 2f +
                        0.22f * Mathf.Cos(p2) * (-3f) +
                        0.13f * Mathf.Cos(p3) * 4f +
                        0.07f * Mathf.Cos(p4) * 7f;
                    float dhv =
                        0.28f * Mathf.Cos(p1) * 1f +
                        0.22f * Mathf.Cos(p2) * 2f +
                        0.13f * Mathf.Cos(p3) * (-5f) +
                        0.07f * Mathf.Cos(p4) * 6f;

                    // Convert height gradient to normalized tangent-space normal
                    float scale = 0.22f;
                    Vector3 n = new Vector3(-dhu * scale, -dhv * scale, 1f).normalized;
                    pixels[y * Size + x] = new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            proceduralWaterNormalMap = tex;
            return proceduralWaterNormalMap;
        }

        private static void ApplyEnhancedWaterToMaterial(Material mat, float fallbackSmoothness, int todIdx, bool isHorizonWater)
        {
            if (mat == null) return;

            if (!MM2GameSession.EnableEnhancedWater)
            {
                mat.DisableKeyword("_NORMALMAP");
                if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", null);
                if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
                if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", fallbackSmoothness);
                if (mat.HasProperty("_BaseMap")) mat.SetTextureOffset("_BaseMap", Vector2.zero);
                return;
            }

            Texture2D waveNormal = GetOrCreateWaterNormalMap();
            mat.EnableKeyword("_NORMALMAP");
            if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", waveNormal);
            if (mat.HasProperty("_BumpScale")) mat.SetFloat("_BumpScale", isHorizonWater ? 0.55f : 0.65f);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0.14f);
            if (mat.HasProperty("_Smoothness"))
            {
                float smooth = todIdx == 3 ? 0.86f : 0.90f;
                mat.SetFloat("_Smoothness", smooth);
            }
        }

        public static void RefreshEnhancedWaterMaterials()
        {
            int todIdx = CurrentTimeOfDayIndex;
            for (int i = waterMaterials.Count - 1; i >= 0; i--)
            {
                RegisteredMaterialEntry e = waterMaterials[i];
                if (e == null || e.Material == null)
                {
                    waterMaterials.RemoveAt(i);
                    continue;
                }
                ApplyEnhancedWaterToMaterial(e.Material, e.BaseSmoothness, todIdx, isHorizonWater: false);
            }

            if (cachedHorizonWaterMaterial != null)
            {
                float fallbackSmooth = todIdx == 3 ? 0.45f : (todIdx == 2 ? 0.40f : 0.25f);
                ApplyEnhancedWaterToMaterial(cachedHorizonWaterMaterial, fallbackSmooth, todIdx, isHorizonWater: true);
            }
        }

        private static void UpdateEnhancedWaterScroll(float now)
        {
            Vector2 scrollOffset = new Vector2((now * 0.032f) % 1f, (now * 0.021f) % 1f);
            for (int i = waterMaterials.Count - 1; i >= 0; i--)
            {
                RegisteredMaterialEntry e = waterMaterials[i];
                if (e == null || e.Material == null)
                {
                    waterMaterials.RemoveAt(i);
                    continue;
                }
                if (e.Material.HasProperty("_BaseMap"))
                {
                    e.Material.SetTextureOffset("_BaseMap", scrollOffset);
                }
            }

            if (cachedHorizonWaterMaterial != null && cachedHorizonWaterMaterial.HasProperty("_BaseMap"))
            {
                cachedHorizonWaterMaterial.SetTextureOffset("_BaseMap", scrollOffset);
            }
        }

        // =====================================================================
        // OPT-IN DYNAMIC VEHICLE LIGHTS (PLAYER + POOLED AI HEADLIGHTS)
        // =====================================================================
        private const int MaxPooledAiHeadlights = 6;
        private const float MaxPooledAiHeadlightRangeSq = 78f * 78f;

        private struct AiHeadlightCandidate
        {
            public Transform Vehicle;
            public float ScoreSq;
            public float HalfLength;
            public float Height;
        }

        private Light[] pooledAiHeadlights;
        private readonly AiHeadlightCandidate[] aiHeadlightCandidates = new AiHeadlightCandidate[MaxPooledAiHeadlights];
        private bool pooledAiHeadlightsActive;

        public static void ApplyDynamicVehicleLightsMode()
        {
            if (ArcadeVehicleController.ActivePlayerCar != null)
            {
                ArcadeVehicleController.ActivePlayerCar.RefreshDynamicLightsMode();
            }

            if (Instance != null && MM2GameSession.DynamicVehicleLightsMode < 2)
            {
                Instance.DisablePooledAiHeadlights();
            }
        }

        private void EnsurePooledAiHeadlights()
        {
            if (pooledAiHeadlights != null) return;

            pooledAiHeadlights = new Light[MaxPooledAiHeadlights];
            for (int i = 0; i < MaxPooledAiHeadlights; i++)
            {
                GameObject go = new GameObject($"MM2_PooledAiHeadlight_{i}");
                go.transform.SetParent(transform, false);
                Light spot = go.AddComponent<Light>();
                spot.type = LightType.Spot;
                spot.color = new Color(1.0f, 0.94f, 0.80f, 1f);
                spot.range = 34f;
                spot.spotAngle = 58f;
                spot.innerSpotAngle = 24f;
                spot.intensity = 13.5f;
                spot.shadows = LightShadows.None;
                spot.enabled = false;
                pooledAiHeadlights[i] = spot;
            }
        }

        private void DisablePooledAiHeadlights()
        {
            if (pooledAiHeadlights != null)
            {
                for (int i = 0; i < pooledAiHeadlights.Length; i++)
                {
                    if (pooledAiHeadlights[i] != null && pooledAiHeadlights[i].enabled)
                    {
                        pooledAiHeadlights[i].enabled = false;
                    }
                }
            }
            pooledAiHeadlightsActive = false;
        }

        private void ConsiderAiHeadlightCandidate(
            Transform vehicle,
            float halfLength,
            float height,
            Vector3 camPos,
            Vector3 camFwd,
            ref int count
        )
        {
            if (vehicle == null || !vehicle.gameObject.activeInHierarchy) return;
            Vector3 delta = vehicle.position - camPos;
            float distSq = delta.sqrMagnitude;
            if (distSq > MaxPooledAiHeadlightRangeSq) return;

            // Slightly prioritize vehicles in front of the camera so visible road pools get slots first
            float scoreSq = Vector3.Dot(delta, camFwd) < -6f ? distSq * 2.25f : distSq;

            if (count < MaxPooledAiHeadlights)
            {
                aiHeadlightCandidates[count++] = new AiHeadlightCandidate
                {
                    Vehicle = vehicle,
                    ScoreSq = scoreSq,
                    HalfLength = halfLength,
                    Height = height
                };
                return;
            }

            int worstIdx = 0;
            float worstScore = aiHeadlightCandidates[0].ScoreSq;
            for (int i = 1; i < MaxPooledAiHeadlights; i++)
            {
                if (aiHeadlightCandidates[i].ScoreSq > worstScore)
                {
                    worstScore = aiHeadlightCandidates[i].ScoreSq;
                    worstIdx = i;
                }
            }

            if (scoreSq < worstScore)
            {
                aiHeadlightCandidates[worstIdx] = new AiHeadlightCandidate
                {
                    Vehicle = vehicle,
                    ScoreSq = scoreSq,
                    HalfLength = halfLength,
                    Height = height
                };
            }
        }

        private void UpdatePooledAiHeadlights()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                if (pooledAiHeadlightsActive) DisablePooledAiHeadlights();
                return;
            }

            bool darkOrBadWeather = ShouldHeadlightsBeOn(CurrentTimeOfDayIndex, CurrentWeatherIndex);
            Vector3 camPos = cam.transform.position;
            Vector3 camFwd = cam.transform.forward;
            int count = 0;

            // 1. Police cruisers (always eligible in Pursuit, or in Night/Evening/Fog/Rain)
            MM2PoliceManager policeMgr = MM2PoliceManager.Instance;
            if (policeMgr != null)
            {
                IReadOnlyList<MM2PoliceAgent> cops = policeMgr.ActiveCops;
                for (int i = 0; i < cops.Count; i++)
                {
                    MM2PoliceAgent cop = cops[i];
                    if (cop == null) continue;
                    if (darkOrBadWeather || cop.State == MM2PoliceState.Pursuit)
                    {
                        ConsiderAiHeadlightCandidate(cop.transform, cop.HalfLength, 0.72f, camPos, camFwd, ref count);
                    }
                }
            }

            // 2. Race opponents (eligible in Night/Evening/Fog/Rain)
            if (darkOrBadWeather)
            {
                MM2OpponentManager oppMgr = MM2OpponentManager.Instance;
                if (oppMgr != null)
                {
                    IReadOnlyList<MM2OpponentAgent> opps = oppMgr.ActiveOpponents;
                    for (int i = 0; i < opps.Count; i++)
                    {
                        MM2OpponentAgent opp = opps[i];
                        if (opp == null) continue;
                        ConsiderAiHeadlightCandidate(opp.transform, opp.HalfLength, 0.70f, camPos, camFwd, ref count);
                    }
                }

                // 3. Ambient city traffic (eligible in Night/Evening/Fog/Rain)
                MM2TrafficManager trafficMgr = MM2TrafficManager.Instance;
                if (trafficMgr != null)
                {
                    IReadOnlyList<MM2AmbientVehicleAgent> agents = trafficMgr.ActiveAgents;
                    for (int i = 0; i < agents.Count; i++)
                    {
                        MM2AmbientVehicleAgent agent = agents[i];
                        if (agent == null) continue;
                        ConsiderAiHeadlightCandidate(agent.transform, agent.HalfLength, 0.72f, camPos, camFwd, ref count);
                    }
                }
            }

            if (count == 0)
            {
                if (pooledAiHeadlightsActive) DisablePooledAiHeadlights();
                return;
            }

            EnsurePooledAiHeadlights();
            pooledAiHeadlightsActive = true;

            Quaternion downwardPitch = Quaternion.Euler(9.5f, 0f, 0f);
            for (int i = 0; i < MaxPooledAiHeadlights; i++)
            {
                Light spot = pooledAiHeadlights[i];
                if (spot == null) continue;
                if (i < count && aiHeadlightCandidates[i].Vehicle != null)
                {
                    AiHeadlightCandidate c = aiHeadlightCandidates[i];
                    Transform vt = c.Vehicle;
                    spot.transform.position = vt.position + vt.forward * (c.HalfLength + 0.15f) + vt.up * c.Height;
                    spot.transform.rotation = vt.rotation * downwardPitch;
                    if (!spot.enabled) spot.enabled = true;
                }
                else if (spot.enabled)
                {
                    spot.enabled = false;
                }
            }
        }

        // =====================================================================
        // REAL-TIME TEXTURE SWAPPING (_ni FOR NIGHT, _fa FOR RAINY)
        // =====================================================================
        private static bool VariantTextureExists(string variantTexName)
        {
            if (string.IsNullOrEmpty(variantTexName)) return false;
            if (variantExistsCache.TryGetValue(variantTexName, out bool exists))
            {
                return exists;
            }
            string vPath = MM2ArchiveSystem.FindTextureVirtualPath(variantTexName);
            exists = !string.IsNullOrEmpty(vPath);
            variantExistsCache[variantTexName] = exists;
            return exists;
        }

        private static void EnsureSceneMaterialsRegistered()
        {
            // Clean up any destroyed material references first
            for (int i = registeredMaterials.Count - 1; i >= 0; i--)
            {
                if (registeredMaterials[i] == null || registeredMaterials[i].Material == null)
                {
                    registeredMaterials.RemoveAt(i);
                }
            }

            if (registeredMaterials.Count >= 10) return;

            // Recover city and banger materials from active scene Renderers (e.g. after Unity Domain Reload)
            Renderer[] renderers = FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            foreach (Renderer r in renderers)
            {
                if (r == null) continue;
                Material[] mats = r.sharedMaterials;
                if (mats == null) continue;

                for (int mIdx = 0; mIdx < mats.Length; mIdx++)
                {
                    Material mat = mats[mIdx];
                    if (mat == null) continue;

                    string matName = mat.name ?? string.Empty;
                    if (matName.StartsWith("Mat_City_", StringComparison.OrdinalIgnoreCase))
                    {
                        RegisterDynamicMaterial(mat, matName.Substring("Mat_City_".Length));
                    }
                    else if (matName.StartsWith("Mat_Banger_", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(matName, "Mat_Banger_Color", StringComparison.OrdinalIgnoreCase))
                    {
                        RegisterDynamicMaterial(mat, matName.Substring("Mat_Banger_".Length));
                    }
                    else if (mat.mainTexture != null && !string.IsNullOrEmpty(mat.mainTexture.name) &&
                             !matName.StartsWith("Mat_Runtime_", StringComparison.OrdinalIgnoreCase))
                    {
                        RegisterDynamicMaterial(mat, mat.mainTexture.name);
                    }
                }
            }
        }

        // =====================================================================
        // OPT-IN PROCEDURAL SURFACE NORMAL MAPS & RAINY WET-ROAD PUDDLES
        // =====================================================================
        private static float HashTile2D(int x, int y, int period, int seed)
        {
            int px = ((x % period) + period) % period;
            int py = ((y % period) + period) % period;
            uint h = (uint)(px * 374761393 + py * 668265263 + seed * 1442695041);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= (h >> 16);
            return (h & 0x00FFFFFFu) / 16777215f;
        }

        private static float TileValueNoise(float u, float v, int period, int seed)
        {
            float fx = u * period;
            float fy = v * period;
            int ix = Mathf.FloorToInt(fx);
            int iy = Mathf.FloorToInt(fy);
            float tx = fx - ix;
            float ty = fy - iy;
            tx = tx * tx * (3f - 2f * tx);
            ty = ty * ty * (3f - 2f * ty);

            float a = HashTile2D(ix, iy, period, seed);
            float b = HashTile2D(ix + 1, iy, period, seed);
            float c = HashTile2D(ix, iy + 1, period, seed);
            float d = HashTile2D(ix + 1, iy + 1, period, seed);
            return Mathf.Lerp(Mathf.Lerp(a, b, tx), Mathf.Lerp(c, d, tx), ty);
        }

        private static Texture2D BuildNormalMapFromHeightField(string name, int size, float[] heights, float strength)
        {
            Texture2D tex = new Texture2D(size, size, TextureFormat.RGBA32, mipChain: true, linear: true)
            {
                name = name,
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = GetConfiguredAnisoLevel()
            };

            Color[] pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                int ym = (y - 1 + size) % size;
                int yp = (y + 1) % size;
                for (int x = 0; x < size; x++)
                {
                    int xm = (x - 1 + size) % size;
                    int xp = (x + 1) % size;
                    float dx = (heights[y * size + xp] - heights[y * size + xm]) * strength;
                    float dy = (heights[yp * size + x] - heights[ym * size + x]) * strength;
                    Vector3 n = new Vector3(-dx, -dy, 1f).normalized;
                    pixels[y * size + x] = new Color(n.x * 0.5f + 0.5f, n.y * 0.5f + 0.5f, n.z * 0.5f + 0.5f, 1f);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            return tex;
        }

        private static Texture2D GetOrCreateAsphaltNormalMap()
        {
            if (proceduralAsphaltNormalMap != null) return proceduralAsphaltNormalMap;

            const int Size = 128;
            float[] heights = new float[Size * Size];
            for (int y = 0; y < Size; y++)
            {
                float v = y / (float)Size;
                for (int x = 0; x < Size; x++)
                {
                    float u = x / (float)Size;
                    float macro = TileValueNoise(u, v, 8, 11) * 0.35f;
                    float mid = TileValueNoise(u, v, 24, 29) * 0.35f;
                    float grain = HashTile2D(x, y, Size, 73) * 0.30f;
                    heights[y * Size + x] = macro + mid + grain;
                }
            }

            proceduralAsphaltNormalMap = BuildNormalMapFromHeightField("MM2_ProceduralAsphaltNormal", Size, heights, 1.8f);
            return proceduralAsphaltNormalMap;
        }

        private static Texture2D GetOrCreateFacadeNormalMap()
        {
            if (proceduralFacadeNormalMap != null) return proceduralFacadeNormalMap;

            const int Size = 128;
            float[] heights = new float[Size * Size];
            for (int y = 0; y < Size; y++)
            {
                float v = y / (float)Size;
                int courseRow = (y / 8) % 16;
                bool horizMortar = (y % 8) == 0;
                int brickOffset = (courseRow & 1) == 0 ? 0 : 8;
                for (int x = 0; x < Size; x++)
                {
                    float u = x / (float)Size;
                    bool vertMortar = ((x + brickOffset) % 16) == 0;
                    float mortar = (horizMortar || vertMortar) ? -0.22f : 0.08f;
                    float stoneRelief = TileValueNoise(u, v, 16, 107) * 0.45f;
                    float finePlaster = TileValueNoise(u, v, 32, 191) * 0.25f;
                    heights[y * Size + x] = mortar + stoneRelief + finePlaster;
                }
            }

            proceduralFacadeNormalMap = BuildNormalMapFromHeightField("MM2_ProceduralFacadeNormal", Size, heights, 1.35f);
            return proceduralFacadeNormalMap;
        }

        private static Texture2D GetOrCreateRainPuddleMap()
        {
            if (proceduralRainPuddleMap != null) return proceduralRainPuddleMap;

            const int Size = 128;
            Texture2D tex = new Texture2D(Size, Size, TextureFormat.RGBA32, mipChain: true, linear: true)
            {
                name = "MM2_ProceduralRainPuddleMap",
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = GetConfiguredAnisoLevel()
            };

            Color[] pixels = new Color[Size * Size];
            for (int y = 0; y < Size; y++)
            {
                float v = y / (float)Size;
                for (int x = 0; x < Size; x++)
                {
                    float u = x / (float)Size;
                    // Seamless multi-octave puddle mask: broad organic puddles + crisp edges
                    float n1 = TileValueNoise(u, v, 3, 307);
                    float n2 = TileValueNoise(u, v, 6, 409);
                    float n3 = TileValueNoise(u, v, 12, 521);
                    float mask = n1 * 0.56f + n2 * 0.30f + n3 * 0.14f;
                    float puddle01 = Mathf.SmoothStep(0.45f, 0.59f, mask);

                    // R = metallic (0.0 damp tarmac -> 0.14 wet puddle specular boost)
                    // A = smoothness (0.18 dark damp tarmac -> 0.90 glossy sky-reflecting puddle)
                    float metallic = Mathf.Lerp(0.0f, 0.14f, puddle01);
                    float smoothness = Mathf.Lerp(0.18f, 0.90f, puddle01);
                    pixels[y * Size + x] = new Color(metallic, metallic, metallic, smoothness);
                }
            }

            tex.SetPixels(pixels);
            tex.Apply(updateMipmaps: true, makeNoLongerReadable: true);
            proceduralRainPuddleMap = tex;
            return proceduralRainPuddleMap;
        }

        private static void ApplySurfaceDetailToEntry(RegisteredMaterialEntry entry, bool isRainy, bool isFoggy)
        {
            if (entry == null || entry.Material == null || entry.IsWater) return;

            Material mat = entry.Material;
            int mode = Mathf.Clamp(MM2GameSession.SurfaceDetailMode, 0, 2);

            if (entry.IsRoadOrSidewalk)
            {
                if (mode >= 1)
                {
                    Texture2D asphaltNormal = GetOrCreateAsphaltNormalMap();
                    mat.EnableKeyword("_NORMALMAP");
                    if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", asphaltNormal);
                    if (mat.HasProperty("_BumpScale")) mat.SetFloat("_BumpScale", isRainy ? 0.24f : 0.36f);
                }
                else
                {
                    mat.DisableKeyword("_NORMALMAP");
                    if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", null);
                }

                if (mode >= 2 && isRainy && mat.HasProperty("_MetallicGlossMap"))
                {
                    Texture2D puddleMap = GetOrCreateRainPuddleMap();
                    mat.DisableKeyword("_SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A");
                    mat.EnableKeyword("_METALLICSPECGLOSSMAP");
                    mat.SetTexture("_MetallicGlossMap", puddleMap);
                    if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 1.0f);
                    if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 1.0f);
                }
                else
                {
                    mat.DisableKeyword("_METALLICSPECGLOSSMAP");
                    if (mat.HasProperty("_MetallicGlossMap")) mat.SetTexture("_MetallicGlossMap", null);
                    if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
                    if (mat.HasProperty("_Smoothness"))
                    {
                        float wetSmooth = isRainy ? 0.22f : (isFoggy ? 0.14f : entry.BaseSmoothness);
                        mat.SetFloat("_Smoothness", wetSmooth);
                    }
                }
            }
            else if (entry.IsFacadeEligible)
            {
                if (mode >= 1)
                {
                    Texture2D facadeNormal = GetOrCreateFacadeNormalMap();
                    mat.EnableKeyword("_NORMALMAP");
                    if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", facadeNormal);
                    if (mat.HasProperty("_BumpScale")) mat.SetFloat("_BumpScale", 0.30f);
                }
                else
                {
                    mat.DisableKeyword("_NORMALMAP");
                    if (mat.HasProperty("_BumpMap")) mat.SetTexture("_BumpMap", null);
                }
            }
        }

        public static void RefreshSurfaceDetailMaterials()
        {
            EnsureSceneMaterialsRegistered();
            bool isRainy = (CurrentWeatherIndex == 3);
            bool isFoggy = (CurrentWeatherIndex == 2);

            RenderSettings.reflectionIntensity = isRainy
                ? (MM2GameSession.SurfaceDetailMode >= 2 ? 0.50f : 0.20f)
                : (isFoggy ? 0.35f : 0.72f);

            for (int i = registeredMaterials.Count - 1; i >= 0; i--)
            {
                RegisteredMaterialEntry entry = registeredMaterials[i];
                if (entry == null || entry.Material == null)
                {
                    registeredMaterials.RemoveAt(i);
                    continue;
                }
                if (!entry.IsWater)
                {
                    ApplySurfaceDetailToEntry(entry, isRainy, isFoggy);
                }
            }
        }

        private static void ApplyDynamicMaterialVariants(int todIdx, int weathIdx)
        {
            EnsureSceneMaterialsRegistered();

            bool isNight = (todIdx == 3);
            bool isEvening = (todIdx == 2);
            bool isRainy = (weathIdx == 3);
            bool isFoggy = (weathIdx == 2);

            // Dial back default skybox environment reflection in Rainy/Foggy weather so classic wet roads
            // stay dark damp tarmac; when Rain Puddles are enabled, allow sky reflections on 0.90-smoothness puddles.
            RenderSettings.reflectionIntensity = isRainy
                ? (MM2GameSession.SurfaceDetailMode >= 2 ? 0.50f : 0.20f)
                : (isFoggy ? 0.35f : 0.72f);

            for (int i = registeredMaterials.Count - 1; i >= 0; i--)
            {
                RegisteredMaterialEntry entry = registeredMaterials[i];
                if (entry == null || entry.Material == null)
                {
                    registeredMaterials.RemoveAt(i);
                    continue;
                }

                Material mat = entry.Material;
                string baseTex = entry.BaseTextureName;
                string targetTex = baseTex;
                bool usingNightTex = false;

                Texture2D appliedTex = null;
                if (entry.HasAnimatedSequence)
                {
                    bool wantsNightAnim = (isNight || (isEvening && entry.IsGlowOrLamp)) &&
                        (VariantTextureExists($"{baseTex}-0002_ni") || VariantTextureExists($"{baseTex}-0001_ni"));
                    Texture2D[] frames = LoadAnimatedSequence(baseTex, wantsNightAnim);
                    if (frames == null || frames.Length < 2)
                    {
                        wantsNightAnim = false;
                        frames = LoadAnimatedSequence(baseTex, false);
                    }

                    entry.ActiveFrames = frames;
                    entry.ActiveUsingNightFrames = wantsNightAnim;
                    entry.LastFrameIndex = -1;
                    usingNightTex = wantsNightAnim;

                    if (frames != null && frames.Length > 0)
                    {
                        appliedTex = frames[0];
                        entry.LastFrameIndex = 0;
                    }
                }

                if (appliedTex == null)
                {
                    // 1. Check Weather == 3 (Rainy) -> try <base>_fa (wet road/sidewalk textures)
                    // 2. Check TimeOfDay > 2 (Night) -> try <base>_ni (lit building windows/signs/streetlamps)
                    if (isRainy && VariantTextureExists($"{baseTex}_fa"))
                    {
                        targetTex = $"{baseTex}_fa";
                    }
                    else if (isNight && VariantTextureExists($"{baseTex}_ni"))
                    {
                        targetTex = $"{baseTex}_ni";
                        usingNightTex = true;
                    }
                    else if (isEvening && entry.IsGlowOrLamp && VariantTextureExists($"{baseTex}_ni"))
                    {
                        targetTex = $"{baseTex}_ni";
                        usingNightTex = true;
                    }

                    var texInfo = MM2RuntimeDecoders.LoadTexture(targetTex);
                    appliedTex = texInfo.Texture;
                }

                if (appliedTex != null)
                {
                    mat.mainTexture = appliedTex;
                    if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", appliedTex);
                }

                // Procedural water wave normals OR surface detail normals / rainy wet-road puddles
                if (entry.IsWater)
                {
                    ApplyEnhancedWaterToMaterial(mat, entry.BaseSmoothness, todIdx, isHorizonWater: false);
                }
                else
                {
                    ApplySurfaceDetailToEntry(entry, isRainy, isFoggy);
                }

                // Nighttime emission on _ni building windows, signs, and streetlamp bulbs
                if (entry.IsGlowOrLamp)
                {
                    mat.EnableKeyword("_EMISSION");
                    if (appliedTex != null && mat.HasProperty("_EmissionMap"))
                    {
                        mat.SetTexture("_EmissionMap", appliedTex);
                    }
                    float glowIntensity = (isNight || isEvening) ? 1.55f : 0.85f;
                    if (mat.HasProperty("_EmissionColor"))
                    {
                        mat.SetColor("_EmissionColor", new Color(glowIntensity, glowIntensity * 0.96f, glowIntensity * 0.88f, 1f));
                    }
                }
                else if (usingNightTex)
                {
                    mat.EnableKeyword("_EMISSION");
                    mat.globalIlluminationFlags = MaterialGlobalIlluminationFlags.None;
                    if (appliedTex != null && mat.HasProperty("_EmissionMap"))
                    {
                        mat.SetTexture("_EmissionMap", appliedTex);
                    }
                    if (mat.HasProperty("_EmissionColor"))
                    {
                        // Animated night billboards (e.g. Piccadilly Circus neon signs) use clean bright
                        // white emission so vivid neon reds/greens/blues glow authentically instead of
                        // being dulled by the warm window tint. When HDR/Bloom is enabled, boost slightly
                        // above threshold (1.05) for selective night bloom.
                        bool hdrOn = MM2GameSession.HdrBloomMode > 0;
                        Color nightEmission = (entry.HasAnimatedSequence && entry.ActiveUsingNightFrames)
                            ? (hdrOn ? new Color(1.65f, 1.65f, 1.65f, 1f) : new Color(1.35f, 1.35f, 1.35f, 1f))
                            : (hdrOn ? new Color(1.18f, 1.08f, 0.90f, 1f) : new Color(0.82f, 0.76f, 0.64f, 1f));
                        mat.SetColor("_EmissionColor", nightEmission);
                    }
                }
                else
                {
                    if (mat.HasProperty("_EmissionColor"))
                    {
                        mat.SetColor("_EmissionColor", Color.black);
                    }
                    mat.DisableKeyword("_EMISSION");
                }
            }
        }

        // =====================================================================
        // ANIMATED CITY TEXTURES (.movie SEQUENCES: WATER, NEON SIGNS, BILLBOARDS)
        // =====================================================================
        private static float ResolveMovieFps(string stem)
        {
            if (string.IsNullOrEmpty(stem)) return 12f;
            if (movieFpsCache.TryGetValue(stem, out float cached)) return cached;

            float fps = 12f;
            string movieText = MM2ArchiveSystem.ReadFileText($"tune/{stem}.movie");
            if (!string.IsNullOrEmpty(movieText))
            {
                string[] lines = movieText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 0; i < lines.Length; i++)
                {
                    string line = lines[i].Trim();
                    if (line.StartsWith("rate", StringComparison.OrdinalIgnoreCase))
                    {
                        string[] parts = line.Split(new[] { ' ', '\t', ':' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 2)
                        {
                            float parsed = ParseFloat(parts[1], 12f);
                            if (parsed > 0.25f) fps = Mathf.Clamp(parsed, 1f, 60f);
                        }
                        break;
                    }
                }
            }

            movieFpsCache[stem] = fps;
            return fps;
        }

        private static Texture2D[] LoadAnimatedSequence(string stem, bool nightVariant)
        {
            if (string.IsNullOrEmpty(stem)) return null;
            string cacheKey = nightVariant ? $"{stem}_ni" : stem;
            if (animatedFramesCache.TryGetValue(cacheKey, out Texture2D[] cached))
            {
                return cached;
            }

            var frames = new List<Texture2D>(32);
            string suffix = nightVariant ? "_ni" : string.Empty;
            for (int idx = 1; idx <= 128; idx++)
            {
                string frameName = $"{stem}-{idx:D4}{suffix}";
                if (!VariantTextureExists(frameName))
                {
                    if (idx == 1 && !nightVariant && VariantTextureExists(stem))
                    {
                        var baseTex = MM2RuntimeDecoders.LoadTexture(stem);
                        if (baseTex.Texture != null)
                        {
                            frames.Add(baseTex.Texture);
                            continue;
                        }
                    }
                    break;
                }

                var texInfo = MM2RuntimeDecoders.LoadTexture(frameName);
                if (texInfo.Texture == null) break;
                frames.Add(texInfo.Texture);
            }

            Texture2D[] result = frames.Count >= 2 ? frames.ToArray() : null;
            animatedFramesCache[cacheKey] = result;
            return result;
        }

        private static void UpdateAnimatedTextures(float now)
        {
            if (animatedMaterials.Count == 0) return;

            for (int i = animatedMaterials.Count - 1; i >= 0; i--)
            {
                RegisteredMaterialEntry entry = animatedMaterials[i];
                if (entry == null || entry.Material == null)
                {
                    animatedMaterials.RemoveAt(i);
                    continue;
                }

                Texture2D[] frames = entry.ActiveFrames;
                if (frames == null)
                {
                    bool wantsNightAnim = (CurrentTimeOfDayIndex == 3 || (CurrentTimeOfDayIndex == 2 && entry.IsGlowOrLamp)) &&
                        (VariantTextureExists($"{entry.BaseTextureName}-0002_ni") || VariantTextureExists($"{entry.BaseTextureName}-0001_ni"));
                    frames = LoadAnimatedSequence(entry.BaseTextureName, wantsNightAnim);
                    if (frames == null || frames.Length < 2)
                    {
                        wantsNightAnim = false;
                        frames = LoadAnimatedSequence(entry.BaseTextureName, false);
                    }
                    entry.ActiveFrames = (frames != null && frames.Length >= 2) ? frames : Array.Empty<Texture2D>();
                    entry.ActiveUsingNightFrames = wantsNightAnim;
                    if (entry.ActiveFrames.Length < 2)
                    {
                        // Night-only sequences (e.g. Piccadilly Circus *_ni frames) have < 2 daytime frames;
                        // cache an empty sentinel so we don't re-probe every frame (ApplyEnvironment resets ActiveFrames on TOD change).
                        continue;
                    }
                }
                if (frames.Length < 2) continue;

                float fps = entry.AnimFps > 0.5f ? entry.AnimFps : 12f;
                int frameIdx = Mathf.FloorToInt(now * fps) % frames.Length;
                if (frameIdx == entry.LastFrameIndex) continue;

                Texture2D tex = frames[frameIdx];
                if (tex == null) continue;

                entry.LastFrameIndex = frameIdx;
                Material mat = entry.Material;
                if (mat.HasProperty("_BaseMap")) mat.SetTexture("_BaseMap", tex);
                else mat.mainTexture = tex;
                if ((entry.ActiveUsingNightFrames || entry.IsGlowOrLamp) && mat.HasProperty("_EmissionMap"))
                {
                    mat.SetTexture("_EmissionMap", tex);
                }
            }
        }

        // =====================================================================
        // RAIN PARTICLE SYSTEM & WEATHER AUDIO
        // =====================================================================
        private void EnsureAudioSources()
        {
            if (rainExtSource == null)
            {
                rainExtSource = gameObject.AddComponent<AudioSource>();
                rainExtSource.loop = true;
                rainExtSource.playOnAwake = false;
                rainExtSource.spatialBlend = 0f;
            }
            if (rainIntSource == null)
            {
                rainIntSource = gameObject.AddComponent<AudioSource>();
                rainIntSource.loop = true;
                rainIntSource.playOnAwake = false;
                rainIntSource.spatialBlend = 0f;
            }
            if (windSource == null)
            {
                windSource = gameObject.AddComponent<AudioSource>();
                windSource.loop = true;
                windSource.playOnAwake = false;
                windSource.spatialBlend = 0f;
            }
            if (sfxOneShotSource == null)
            {
                sfxOneShotSource = gameObject.AddComponent<AudioSource>();
                sfxOneShotSource.loop = false;
                sfxOneShotSource.playOnAwake = false;
                sfxOneShotSource.spatialBlend = 0f;
            }
        }

        private void ConfigureWeatherParticlesAndAudio(int todIdx, int weathIdx)
        {
            EnsureAudioSources();

            if (clipRainExterior == null) clipRainExterior = MM2RuntimeDecoders.LoadAudioClip("rainexterior.22k");
            if (clipRainInterior == null) clipRainInterior = MM2RuntimeDecoders.LoadAudioClip("raininterior.22k");
            if (clipThunder == null) clipThunder = MM2RuntimeDecoders.LoadAudioClip("thunder.22k");
            if (clipFoghorn == null) clipFoghorn = MM2RuntimeDecoders.LoadAudioClip("foghorn.22k");
            if (clipWind == null) clipWind = MM2RuntimeDecoders.LoadAudioClip("wind.22k");

            bool isRainy = (weathIdx == 3);
            bool isFoggy = (weathIdx == 2);

            // Rain Particle System
            EnsureRainParticleSystem();
            if (rainParticles != null)
            {
                if (isRainy)
                {
                    if (!rainParticles.isPlaying) rainParticles.Play();
                }
                else
                {
                    if (rainParticles.isPlaying)
                    {
                        rainParticles.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    }
                }
            }

            // Rain Loops (Rainexterior = 0.82, Raininterior = 0.85)
            if (isRainy)
            {
                if (clipRainExterior != null && rainExtSource.clip != clipRainExterior)
                {
                    rainExtSource.clip = clipRainExterior;
                }
                if (clipRainInterior != null && rainIntSource.clip != clipRainInterior)
                {
                    rainIntSource.clip = clipRainInterior;
                }
                if (rainExtSource.clip != null && !rainExtSource.isPlaying) rainExtSource.Play();
                if (rainIntSource.clip != null && !rainIntSource.isPlaying) rainIntSource.Play();
                nextAmbientEventTime = Time.time + UnityEngine.Random.Range(10f, 22f);
            }
            else
            {
                if (rainExtSource != null && rainExtSource.isPlaying) rainExtSource.Stop();
                if (rainIntSource != null && rainIntSource.isPlaying) rainIntSource.Stop();
            }

            // Foggy Wind & Foghorn
            if (isFoggy)
            {
                if (clipWind != null)
                {
                    windSource.clip = clipWind;
                    windSource.volume = 0.28f;
                    if (!windSource.isPlaying) windSource.Play();
                }
                nextAmbientEventTime = Time.time + UnityEngine.Random.Range(6f, 16f);
            }
            else
            {
                if (windSource != null && windSource.isPlaying) windSource.Stop();
            }
        }

        private void EnsureRainParticleSystem()
        {
            if (rainParticles != null) return;

            rainRootGo = new GameObject("MM2_RainParticleSystem");
            rainRootGo.transform.SetParent(transform, false);

            rainParticles = rainRootGo.AddComponent<ParticleSystem>();
            var main = rainParticles.main;
            main.loop = true;
            main.playOnAwake = false;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles = 2500;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.85f, 1.25f);
            main.startSpeed = 0f;
            main.startSize = new ParticleSystem.MinMaxCurve(0.06f, 0.11f);
            main.startColor = new Color(0.82f, 0.86f, 0.94f, 0.52f);
            main.gravityModifier = 0f;

            var emission = rainParticles.emission;
            emission.enabled = true;
            // Scale SpewRate from rain.asBirthRule (200) to full 3D camera frustum coverage
            emission.rateOverTime = Mathf.Max(900f, rainSpec.SpewRate * 4.5f);

            var shape = rainParticles.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Box;
            shape.scale = new Vector3(
                Mathf.Max(45f, rainSpec.PositionVar.x * 2f),
                2f,
                Mathf.Max(45f, rainSpec.PositionVar.z * 2f)
            );

            var velOverLife = rainParticles.velocityOverLifetime;
            velOverLife.enabled = true;
            velOverLife.space = ParticleSystemSimulationSpace.World;
            velOverLife.x = new ParticleSystem.MinMaxCurve(rainSpec.Velocity.x - 0.8f, rainSpec.Velocity.x + 0.8f);
            velOverLife.y = new ParticleSystem.MinMaxCurve(rainSpec.Velocity.y - 4f, rainSpec.Velocity.y + 4f);
            velOverLife.z = new ParticleSystem.MinMaxCurve(rainSpec.Velocity.z - 0.8f, rainSpec.Velocity.z + 0.8f);

            rainRenderer = rainRootGo.GetComponent<ParticleSystemRenderer>();
            rainRenderer.renderMode = ParticleSystemRenderMode.Stretch;
            rainRenderer.velocityScale = 0.065f;
            rainRenderer.lengthScale = 3.2f;
            rainRenderer.shadowCastingMode = ShadowCastingMode.Off;
            rainRenderer.receiveShadows = false;

            Shader pShader = Shader.Find("Universal Render Pipeline/Particles/Unlit");
            if (pShader == null) pShader = Shader.Find("Particles/Standard Unlit");
            if (pShader == null) pShader = Shader.Find("Sprites/Default");

            rainMaterial = new Material(pShader) { name = "Mat_MM2_RainStreak" };
            Texture2D streakTex = CreateRainStreakTexture();
            rainMaterial.mainTexture = streakTex;
            if (rainMaterial.HasProperty("_BaseMap")) rainMaterial.SetTexture("_BaseMap", streakTex);
            if (rainMaterial.HasProperty("_BaseColor")) rainMaterial.SetColor("_BaseColor", new Color(0.85f, 0.90f, 0.98f, 0.55f));
            if (rainMaterial.HasProperty("_Surface")) rainMaterial.SetFloat("_Surface", 1f);
            rainMaterial.renderQueue = (int)RenderQueue.Transparent;
            rainRenderer.sharedMaterial = rainMaterial;
        }

        private static Texture2D CreateRainStreakTexture()
        {
            const int W = 16;
            const int H = 64;
            Texture2D tex = new Texture2D(W, H, TextureFormat.RGBA32, false)
            {
                name = "Tex_RainStreak",
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear
            };

            Color32[] pixels = new Color32[W * H];
            for (int y = 0; y < H; y++)
            {
                float v = (y + 0.5f) / H;
                float vertFade = Mathf.Sin(v * Mathf.PI);
                for (int x = 0; x < W; x++)
                {
                    float u = Mathf.Abs((x + 0.5f) / W - 0.5f) * 2f;
                    float horizFade = Mathf.Clamp01(1f - u * u);
                    byte a = (byte)Mathf.Clamp(Mathf.RoundToInt(vertFade * horizFade * 210f), 0, 255);
                    pixels[y * W + x] = new Color32(225, 238, 255, a);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply(false, false);
            return tex;
        }

        private void UpdateSubterraneanProbe(float dt)
        {
            if (Time.time >= nextSubterraneanProbeTime)
            {
                nextSubterraneanProbeTime = Time.time + 0.15f;

                bool inMenu = MM2MenuController.IsMenuOpen;
                if (inMenu)
                {
                    IsPlayerUnderground = false;
                }
                else
                {
                    if (cachedPlayerCar == null)
                    {
                        cachedPlayerCar = ArcadeVehicleController.ActivePlayerCar;
                    }

                    Transform probeTf = cachedPlayerCar != null ? cachedPlayerCar.transform : (Camera.main != null ? Camera.main.transform : null);
                    if (probeTf == null)
                    {
                        IsPlayerUnderground = false;
                    }
                    else
                    {
                        Vector3 basePos = probeTf.position + Vector3.up * 0.9f;
                        Vector3 flatFwd = probeTf.forward;
                        flatFwd.y = 0f;
                        if (flatFwd.sqrMagnitude > 0.001f) flatFwd.Normalize();
                        else flatFwd = Vector3.forward;

                        int ceilingHitCount = 0;
                        if (HasStaticCeilingAbove(basePos)) ceilingHitCount++;
                        if (HasStaticCeilingAbove(basePos + flatFwd * 2.4f)) ceilingHitCount++;
                        if (HasStaticCeilingAbove(basePos - flatFwd * 2.4f)) ceilingHitCount++;

                        // Require >= 2 of 3 upward probes to strike a static roof so thin poles/signs
                        // never falsely trigger tunnel acoustics.
                        IsPlayerUnderground = ceilingHitCount >= 2;
                    }
                }
            }

            float targetFactor = IsPlayerUnderground ? 1f : 0f;
            SubterraneanFactor01 = Mathf.MoveTowards(SubterraneanFactor01, targetFactor, dt * 3.8f);
        }

        private bool HasStaticCeilingAbove(Vector3 origin)
        {
            int count = Physics.RaycastNonAlloc(
                origin,
                Vector3.up,
                ceilingProbeHits,
                16.0f,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore
            );

            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = ceilingProbeHits[i];
                if (hit.collider == null) continue;
                if (hit.distance < 0.6f) continue;
                if (hit.rigidbody != null) continue;
                if (hit.normal.y > -0.35f) continue;
                if (hit.collider.GetComponentInParent<ArcadeVehicleController>() != null) continue;
                return true;
            }
            return false;
        }

        private void UpdateWeatherEffectsAndAudio(float dt)
        {
            bool inMenu = MM2MenuController.IsMenuOpen;
            Camera cam = Camera.main;
            float outdoorGain = 1f - SubterraneanFactor01 * 0.88f;

            if (CurrentWeatherIndex == 3) // Rainy
            {
                if (cam != null && rainRootGo != null)
                {
                    Vector3 fwd = cam.transform.forward;
                    fwd.y = 0f;
                    rainRootGo.transform.position = cam.transform.position + Vector3.up * 16f + fwd * 10f;
                }

                if (rainParticles != null)
                {
                    var emission = rainParticles.emission;
                    emission.enabled = !inMenu && SubterraneanFactor01 < 0.45f;
                }

                bool isInteriorView = false;
                if (cam != null)
                {
                    var chase = cam.GetComponent<ArcadeChaseCamera>();
                    if (chase != null &&
                        (chase.currentMode == ArcadeChaseCamera.CameraMode.Bumper ||
                         chase.currentMode == ArcadeChaseCamera.CameraMode.PovDash))
                    {
                        isInteriorView = true;
                    }
                }

                if (rainExtSource != null)
                {
                    rainExtSource.volume = inMenu ? 0f : (isInteriorView ? 0.15f : 0.72f) * outdoorGain;
                }
                if (rainIntSource != null)
                {
                    rainIntSource.volume = inMenu ? 0f : (isInteriorView ? 0.78f : 0.0f) * outdoorGain;
                }

                // Periodic thunder & subtle lightning flash in Rainy weather
                if (!inMenu && Time.time >= nextAmbientEventTime)
                {
                    nextAmbientEventTime = Time.time + UnityEngine.Random.Range(18f, 35f);
                    if (clipThunder != null && sfxOneShotSource != null)
                    {
                        sfxOneShotSource.PlayOneShot(clipThunder, 0.75f * outdoorGain);
                        lightningFlashIntensity = 0.85f * outdoorGain;
                    }
                }

                if (lightningFlashIntensity > 0.001f && keyLight != null)
                {
                    lightningFlashIntensity = Mathf.MoveTowards(lightningFlashIntensity, 0f, dt * 3.5f);
                    float baseInt = CurrentTimeOfDayIndex == 3 ? 0.15f : 0.50f;
                    keyLight.intensity = baseInt + lightningFlashIntensity * 1.4f;
                }
            }
            else if (CurrentWeatherIndex == 2) // Foggy
            {
                if (windSource != null)
                {
                    windSource.volume = inMenu ? 0f : 0.25f * outdoorGain;
                }
                if (!inMenu && Time.time >= nextAmbientEventTime)
                {
                    nextAmbientEventTime = Time.time + UnityEngine.Random.Range(20f, 38f);
                    if (clipFoghorn != null && sfxOneShotSource != null)
                    {
                        sfxOneShotSource.PlayOneShot(clipFoghorn, 0.45f * outdoorGain);
                    }
                }
            }
        }

        private void PlayUiConditionSound(int todIdx, int weathIdx)
        {
            EnsureAudioSources();
            if (sfxOneShotSource == null) return;

            string clipName = null;
            if (todIdx >= 0)
            {
                clipName = todIdx == 0 ? "UImorning.22k"
                    : (todIdx == 1 ? "UInoon.22k"
                    : (todIdx == 2 ? "UImorning.22k" : "UInight.22k"));
            }
            else if (weathIdx >= 0)
            {
                clipName = weathIdx == 3 ? "UIrain.22k" : "UIcloudy.22k";
            }

            if (!string.IsNullOrEmpty(clipName))
            {
                AudioClip clip = MM2RuntimeDecoders.LoadAudioClip(clipName);
                if (clip != null)
                {
                    sfxOneShotSource.PlayOneShot(clip, 0.75f);
                }
            }
        }

        // =====================================================================
        // VEHICLE HEADLIGHTS & TIRE FRICTION REFRESH
        // =====================================================================
        private static void RefreshAllVehiclesInScene(int todIdx, int weathIdx)
        {
            bool autoHeadlights = ShouldHeadlightsBeOn(todIdx, weathIdx);

            // 1. Playable vehicle(s)
            foreach (var car in FindObjectsByType<ArcadeVehicleController>(FindObjectsSortMode.None))
            {
                if (car != null)
                {
                    car.SetHeadlights(autoHeadlights);
                    car.RefreshWeatherTireGrip();
                }
            }

            // 2. AI Opponent & Traffic vehicles (toggle HLI_H / TLI_H child meshes if present)
            if (MM2RaceManager.Instance != null)
            {
                MM2RaceManager.Instance.RefreshAiVehicleLights(autoHeadlights);
            }
        }

        private static string CleanTexName(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            string s = name.Trim().ToLowerInvariant();
            int dash = s.IndexOf('-');
            return dash >= 0 ? s.Substring(0, dash) : s;
        }

        private static float ParseFloat(string s, float fallback)
        {
            return float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) &&
                   !float.IsNaN(v)
                ? v
                : fallback;
        }

        // =====================================================================
        // CRUISE MODE ON-SCREEN TOAST BANNER
        // =====================================================================
        private void OnGUI()
        {
            if (toastTimer <= 0f || string.IsNullOrEmpty(toastMessage)) return;
            if (MM2MenuController.IsMenuOpen) return;

            if (toastBoxStyle == null)
            {
                Texture2D bgTex = new Texture2D(1, 1);
                bgTex.SetPixel(0, 0, new Color(0.04f, 0.08f, 0.18f, 0.86f));
                bgTex.Apply();

                toastBoxStyle = new GUIStyle(GUI.skin.box)
                {
                    normal = { background = bgTex }
                };

                toastTitleStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontStyle = FontStyle.Bold,
                    fontSize = 20,
                    normal = { textColor = new Color(1f, 0.92f, 0.15f, 1f) }
                };

                toastSubStyle = new GUIStyle(GUI.skin.label)
                {
                    alignment = TextAnchor.MiddleCenter,
                    fontStyle = FontStyle.Bold,
                    fontSize = 13,
                    normal = { textColor = new Color(0.82f, 0.90f, 1f, 0.92f) }
                };
            }

            float alpha = Mathf.Clamp01(toastTimer / 0.5f);
            Color prevColor = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, alpha);

            float boxW = 480f;
            float boxH = 58f;
            float boxX = (Screen.width - boxW) * 0.5f;
            float boxY = 22f;

            GUI.Box(new Rect(boxX, boxY, boxW, boxH), GUIContent.none, toastBoxStyle);
            GUI.Label(new Rect(boxX, boxY + 6f, boxW, 28f), toastMessage, toastTitleStyle);
            GUI.Label(new Rect(boxX, boxY + 32f, boxW, 20f), "Cruise Controls:  [  Next Time of Day    |    ]  Next Weather", toastSubStyle);

            GUI.color = prevColor;
        }
    }
}
