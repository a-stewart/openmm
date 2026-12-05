using System;
using System.Globalization;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif
using MM2.Archive;
using MM2.CameraSystem;

namespace MM2.Vehicle
{
    /// <summary>
    /// 3D in-car cockpit dashboard rig (`*_dash.pkg`, `*_dash.asNode`, `*.camPovCS`)
    /// and HUD rear-view mirror (`*.mmMirror`) for the player vehicle.
    /// Gracefully falls back to a clean hood/cockpit POV camera + mirror when a vehicle
    /// does not ship a 3D `_dash.pkg` (such as MM1 vehicles or minimalist mods).
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class MM2VehicleDashboard : MonoBehaviour
    {
        private struct DashTune
        {
            public Vector3 DashPosUnity;
            public Vector3 RoofPosUnity;
            public Vector3 WheelPosUnity;
            public Vector3 DmgOffsetUnity;
            public Vector3 SpeedOffsetUnity;
            public Vector3 TachOffsetUnity;
            public Vector3 DmgPivotOffsetUnity;
            public Vector3 SpeedPivotOffsetUnity;
            public Vector3 TachPivotOffsetUnity;
            public Vector3 WheelPivotOffsetUnity;
            public Vector3 GearPivotOffsetUnity;
            public float WheelFact;
            public float RpmRotMin;
            public float RpmRotMax;
            public float SpeedRotMin;
            public float SpeedRotMax;
            public float DamageRotMin;
            public float DamageRotMax;
        }

        private ArcadeVehicleController controller;
        private string loadedBasename = "";

        // Parsed vehicle POV, track chase, & mirror settings
        private Vector3 povLocalOffset = new Vector3(0f, 1.20f, 0.52f);
        private float povFieldOfView = 68f;
        private bool hasTrackNearOffset;
        private Vector3 trackNearOffset = new Vector3(0f, 2.75f, -5.0f);
        private bool hasTrackFarOffset;
        private Vector3 trackFarOffset = new Vector3(0f, 3.65f, -6.6f);
        private Vector3 mirrorLocalPos = new Vector3(0f, 1.58f, -0.20f);
        private float mirrorFov = 32f;
        private float mirrorNearClip = 0.65f;
        private float mirrorFarClip = 110f;
        private DashTune dashTune;

        // 3D cockpit hierarchy (synced to main camera in PovDash mode)
        private GameObject cockpitRoot;
        private Transform dashBackdropRoot;
        private Transform wheelTransform;
        private Transform speedNeedleTransform;
        private Transform tachNeedleTransform;
        private Transform damageNeedleTransform;
        private MeshRenderer gearIndicatorRenderer;
        private Material[] gearVariantMaterials;
        private int lastGearVariantIndex = -1;

        // 4:3 base local positions for un-stretched circular sub-parts (wheel + needles)
        private Vector3 wheelBaseLocalPos;
        private Vector3 speedNeedleBaseLocalPos;
        private Vector3 tachNeedleBaseLocalPos;
        private Vector3 damageNeedleBaseLocalPos;
        private float dashMinSideExtentX = 0.80f;

        private bool has3DDashboard;
        private bool povActive;
        private bool exteriorHiddenForPov;
        private bool mirrorUserEnabled; // Hidden by default; toggled via Backspace key

        // Smoothed needle & steering animation state
        private float smoothedSteer;
        private float smoothedSpeed01;
        private float smoothedRpm01;
        private float smoothedDamage01;

        // Rear-view mirror camera & HUD overlay
        private Camera mirrorCamera;
        private RenderTexture mirrorRT;
        private GameObject mirrorCanvasGo;
        private GameObject mirrorPanelGo;
        private RawImage mirrorRawImage;
        private float nextMirrorRenderTime;

        public bool Has3DDashboard => has3DDashboard;
        public Vector3 PovLocalOffset => povLocalOffset;
        public float PovFieldOfView => povFieldOfView;
        public bool HasTrackNearOffset => hasTrackNearOffset;
        public Vector3 TrackNearOffset => trackNearOffset;
        public bool HasTrackFarOffset => hasTrackFarOffset;
        public Vector3 TrackFarOffset => trackFarOffset;

        private void Awake()
        {
            controller = GetComponent<ArcadeVehicleController>();
        }

        private void OnDisable()
        {
            SetExteriorHidden(false);
            if (cockpitRoot != null) cockpitRoot.SetActive(false);
            if (mirrorPanelGo != null) mirrorPanelGo.SetActive(false);
        }

        private void OnDestroy()
        {
            SetExteriorHidden(false);
            DestroyCockpitRig();
            DestroyMirrorRig();
        }

        /// <summary>
        /// Loads 3D dashboard geometry, `.asNode` gauge calibration, `.camPovCS` eye offset,
        /// and `.mmMirror` configuration for the given vehicle basename.
        /// </summary>
        public void ConfigureForVehicle(string vehicleBasename)
        {
            if (controller == null) controller = GetComponent<ArcadeVehicleController>();

            string cleanName = string.IsNullOrEmpty(vehicleBasename) ? "" : vehicleBasename.Trim();
            if (string.Equals(loadedBasename, cleanName, StringComparison.OrdinalIgnoreCase) &&
                (cockpitRoot != null || !has3DDashboard))
            {
                return;
            }

            loadedBasename = cleanName;
            SetExteriorHidden(false);
            DestroyCockpitRig();

            ResetDefaultTunes();
            if (!string.IsNullOrEmpty(cleanName))
            {
                ParseCamPov(cleanName);
                ParseTrackCameras(cleanName);
                ParseMirrorTune(cleanName);
                ParseDashAsNode(cleanName);
                BuildCockpitRig(cleanName);
            }

            EnsureMirrorRig();
        }

        private void ResetDefaultTunes()
        {
            povLocalOffset = new Vector3(0f, 1.20f, 0.52f);
            povFieldOfView = 68f;
            hasTrackNearOffset = false;
            trackNearOffset = new Vector3(0f, 2.75f, -5.0f);
            hasTrackFarOffset = false;
            trackFarOffset = new Vector3(0f, 3.65f, -6.6f);
            mirrorLocalPos = new Vector3(0f, 1.58f, -0.20f);
            mirrorFov = 32f;
            mirrorNearClip = 0.65f;
            mirrorFarClip = 110f;

            dashTune = new DashTune
            {
                DashPosUnity = new Vector3(0.08f, -0.66f, 0.69f),
                RoofPosUnity = new Vector3(0.24f, -0.62f, 0.65f),
                WheelPosUnity = new Vector3(0.04f, 0.03f, 0.15f),
                WheelFact = 0.90f,
                RpmRotMin = 0f,
                RpmRotMax = 4.9f,
                SpeedRotMin = 0f,
                SpeedRotMax = 4.6f,
                DamageRotMin = 0f,
                DamageRotMax = 3.1f
            };
        }

        private void ParseCamPov(string baseName)
        {
            string text = MM2ArchiveSystem.ReadFileText($"tune/camera/{baseName}_dash.camPovCS");
            if (string.IsNullOrEmpty(text))
            {
                text = MM2ArchiveSystem.ReadFileText($"tune/camera/{baseName}.camPovCS");
            }
            if (string.IsNullOrEmpty(text)) return;

            if (TryParseVec3Field(text, "Offset", out Vector3 ageOffset))
            {
                // AGE (-Z forward) -> Unity (+Z forward)
                povLocalOffset = new Vector3(ageOffset.x, ageOffset.y, -ageOffset.z);
            }
            if (TryParseFloatField(text, "CameraFOV", out float fov) && fov >= 45f && fov <= 105f)
            {
                povFieldOfView = fov;
            }
        }

        private void ParseTrackCameras(string baseName)
        {
            string nearText = MM2ArchiveSystem.ReadFileText($"tune/camera/{baseName}_near.camTrackCS");
            if (!string.IsNullOrEmpty(nearText) && TryParseVec3Field(nearText, "Offset", out Vector3 ageNear))
            {
                // AGE (+Z behind car) -> Unity (-Z behind car)
                trackNearOffset = new Vector3(ageNear.x, ageNear.y, -Mathf.Abs(ageNear.z));
                hasTrackNearOffset = true;
            }

            string farText = MM2ArchiveSystem.ReadFileText($"tune/camera/{baseName}_far.camTrackCS");
            if (!string.IsNullOrEmpty(farText) && TryParseVec3Field(farText, "Offset", out Vector3 ageFar))
            {
                trackFarOffset = new Vector3(ageFar.x, ageFar.y, -Mathf.Abs(ageFar.z));
                hasTrackFarOffset = true;
            }
        }

        private void ParseMirrorTune(string baseName)
        {
            string text = MM2ArchiveSystem.ReadFileText($"tune/{baseName}.mmMirror");
            if (string.IsNullOrEmpty(text)) return;

            if (TryParseVec3Field(text, "Position", out Vector3 agePos))
            {
                mirrorLocalPos = new Vector3(agePos.x, agePos.y, -agePos.z);
            }
            if (TryParseFloatField(text, "Fov", out float rawFov) && rawFov > 2f)
            {
                mirrorFov = Mathf.Clamp(rawFov * 2.5f, 24f, 48f);
            }
            if (TryParseFloatField(text, "NearClip", out float near) && near > 0.05f)
            {
                mirrorNearClip = Mathf.Clamp(near, 0.35f, 2.5f);
            }
            if (TryParseFloatField(text, "FarClip", out float far) && far > 15f)
            {
                mirrorFarClip = Mathf.Clamp(far, 45f, 220f);
            }
        }

        private void ParseDashAsNode(string baseName)
        {
            string text = MM2ArchiveSystem.ReadFileText($"tune/{baseName}_dash.asNode");
            if (string.IsNullOrEmpty(text)) return;

            if (TryParseVec3Field(text, "DashPos", out Vector3 v)) dashTune.DashPosUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "RoofPos", out v)) dashTune.RoofPosUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "WheelPos", out v)) dashTune.WheelPosUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "DmgOffset", out v)) dashTune.DmgOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "SpeedOffset", out v)) dashTune.SpeedOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "TachOffset", out v)) dashTune.TachOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "DmgPivotOffset", out v)) dashTune.DmgPivotOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "SpeedPivotOffset", out v)) dashTune.SpeedPivotOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "TachPivotOffset", out v)) dashTune.TachPivotOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "WheelPivotOffset", out v)) dashTune.WheelPivotOffsetUnity = AgeToUnity(v);
            if (TryParseVec3Field(text, "GearPivotOffset", out v) || TryParseVec3Field(text, "GearOffset", out v))
            {
                dashTune.GearPivotOffsetUnity = AgeToUnity(v);
            }

            if (TryParseFloatField(text, "WheelFact", out float f)) dashTune.WheelFact = Mathf.Clamp(f, 0.25f, 2.5f);
            if (TryParseFloatField(text, "RPMRotMin", out f)) dashTune.RpmRotMin = f;
            if (TryParseFloatField(text, "RPMRotMax", out f)) dashTune.RpmRotMax = f;
            if (TryParseFloatField(text, "SpeedRotMin", out f)) dashTune.SpeedRotMin = f;
            if (TryParseFloatField(text, "SpeedRotMax", out f)) dashTune.SpeedRotMax = f;
            if (TryParseFloatField(text, "DamageRotMin", out f)) dashTune.DamageRotMin = f;
            if (TryParseFloatField(text, "DamageRotMax", out f)) dashTune.DamageRotMax = f;
        }

        private void BuildCockpitRig(string baseName)
        {
            has3DDashboard = false;
            string dashPkgName = $"{baseName}_dash";
            if (!MM2RuntimePkgLoader.HasMm2PkgModel(dashPkgName))
            {
                return;
            }

            MM2RuntimePkgLoader.ParsedPkg dashPkg = MM2RuntimePkgLoader.LoadPkg(dashPkgName);
            if (dashPkg == null || dashPkg.GeometryChunks.Count == 0)
            {
                return;
            }

            cockpitRoot = new GameObject($"MM2_Cockpit_{baseName}");
            cockpitRoot.transform.SetParent(transform, false);
            cockpitRoot.transform.localPosition = Vector3.zero;
            cockpitRoot.transform.localRotation = Quaternion.identity;

            // Backdrop container holds dash, roof, and gear indicator; scaled horizontally on widescreen
            // displays so the cockpit fills edge-to-edge while the steering wheel & needles stay 1:1 circular.
            GameObject backdropGo = new GameObject("DashBackdrop");
            backdropGo.transform.SetParent(cockpitRoot.transform, false);
            backdropGo.transform.localPosition = Vector3.zero;
            backdropGo.transform.localRotation = Quaternion.identity;
            dashBackdropRoot = backdropGo.transform;

            // Main dashboard body (renderQueue +0)
            GameObject dashGo = MM2RuntimePkgLoader.BuildRuntimeDashboardPart(
                dashPkg, "dash_H", dashBackdropRoot, Vector3.zero, out Bounds dashRawBounds, renderQueueOffset: 0);
            if (dashGo == null)
            {
                DestroyCockpitRig();
                return;
            }
            dashGo.transform.localPosition = dashTune.DashPosUnity;

            // Measure horizontal reach of the dash on both left & right sides for exact widescreen edge coverage
            float leftReach = Mathf.Abs(dashTune.DashPosUnity.x + dashRawBounds.min.x);
            float rightReach = Mathf.Abs(dashTune.DashPosUnity.x + dashRawBounds.max.x);
            dashMinSideExtentX = Mathf.Max(0.45f, Mathf.Min(leftReach, rightReach));

            // Roof / upper windshield frame (renderQueue +0)
            GameObject roofGo = MM2RuntimePkgLoader.BuildRuntimeDashboardPart(
                dashPkg, "roof_H", dashBackdropRoot, Vector3.zero, out Bounds roofRawBounds, renderQueueOffset: 0);
            if (roofGo != null)
            {
                roofGo.transform.localPosition = dashTune.RoofPosUnity;
                float rLeft = Mathf.Abs(dashTune.RoofPosUnity.x + roofRawBounds.min.x);
                float rRight = Mathf.Abs(dashTune.RoofPosUnity.x + roofRawBounds.max.x);
                dashMinSideExtentX = Mathf.Min(dashMinSideExtentX, Mathf.Max(0.45f, Mathf.Min(rLeft, rRight)));
            }

            // Gear indicator backing (renderQueue +2), plus per-gear paintjob materials (0=R, 1=N, 2..7=1..6, 8=D)
            GameObject gearGo = MM2RuntimePkgLoader.BuildRuntimeDashboardPart(
                dashPkg, "gear_indicator_H", dashBackdropRoot, Vector3.zero, out _, renderQueueOffset: 2);
            if (gearGo != null)
            {
                gearGo.transform.localPosition = dashTune.DashPosUnity + dashTune.GearPivotOffsetUnity;
                gearIndicatorRenderer = gearGo.GetComponent<MeshRenderer>();
                gearVariantMaterials = BuildGearVariantMaterials(dashPkg, gearIndicatorRenderer);
                lastGearVariantIndex = -1;
            }

            // Steering wheel pivoted around its bounding center + WheelPivotOffset (renderQueue +6, un-stretched)
            wheelTransform = BuildPivotedDashPart(
                dashPkg,
                dashPkgName,
                "wheel_H",
                "wheel",
                dashTune.DashPosUnity + dashTune.WheelPosUnity,
                dashTune.WheelPivotOffsetUnity,
                renderQueueOffset: 6,
                out wheelBaseLocalPos);

            // Speedometer, Tachometer, and Damage needles pivoted around their dial hubs (renderQueue +4, un-stretched)
            speedNeedleTransform = BuildPivotedDashPart(
                dashPkg,
                dashPkgName,
                "speed_needle_H",
                "speed_needle",
                dashTune.DashPosUnity + dashTune.SpeedOffsetUnity,
                dashTune.SpeedPivotOffsetUnity,
                renderQueueOffset: 4,
                out speedNeedleBaseLocalPos);

            tachNeedleTransform = BuildPivotedDashPart(
                dashPkg,
                dashPkgName,
                "tach_needle_H",
                "tach_needle",
                dashTune.DashPosUnity + dashTune.TachOffsetUnity,
                dashTune.TachPivotOffsetUnity,
                renderQueueOffset: 4,
                out tachNeedleBaseLocalPos);

            damageNeedleTransform = BuildPivotedDashPart(
                dashPkg,
                dashPkgName,
                "damage_needle_H",
                "damage_needle",
                dashTune.DashPosUnity + dashTune.DmgOffsetUnity,
                dashTune.DmgPivotOffsetUnity,
                renderQueueOffset: 4,
                out damageNeedleBaseLocalPos);

            has3DDashboard = true;
            cockpitRoot.SetActive(false);
        }

        private Transform BuildPivotedDashPart(
            MM2RuntimePkgLoader.ParsedPkg dashPkg,
            string dashPkgName,
            string chunkName,
            string mtxSuffix,
            Vector3 baseLocalPos,
            Vector3 pivotOffsetUnity,
            int renderQueueOffset,
            out Vector3 finalBaseLocalPos)
        {
            finalBaseLocalPos = Vector3.zero;
            Vector3 pivotUnity = Vector3.zero;
            MM2RuntimePkgLoader.MtxData mtx = MM2RuntimePkgLoader.ReadMtx(dashPkgName, mtxSuffix);
            if (mtx.IsValid)
            {
                // In MM2 .mtx files, bytes 24..35 (stored in mtx.Size) hold the part's authored pivot/origin
                // vector. On retail MM2 dashboards this equals (Min + Max) * 0.5, while on community mod
                // dashboards (e.g. ZModeler exports) mtx.Size carries the non-zero pivot that *PivotOffset
                // in *_dash.asNode offsets against.
                Vector3 mtxOriginAge = mtx.Size.sqrMagnitude > 1e-8f
                    ? mtx.Size
                    : (mtx.Min + mtx.Max) * 0.5f;
                pivotUnity = AgeToUnity(mtxOriginAge) + pivotOffsetUnity;
            }

            GameObject go = MM2RuntimePkgLoader.BuildRuntimeDashboardPart(
                dashPkg, chunkName, cockpitRoot.transform, pivotUnity, out Bounds rawBounds, renderQueueOffset);
            if (go == null) return null;

            if (!mtx.IsValid)
            {
                MeshFilter mf = go.GetComponent<MeshFilter>();
                if (mf != null && mf.sharedMesh != null)
                {
                    pivotUnity = rawBounds.center + pivotOffsetUnity;
                    Vector3[] verts = mf.sharedMesh.vertices;
                    for (int i = 0; i < verts.Length; i++)
                    {
                        verts[i] -= pivotUnity;
                    }
                    mf.sharedMesh.vertices = verts;
                    mf.sharedMesh.RecalculateBounds();
                }
            }

            finalBaseLocalPos = baseLocalPos + pivotUnity;
            go.transform.localPosition = finalBaseLocalPos;
            return go.transform;
        }

        private void DestroyCockpitRig()
        {
            has3DDashboard = false;
            dashBackdropRoot = null;
            wheelTransform = null;
            speedNeedleTransform = null;
            tachNeedleTransform = null;
            damageNeedleTransform = null;
            gearIndicatorRenderer = null;
            gearVariantMaterials = null;
            lastGearVariantIndex = -1;
            if (cockpitRoot != null)
            {
                Destroy(cockpitRoot);
                cockpitRoot = null;
            }
        }

        private static Material[] BuildGearVariantMaterials(MM2RuntimePkgLoader.ParsedPkg dashPkg, MeshRenderer gearMr)
        {
            if (dashPkg == null || gearMr == null || dashPkg.NumPaintjobs <= 1 || dashPkg.ShadersPerPaintjob <= 0)
            {
                return null;
            }

            // Locate which shader offset the gear_indicator_H chunk references
            int gearShaderOffset = -1;
            foreach (var kv in dashPkg.GeometryChunks)
            {
                if (string.Equals(kv.Key, "gear_indicator_H", StringComparison.OrdinalIgnoreCase) &&
                    kv.Value != null && kv.Value.Count > 0)
                {
                    gearShaderOffset = kv.Value[0].ShaderOffset;
                    break;
                }
            }
            if (gearShaderOffset < 0) return null;

            Material templateMat = gearMr.sharedMaterial;
            if (templateMat == null) return null;

            int count = dashPkg.NumPaintjobs;
            Material[] variants = new Material[count];
            for (int pj = 0; pj < count; pj++)
            {
                int sIdx = pj * dashPkg.ShadersPerPaintjob + gearShaderOffset;
                if (sIdx < 0 || sIdx >= dashPkg.Shaders.Count) continue;

                string texName = dashPkg.Shaders[sIdx].TextureName;
                if (string.IsNullOrEmpty(texName)) continue;

                // Use 3D PKG UV orientation (LoadTexture) so mod .tga gear indicator textures
                // match the .pkg quad UVs instead of rendering upside down.
                Texture2D gearTex = MM2RuntimeDecoders.LoadTexture(texName).Texture;
                if (gearTex == null) continue;

                gearTex.wrapMode = TextureWrapMode.Clamp;
                gearTex.wrapModeU = TextureWrapMode.Clamp;
                gearTex.wrapModeV = TextureWrapMode.Clamp;
                Material m = new Material(templateMat)
                {
                    name = $"DashGear_{dashPkg.BaseName}_{texName}",
                    mainTexture = gearTex
                };
                if (m.HasProperty("_MainTex")) m.SetTexture("_MainTex", gearTex);
                if (m.HasProperty("_BaseMap")) m.SetTexture("_BaseMap", gearTex);
                variants[pj] = m;
            }

            return variants;
        }

        private void EnsureMirrorRig()
        {
            if (mirrorRT == null)
            {
                mirrorRT = new RenderTexture(200, 88, 16, RenderTextureFormat.ARGB32)
                {
                    name = "MM2_RearViewMirrorRT",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp
                };
                mirrorRT.Create();
            }

            if (mirrorCamera == null)
            {
                GameObject camGo = new GameObject("MM2_RearViewMirrorCamera");
                camGo.transform.SetParent(transform, false);
                mirrorCamera = camGo.AddComponent<Camera>();
                mirrorCamera.enabled = false; // Rendered manually at ~20 Hz
                mirrorCamera.targetTexture = mirrorRT;
                mirrorCamera.clearFlags = CameraClearFlags.Skybox;
                mirrorCamera.depth = -10f;
                mirrorCamera.allowHDR = false;
                mirrorCamera.allowMSAA = false;
                mirrorCamera.useOcclusionCulling = true;
                // Exclude UI layer (5) from mirror feed
                mirrorCamera.cullingMask = ~(1 << 5);

                // Strip URP shadows, post-processing, AA, and extra depth/color passes on the tiny mirror RT
                var urpData = mirrorCamera.GetUniversalAdditionalCameraData();
                if (urpData != null)
                {
                    urpData.renderShadows = false;
                    urpData.renderPostProcessing = false;
                    urpData.antialiasing = AntialiasingMode.None;
                    urpData.requiresDepthTexture = false;
                    urpData.requiresColorTexture = false;
                }
            }

            mirrorCamera.transform.localPosition = mirrorLocalPos;
            mirrorCamera.transform.localRotation = Quaternion.Euler(2.5f, 180f, 0f);
            mirrorCamera.fieldOfView = mirrorFov;
            mirrorCamera.nearClipPlane = Mathf.Max(0.45f, mirrorNearClip);
            mirrorCamera.farClipPlane = Mathf.Min(mirrorFarClip, 85f);

            if (mirrorCanvasGo == null)
            {
                mirrorCanvasGo = new GameObject("MM2_RearViewMirrorCanvas");
                Canvas canvas = mirrorCanvasGo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                canvas.sortingOrder = 5;

                CanvasScaler scaler = mirrorCanvasGo.AddComponent<CanvasScaler>();
                scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
                scaler.referenceResolution = new Vector2(1280f, 720f);
                scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.Expand;

                // Bezel frame at top-center of viewport
                mirrorPanelGo = new GameObject("RearViewMirror_Frame");
                mirrorPanelGo.transform.SetParent(mirrorCanvasGo.transform, false);
                RectTransform frameRect = mirrorPanelGo.AddComponent<RectTransform>();
                frameRect.anchorMin = new Vector2(0.5f, 1f);
                frameRect.anchorMax = new Vector2(0.5f, 1f);
                frameRect.pivot = new Vector2(0.5f, 1f);
                frameRect.anchoredPosition = new Vector2(0f, -14f);
                frameRect.sizeDelta = new Vector2(268f, 92f);

                Image bezelImg = mirrorPanelGo.AddComponent<Image>();
                bezelImg.color = new Color(0.08f, 0.09f, 0.11f, 0.92f);
                bezelImg.raycastTarget = false;

                // Inner mirror viewport (horizontally flipped via uvRect for authentic reflection)
                GameObject feedGo = new GameObject("RearViewMirror_Feed");
                feedGo.transform.SetParent(mirrorPanelGo.transform, false);
                RectTransform feedRect = feedGo.AddComponent<RectTransform>();
                feedRect.anchorMin = Vector2.zero;
                feedRect.anchorMax = Vector2.one;
                feedRect.offsetMin = new Vector2(4f, 4f);
                feedRect.offsetMax = new Vector2(-4f, -4f);

                mirrorRawImage = feedGo.AddComponent<RawImage>();
                mirrorRawImage.texture = mirrorRT;
                mirrorRawImage.uvRect = new Rect(1f, 0f, -1f, 1f);
                mirrorRawImage.raycastTarget = false;

                mirrorPanelGo.SetActive(false);
            }
        }

        private void DestroyMirrorRig()
        {
            if (mirrorCamera != null)
            {
                mirrorCamera.targetTexture = null;
                Destroy(mirrorCamera.gameObject);
                mirrorCamera = null;
            }
            if (mirrorCanvasGo != null)
            {
                Destroy(mirrorCanvasGo);
                mirrorCanvasGo = null;
                mirrorPanelGo = null;
                mirrorRawImage = null;
            }
            if (mirrorRT != null)
            {
                mirrorRT.Release();
                Destroy(mirrorRT);
                mirrorRT = null;
            }
        }

        /// <summary>
        /// Called by <see cref="ArcadeChaseCamera"/> each frame after positioning the camera.
        /// Synchronizes cockpit visibility, animated needles/wheel, and rear-view mirror rendering.
        /// </summary>
        public void SyncWithCamera(Camera mainCam, ArcadeChaseCamera.CameraMode mode, bool isPostEventOrbit)
        {
            if (controller == null) controller = GetComponent<ArcadeVehicleController>();

            // Allow toggling rear-view mirror anytime with Backspace (hidden by default)
            CheckMirrorToggleInput();

            bool hudPaused = Time.timeScale < 0.01f;
            bool shouldShowPov = !isPostEventOrbit && mode == ArcadeChaseCamera.CameraMode.PovDash;
            povActive = shouldShowPov;

            bool show3DCockpit = shouldShowPov && has3DDashboard && cockpitRoot != null;
            SetExteriorHidden(show3DCockpit);

            if (cockpitRoot != null)
            {
                if (cockpitRoot.activeSelf != show3DCockpit)
                {
                    cockpitRoot.SetActive(show3DCockpit);
                }

                if (show3DCockpit && mainCam != null)
                {
                    UpdateCockpitTransformAndGauges(mainCam);
                }
            }

            // Rear-view mirror: hidden by default; toggled on/off with Backspace
            bool showMirror = !isPostEventOrbit && !hudPaused && mirrorUserEnabled;

            EnsureMirrorRig();
            if (mirrorPanelGo != null && mirrorPanelGo.activeSelf != showMirror)
            {
                mirrorPanelGo.SetActive(showMirror);
            }

            if (showMirror && mirrorCamera != null && Time.unscaledTime >= nextMirrorRenderTime)
            {
                nextMirrorRenderTime = Time.unscaledTime + (1f / 20f);
                RenderRearViewMirrorFrame(show3DCockpit);
            }
        }

        private void CheckMirrorToggleInput()
        {
            if (Time.timeScale < 0.01f) return;
            bool toggled = false;
#if ENABLE_INPUT_SYSTEM
            var kb = Keyboard.current;
            if (kb != null && kb.backspaceKey.wasPressedThisFrame) toggled = true;
#else
            if (Input.GetKeyDown(KeyCode.Backspace)) toggled = true;
#endif
            if (toggled)
            {
                mirrorUserEnabled = !mirrorUserEnabled;
                if (mirrorUserEnabled)
                {
                    nextMirrorRenderTime = 0f;
                }
            }
        }

        private void UpdateCockpitTransformAndGauges(Camera mainCam)
        {
            float dt = Time.deltaTime;
            float steer = controller != null ? controller.CurrentSteer : 0f;
            float speedMph = controller != null ? controller.CurrentSpeedMph : 0f;

            // Calibrate analog speedometer needle against MM2's exact top-gear redline speed:
            // Trans.High is authored at Engine.OptRPM, so normalized speed 1.0 corresponds to TransHigh * (MaxRPM / OptRPM).
            float transHigh = (controller != null && controller.carSimConfig != null && controller.carSimConfig.TransHigh > 10f)
                ? controller.carSimConfig.TransHigh
                : 95f;
            float optRpm = (controller != null && controller.carSimConfig != null && controller.carSimConfig.EngineOptRPM > 500f)
                ? controller.carSimConfig.EngineOptRPM
                : 5500f;
            float maxRpmCfg = (controller != null && controller.carSimConfig != null && controller.carSimConfig.EngineMaxRPM > optRpm)
                ? controller.carSimConfig.EngineMaxRPM
                : optRpm * 1.35f;
            float dialMaxSpeedMph = Mathf.Max(60f, transHigh * (maxRpmCfg / optRpm));

            // Read live engine RPM directly from active physics telemetry so the 3D tach matches the HUD rev bar
            float rpm = controller != null ? controller.CurrentEngineRPM : 800f;
            float maxRpm = (controller != null && controller.carSimConfig != null)
                ? Mathf.Max(4000f, controller.carSimConfig.EngineMaxRPM)
                : 7000f;
            if (controller != null && controller.ActivePhysicsEngine != null)
            {
                VehiclePhysicsTelemetry t = controller.ActivePhysicsEngine.Telemetry;
                if (t.EngineMaxRpm > 500f)
                {
                    rpm = t.EngineRpm;
                    maxRpm = t.EngineMaxRpm;
                }
            }

            float dmg01 = (controller != null && controller.VehicleDamage != null)
                ? controller.VehicleDamage.Damage01
                : 0f;

            smoothedSteer = Mathf.Lerp(smoothedSteer, steer, dt * 12f);
            smoothedSpeed01 = Mathf.Lerp(smoothedSpeed01, Mathf.Clamp01(speedMph / dialMaxSpeedMph), dt * 16f);
            smoothedRpm01 = Mathf.Lerp(smoothedRpm01, Mathf.Clamp01(rpm / maxRpm), dt * 12f);
            smoothedDamage01 = Mathf.Lerp(smoothedDamage01, Mathf.Clamp01(dmg01), dt * 6f);

            // Subtle steering roll & speed vibration so cockpit feels connected to the road
            float rollDeg = -smoothedSteer * Mathf.Clamp01(speedMph / 55f) * 1.6f;
            float vibY = Mathf.Sin(Time.time * 42f) * Mathf.Clamp01(speedMph / 120f) * 0.0018f;

            cockpitRoot.transform.position = mainCam.transform.position + mainCam.transform.up * vibY;
            cockpitRoot.transform.rotation = mainCam.transform.rotation * Quaternion.Euler(0f, 0f, rollDeg);

            // Expand dashboard & roof horizontally on widescreen viewports (> 4:3) so there are zero
            // side gaps, while keeping the steering wheel and needles circular at their scaled hub positions.
            float dashDepth = Mathf.Max(0.45f, Mathf.Abs(dashTune.DashPosUnity.z));
            float visHalfWidth = dashDepth * Mathf.Tan(mainCam.fieldOfView * 0.5f * Mathf.Deg2Rad) * mainCam.aspect;
            float aspectRatioScale = mainCam.aspect / (4f / 3f);
            float coverScale = (visHalfWidth / Mathf.Max(0.45f, dashMinSideExtentX)) * 1.04f;
            float widescreenScaleX = Mathf.Clamp(Mathf.Max(1.0f, Mathf.Max(aspectRatioScale, coverScale)), 1.0f, 2.2f);

            if (dashBackdropRoot != null)
            {
                dashBackdropRoot.localScale = new Vector3(widescreenScaleX, 1f, 1f);
            }

            if (wheelTransform != null)
            {
                wheelTransform.localPosition = new Vector3(wheelBaseLocalPos.x * widescreenScaleX, wheelBaseLocalPos.y, wheelBaseLocalPos.z);
                float wheelAngleDeg = -smoothedSteer * 140f * dashTune.WheelFact;
                wheelTransform.localRotation = Quaternion.Euler(0f, 0f, wheelAngleDeg);
            }

            if (speedNeedleTransform != null)
            {
                speedNeedleTransform.localPosition = new Vector3(speedNeedleBaseLocalPos.x * widescreenScaleX, speedNeedleBaseLocalPos.y, speedNeedleBaseLocalPos.z);
                float rad = Mathf.Lerp(dashTune.SpeedRotMin, dashTune.SpeedRotMax, smoothedSpeed01);
                speedNeedleTransform.localRotation = Quaternion.Euler(0f, 0f, -rad * Mathf.Rad2Deg);
            }

            if (tachNeedleTransform != null)
            {
                tachNeedleTransform.localPosition = new Vector3(tachNeedleBaseLocalPos.x * widescreenScaleX, tachNeedleBaseLocalPos.y, tachNeedleBaseLocalPos.z);
                float rad = Mathf.Lerp(dashTune.RpmRotMin, dashTune.RpmRotMax, smoothedRpm01);
                tachNeedleTransform.localRotation = Quaternion.Euler(0f, 0f, -rad * Mathf.Rad2Deg);
            }

            if (damageNeedleTransform != null)
            {
                damageNeedleTransform.localPosition = new Vector3(damageNeedleBaseLocalPos.x * widescreenScaleX, damageNeedleBaseLocalPos.y, damageNeedleBaseLocalPos.z);
                float rad = Mathf.Lerp(dashTune.DamageRotMin, dashTune.DamageRotMax, smoothedDamage01);
                damageNeedleTransform.localRotation = Quaternion.Euler(0f, 0f, -rad * Mathf.Rad2Deg);
            }

            UpdateGearIndicatorVariant();
        }

        private void UpdateGearIndicatorVariant()
        {
            if (gearIndicatorRenderer == null || gearVariantMaterials == null || gearVariantMaterials.Length == 0 || controller == null)
            {
                return;
            }

            bool isManual = string.Equals(MM2.UI.MM2GameSession.Transmission, "Manual", StringComparison.OrdinalIgnoreCase);
            int simGear = controller.CurrentSimGear; // 0 = Reverse, 1 = Neutral, 2..N = Forward
            int desiredIdx;

            if (controller.IsReversing || simGear == 0)
            {
                desiredIdx = 0; // R
            }
            else if (simGear == 1 && isManual)
            {
                desiredIdx = 1; // N
            }
            else if (!isManual && gearVariantMaterials.Length >= 9 && gearVariantMaterials[8] != null)
            {
                desiredIdx = 8; // D (Automatic Drive)
            }
            else
            {
                desiredIdx = Mathf.Clamp(simGear, 2, gearVariantMaterials.Length - 1);
            }

            if (desiredIdx != lastGearVariantIndex && desiredIdx >= 0 && desiredIdx < gearVariantMaterials.Length)
            {
                Material m = gearVariantMaterials[desiredIdx];
                if (m != null)
                {
                    gearIndicatorRenderer.sharedMaterial = m;
                    lastGearVariantIndex = desiredIdx;
                }
            }
        }

        private void RenderRearViewMirrorFrame(bool cockpitWasVisible)
        {
            if (cockpitWasVisible && cockpitRoot != null)
            {
                cockpitRoot.SetActive(false);
            }

            // Temporarily hide the player's own vehicle body/lights/wheels during mirror rendering
            // so the trunk, roof, or rear deck never obscures the rear-view mirror feed.
            bool exteriorWasVisible = !exteriorHiddenForPov;
            if (exteriorWasVisible)
            {
                SetExteriorRenderersEnabled(false);
            }

            mirrorCamera.Render();

            if (exteriorWasVisible)
            {
                SetExteriorRenderersEnabled(true);
            }

            if (cockpitWasVisible && cockpitRoot != null)
            {
                cockpitRoot.SetActive(true);
            }
        }

        private void SetExteriorHidden(bool hide)
        {
            if (exteriorHiddenForPov == hide) return;
            exteriorHiddenForPov = hide;
            SetExteriorRenderersEnabled(!hide);
        }

        private void SetExteriorRenderersEnabled(bool enabled)
        {
            Transform body = transform.Find("Body_Mesh");
            if (body != null)
            {
                Renderer[] renderers = body.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (renderers[i] != null) renderers[i].enabled = enabled;
                }
            }

            Transform lights = transform.Find("VehicleLights");
            if (lights != null)
            {
                Renderer[] lightRenderers = lights.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < lightRenderers.Length; i++)
                {
                    if (lightRenderers[i] != null) lightRenderers[i].enabled = enabled;
                }
            }

            // Also hide visual wheels and detachable body parts while sitting inside the 3D cockpit or rendering the mirror
            Transform wheelsRoot = transform.Find("VisualWheels");
            if (wheelsRoot != null)
            {
                Renderer[] wheelRenderers = wheelsRoot.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < wheelRenderers.Length; i++)
                {
                    if (wheelRenderers[i] != null) wheelRenderers[i].enabled = enabled;
                }
            }

            Transform detachRoot = transform.Find("DetachableParts");
            if (detachRoot != null)
            {
                Renderer[] partRenderers = detachRoot.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < partRenderers.Length; i++)
                {
                    if (partRenderers[i] != null) partRenderers[i].enabled = enabled;
                }
            }
        }

        private static Vector3 AgeToUnity(Vector3 age)
        {
            return new Vector3(age.x, age.y, -age.z);
        }

        private static bool TryParseVec3Field(string text, string fieldName, out Vector3 result)
        {
            result = Vector3.zero;
            if (string.IsNullOrEmpty(text)) return false;

            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (!trimmed.StartsWith(fieldName, StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.Length > fieldName.Length && !char.IsWhiteSpace(trimmed[fieldName.Length])) continue;

                string[] parts = trimmed.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4 &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                    float.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    result = new Vector3(x, y, z);
                    return true;
                }
            }
            return false;
        }

        private static bool TryParseFloatField(string text, string fieldName, out float result)
        {
            result = 0f;
            if (string.IsNullOrEmpty(text)) return false;

            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (!trimmed.StartsWith(fieldName, StringComparison.OrdinalIgnoreCase)) continue;
                if (trimmed.Length > fieldName.Length && !char.IsWhiteSpace(trimmed[fieldName.Length])) continue;

                string[] parts = trimmed.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float val))
                {
                    result = val;
                    return true;
                }
            }
            return false;
        }
    }
}
