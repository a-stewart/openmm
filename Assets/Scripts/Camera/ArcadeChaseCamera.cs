using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace MM2.CameraSystem
{
    public class ArcadeChaseCamera : MonoBehaviour
    {
        public enum CameraMode
        {
            ChaseNear,
            ChaseFar,
            Bumper,
            PovDash
        }

        [Header("Target Target")]
        public Transform target;
        public Rigidbody targetRigidbody;

        [Header("Camera Modes Settings")]
        public CameraMode currentMode = CameraMode.ChaseNear;

        [Header("Near Chase")]
        public Vector3 nearOffset = new Vector3(0f, 2.75f, -5.0f);

        [Header("Far Chase")]
        public Vector3 farOffset = new Vector3(0f, 3.65f, -6.6f);

        [Header("Bumper Cam")]
        public Vector3 bumperOffset = new Vector3(0f, 1.10f, 1.2f);

        [Header("Damping & Speed Elasticity")]
        public float followPositionDamping = 9.0f;
        public float followRotationDamping = 6.5f;
        public float speedElasticity = 0.02f;

        private float postEventElapsed;
        private float smoothedDownhillSlope;
        private Camera cachedCamera;
        private float defaultNearClip = 0.3f;
        private float defaultFov = 60f;
        private bool cameraDefaultsCaptured;
        private Transform cachedBoundsTarget;
        private Mesh cachedBoundsFirstMesh;
        private int cachedBoundsMeshCount = -1;
        private Vector3 computedBumperOffset = new Vector3(0f, 0.90f, 2.35f);
        private Vector3 computedNearOffset = new Vector3(0f, 2.75f, -5.0f);
        private Vector3 computedFarOffset = new Vector3(0f, 3.65f, -6.6f);
        private float computedLookHeight = 0.85f;
        private float computedRoofHeight = 1.45f;

        private void RefreshVehicleCameraOffsets()
        {
            if (target == null) return;

            Transform bodyTf = target.Find("Body_Mesh");
            MeshFilter[] bodyFilters = bodyTf != null ? bodyTf.GetComponentsInChildren<MeshFilter>(true) : null;
            int meshCount = bodyFilters != null ? bodyFilters.Length : 0;
            Mesh firstMesh = null;
            for (int i = 0; i < meshCount; i++)
            {
                if (bodyFilters[i] != null && bodyFilters[i].sharedMesh != null)
                {
                    firstMesh = bodyFilters[i].sharedMesh;
                    break;
                }
            }

            if (cachedBoundsTarget == target && cachedBoundsMeshCount == meshCount && cachedBoundsFirstMesh == firstMesh)
            {
                return;
            }

            cachedBoundsTarget = target;
            cachedBoundsMeshCount = meshCount;
            cachedBoundsFirstMesh = firstMesh;

            float minY = float.MaxValue;
            float maxY = float.MinValue;
            float minZ = float.MaxValue;
            float maxZ = float.MinValue;
            bool foundBounds = false;

            void EncapsulateMeshFilters(Transform rootTf)
            {
                if (rootTf == null) return;
                MeshFilter[] filters = rootTf.GetComponentsInChildren<MeshFilter>(true);
                for (int i = 0; i < filters.Length; i++)
                {
                    MeshFilter mf = filters[i];
                    if (mf == null || mf.sharedMesh == null) continue;
                    Bounds b = mf.sharedMesh.bounds;
                    if (b.size.sqrMagnitude < 1e-6f) continue;

                    Transform mfTf = mf.transform;
                    Vector3 bMin = b.min;
                    Vector3 bMax = b.max;
                    for (int cx = 0; cx < 2; cx++)
                    {
                        float lx = cx == 0 ? bMin.x : bMax.x;
                        for (int cy = 0; cy < 2; cy++)
                        {
                            float ly = cy == 0 ? bMin.y : bMax.y;
                            for (int cz = 0; cz < 2; cz++)
                            {
                                float lz = cz == 0 ? bMin.z : bMax.z;
                                Vector3 localPt = target.InverseTransformPoint(mfTf.TransformPoint(new Vector3(lx, ly, lz)));
                                if (localPt.y < minY) minY = localPt.y;
                                if (localPt.y > maxY) maxY = localPt.y;
                                if (localPt.z < minZ) minZ = localPt.z;
                                if (localPt.z > maxZ) maxZ = localPt.z;
                                foundBounds = true;
                            }
                        }
                    }
                }
            }

            EncapsulateMeshFilters(bodyTf);
            EncapsulateMeshFilters(target.Find("DetachableParts"));

            BoxCollider rootCol = target.GetComponent<BoxCollider>();
            if (rootCol != null)
            {
                float colMinZ = rootCol.center.z - rootCol.size.z * 0.5f;
                float colMaxZ = rootCol.center.z + rootCol.size.z * 0.5f;
                float colMinY = rootCol.center.y - rootCol.size.y * 0.5f;
                float colMaxY = rootCol.center.y + rootCol.size.y * 0.5f;
                if (!foundBounds)
                {
                    minZ = colMinZ;
                    maxZ = colMaxZ;
                    minY = colMinY;
                    maxY = colMaxY;
                    foundBounds = true;
                }
                else
                {
                    minZ = Mathf.Min(minZ, colMinZ);
                    maxZ = Mathf.Max(maxZ, colMaxZ);
                    minY = Mathf.Min(minY, colMinY);
                    maxY = Mathf.Max(maxY, colMaxY);
                }
            }

            if (!foundBounds || maxZ <= minZ + 0.2f || maxZ > 18f || minZ < -18f)
            {
                minY = 0.25f;
                maxY = 1.45f;
                minZ = -2.35f;
                maxZ = 2.15f;
            }

            // Ensure scene-serialized baseline chase offsets keep the raised vertical vantage point
            float baseNearY = Mathf.Max(2.75f, nearOffset.y);
            float baseNearZ = nearOffset.z;
            float baseFarY = Mathf.Max(3.65f, farOffset.y);
            float baseFarZ = farOffset.z;

            var dash = target.GetComponent<MM2.Vehicle.MM2VehicleDashboard>();
            if (dash != null)
            {
                if (dash.HasTrackNearOffset)
                {
                    baseNearZ = Mathf.Min(baseNearZ, dash.TrackNearOffset.z);
                    baseNearY = Mathf.Max(baseNearY, dash.TrackNearOffset.y);
                }
                if (dash.HasTrackFarOffset)
                {
                    baseFarZ = Mathf.Min(baseFarZ, dash.TrackFarOffset.z);
                    baseFarY = Mathf.Max(baseFarY, dash.TrackFarOffset.y);
                }
            }

            // Enforce safe bounds clearances so tall/long vehicles (city bus, double-decker bus, semi)
            // never put ChaseNear/ChaseFar inside the roof or rear overhang, and Bumper sits cleanly ahead of the nose.
            float nearZ = Mathf.Min(baseNearZ, minZ - 2.65f);
            float nearY = Mathf.Max(baseNearY, maxY + 1.15f);
            computedNearOffset = new Vector3(0f, nearY, nearZ);

            float farZ = Mathf.Min(baseFarZ, Mathf.Min(nearZ - 2.2f, minZ - 4.8f));
            float farY = Mathf.Max(baseFarY, maxY + 1.85f);
            computedFarOffset = new Vector3(0f, farY, farZ);

            float bumperHeight = Mathf.Clamp(minY + (maxY - minY) * 0.42f, 0.72f, 1.80f);
            computedBumperOffset = new Vector3(0f, bumperHeight, maxZ + 0.22f);

            computedLookHeight = Mathf.Max(0.85f, (minY + maxY) * 0.52f);
            computedRoofHeight = Mathf.Max(1.45f, maxY + 0.35f);
        }

        private void CaptureCameraDefaults()
        {
            if (cameraDefaultsCaptured) return;
            cachedCamera = GetComponent<Camera>();
            if (cachedCamera != null)
            {
                // Keep Chase/Bumper nearClip >= 0.45m to maximize depth-buffer precision on OpenGL backends
                defaultNearClip = Mathf.Max(0.45f, cachedCamera.nearClipPlane);
                defaultFov = cachedCamera.fieldOfView;
                cachedCamera.nearClipPlane = defaultNearClip;
                cameraDefaultsCaptured = true;
            }
        }

        private void SyncDashboard(bool isPostEventOrbit)
        {
            if (target == null) return;
            var dash = target.GetComponent<MM2.Vehicle.MM2VehicleDashboard>();
            if (dash != null)
            {
                dash.SyncWithCamera(cachedCamera, currentMode, isPostEventOrbit);
            }
        }

        private void RestoreDefaultCameraLens()
        {
            if (cachedCamera == null || !cameraDefaultsCaptured) return;
            if (!Mathf.Approximately(cachedCamera.nearClipPlane, defaultNearClip))
            {
                cachedCamera.nearClipPlane = defaultNearClip;
            }
            if (!Mathf.Approximately(cachedCamera.fieldOfView, defaultFov))
            {
                cachedCamera.fieldOfView = defaultFov;
            }
        }

        private void LateUpdate()
        {
            long _pt = MM2.UI.MM2PerfProfiler.Begin();
            LateUpdateImpl();
            MM2.UI.MM2PerfProfiler.End("ChaseCamera.LateUpdate", _pt);
        }

        private void LateUpdateImpl()
        {
            if (target == null) return;
            CaptureCameraDefaults();

            var raceMgr = MM2.UI.MM2RaceManager.Instance;
            bool isSinking = raceMgr != null && raceMgr.IsSinkingInWater;
            bool isFinished = raceMgr != null && raceMgr.IsRaceFinished;
            bool isTotaled = raceMgr != null && raceMgr.IsPlayerTotaled;
            bool isCruiseZoomingIn = raceMgr != null && raceMgr.IsCruiseRepairZoomingIn;

            if (isSinking || isFinished || isTotaled || isCruiseZoomingIn)
            {
                float smoothT;
                float sideAngleDeg;

                if (isCruiseZoomingIn)
                {
                    // Reverse the zoom-out orbit smoothly back to the normal chase camera after Cruise auto-repair
                    float prog = raceMgr.CruiseRepairZoomInProgress01;
                    float rev = 1f - (prog * prog * (3f - 2f * prog));
                    smoothT = rev;
                    sideAngleDeg = (52f + postEventElapsed * 6.5f) * rev;
                }
                else
                {
                    postEventElapsed += Time.deltaTime;
                    float tZoom = Mathf.Clamp01(postEventElapsed / 2.2f);
                    smoothT = tZoom * tZoom * (3f - 2f * tZoom);
                    sideAngleDeg = Mathf.Lerp(0f, isSinking ? 62f : 52f, smoothT) + (postEventElapsed * 6.5f);
                }

                // Smoothly zoom out and rotate around the car so the camera looks more at the side/three-quarter profile
                // (matching Screenshot 1 for sinking in water and Screenshot 2 for finishing a race / timing out / totaling).
                float startDist = (currentMode == CameraMode.ChaseFar) ? 6.5f : 4.8f;
                float endDist = isSinking ? 10.8f : 9.4f;
                float dist = Mathf.Lerp(startDist, endDist, smoothT);

                float startHeight = (currentMode == CameraMode.ChaseFar) ? 3.05f : 2.25f;
                float endHeight = isSinking ? 4.6f : 4.3f;
                float height = Mathf.Lerp(startHeight, endHeight, smoothT);

                Quaternion orbitRot = Quaternion.Euler(0f, target.eulerAngles.y + sideAngleDeg, 0f);
                Vector3 worldOffset = orbitRot * new Vector3(0f, height, -dist);

                Vector3 focusCenter = target.position;
                if (isSinking)
                {
                    // Keep the camera above the water surface looking down at the sinking car
                    focusCenter.y = Mathf.Max(target.position.y, raceMgr.WaterSurfaceY - 0.6f);
                }

                Vector3 desiredPos = focusCenter + worldOffset;
                if (isSinking)
                {
                    desiredPos.y = Mathf.Max(desiredPos.y, raceMgr.WaterSurfaceY + 3.0f);
                    desiredPos = ResolveCameraPosition(focusCenter, desiredPos, 0f, minDistance: 2.2f, checkGround: false);
                }
                else
                {
                    desiredPos = ResolveCameraPosition(focusCenter, desiredPos, 1.15f, minDistance: 2.2f, checkGround: true);
                }

                float posLerpRate = isCruiseZoomingIn ? 8.5f : 4.5f;
                float rotLerpRate = isCruiseZoomingIn ? 9.0f : 5.0f;

                Vector3 nextPos = Vector3.Lerp(transform.position, desiredPos, Time.deltaTime * posLerpRate);
                transform.position = ResolveCameraPosition(
                    focusCenter,
                    nextPos,
                    1.15f,
                    minDistance: 2.2f,
                    checkGround: !isSinking);

                Vector3 lookTarget = focusCenter + Vector3.up * (isSinking ? 0.45f : 0.75f);
                Vector3 toLook = lookTarget - transform.position;
                if (toLook.sqrMagnitude > 0.001f)
                {
                    Quaternion desiredRot = Quaternion.LookRotation(toLook, Vector3.up);
                    transform.rotation = Quaternion.Slerp(transform.rotation, desiredRot, Time.deltaTime * rotLerpRate);
                }
                RestoreDefaultCameraLens();
                SyncDashboard(isPostEventOrbit: true);
                return;
            }

            postEventElapsed = 0f;
            CheckModeSwitch();
            RefreshVehicleCameraOffsets();

            Vector3 baseOffset;
            switch (currentMode)
            {
                case CameraMode.Bumper:
                    baseOffset = computedBumperOffset;
                    break;
                case CameraMode.ChaseFar:
                    baseOffset = computedFarOffset;
                    break;
                default:
                    baseOffset = computedNearOffset;
                    break;
            }

            // Speed pull-back effect for sensation of speed
            Vector3 vel = (targetRigidbody != null) ? targetRigidbody.linearVelocity : Vector3.zero;
            float speed = vel.magnitude;
            Vector3 dynamicOffset = baseOffset;
            if (currentMode != CameraMode.Bumper)
            {
                dynamicOffset.z -= speed * speedElasticity;
            }

            if (currentMode == CameraMode.PovDash)
            {
                var dash = target.GetComponent<MM2.Vehicle.MM2VehicleDashboard>();
                Vector3 povOffset = dash != null ? dash.PovLocalOffset : new Vector3(0f, 1.22f, 0.52f);
                if (dash != null && !dash.Has3DDashboard)
                {
                    // For vehicles without a 3D _dash.pkg (e.g. MM1 cars), sit cleanly over the hood/windshield
                    povOffset = new Vector3(0f, Mathf.Max(1.28f, povOffset.y), Mathf.Max(0.65f, povOffset.z));
                }

                transform.position = target.TransformPoint(povOffset);
                transform.rotation = target.rotation;

                if (cachedCamera != null)
                {
                    cachedCamera.nearClipPlane = 0.05f;
                    cachedCamera.fieldOfView = dash != null ? dash.PovFieldOfView : 68f;
                }
                SyncDashboard(isPostEventOrbit: false);
                return;
            }

            RestoreDefaultCameraLens();

            if (currentMode == CameraMode.Bumper)
            {
                transform.position = target.TransformPoint(dynamicOffset);
                transform.rotation = target.rotation;
            }
            else
            {
                // Blend camera trailing direction between car heading and horizontal velocity vector (camTrackCS)
                // so when the car kicks its tail out in a drift, the camera reveals the side/three-quarter profile.
                Vector3 carFwdFlat = new Vector3(target.forward.x, 0f, target.forward.z);
                if (carFwdFlat.sqrMagnitude < 0.001f) carFwdFlat = Vector3.forward;
                else carFwdFlat.Normalize();

                Vector3 horizVel = new Vector3(vel.x, 0f, vel.z);
                float horizSpeed = horizVel.magnitude;
                Vector3 trailDir = carFwdFlat;

                if (horizSpeed > 3.5f)
                {
                    Vector3 velDir = horizVel / horizSpeed;
                    float fwdAlign = Mathf.Clamp01((Vector3.Dot(velDir, carFwdFlat) + 0.35f) / 0.65f);
                    float slipBlend = Mathf.Clamp01((horizSpeed - 3.5f) / 10f) * fwdAlign * 0.68f;
                    trailDir = Vector3.Slerp(carFwdFlat, velDir, slipBlend).normalized;
                }

                // Detect downhill slope (both from car pitch and velocity vector) so the camera rises above the
                // hill behind the car and tilts down at an angle even steeper than the car.
                float carDownSlope = Mathf.Max(0f, -target.forward.y);
                float velDownSlope = (speed > 2.5f) ? Mathf.Max(0f, -vel.y / speed) : 0f;
                float rawDownhillSlope = Mathf.Max(carDownSlope, velDownSlope);
                float slopeLerpRate = (rawDownhillSlope > smoothedDownhillSlope) ? 10.0f : 4.5f;
                smoothedDownhillSlope = Mathf.Lerp(smoothedDownhillSlope, rawDownhillSlope, Time.deltaTime * slopeLerpRate);

                float followDist = Mathf.Abs(dynamicOffset.z);
                // Lift camera by the hill rise behind the car PLUS an extra 65% downhill elevation boost
                // so the camera's downward angle is always steeper than the car on downhills.
                float downhillHeightBoost = smoothedDownhillSlope * followDist * 1.65f;
                dynamicOffset.y += downhillHeightBoost;

                Quaternion trailRot = Quaternion.LookRotation(trailDir, Vector3.up);
                Vector3 targetPosition = target.position + trailRot * dynamicOffset;
                targetPosition = ResolveCameraPosition(
                    target.position,
                    targetPosition,
                    baseOffset.y * 0.65f,
                    minDistance: 2.0f,
                    checkGround: true);

                Vector3 nextPos = Vector3.Lerp(transform.position, targetPosition, Time.deltaTime * followPositionDamping);
                transform.position = ResolveCameraPosition(
                    target.position,
                    nextPos,
                    1.15f,
                    minDistance: 2.0f,
                    checkGround: true);

                // Pitch lookTarget down the hill when going downhill (and slightly up on uphills)
                // so the camera looks down over the car's roof onto the downhill road ahead.
                float lookForwardDist = 2.8f;
                float slopePitchY = Mathf.Min(0f, target.forward.y) * lookForwardDist * 1.35f +
                                    Mathf.Max(0f, target.forward.y) * lookForwardDist * 0.65f;
                Vector3 lookTarget = target.position + (trailDir * lookForwardDist) + Vector3.up * (computedLookHeight + slopePitchY);
                Quaternion targetRot = Quaternion.LookRotation(lookTarget - transform.position, Vector3.up);
                transform.rotation = Quaternion.Slerp(transform.rotation, targetRot, Time.deltaTime * followRotationDamping);
            }

            SyncDashboard(isPostEventOrbit: false);
        }

        /// <summary>
        /// Keeps the chase camera above the road/terrain, drops vertically underneath low overhead
        /// obstacles (tunnels, carparks, overpasses, entrance portals) while preserving the horizontal
        /// distance behind the vehicle, and only pulls forward when a vertical wall blocks the view.
        /// </summary>
        private Vector3 ResolveCameraPosition(
            Vector3 focusPos,
            Vector3 camPos,
            float desiredGroundClearance,
            float minDistance,
            bool checkGround)
        {
            Transform carRoot = target != null ? target.root : null;
            const float ceilingClearance = 0.42f;
            const float minFloorClearance = 0.50f;
            const float probeRadius = 0.28f;
            const float wallClearance = 0.38f;

            // Estimate the road elevation at (camPos.x, camPos.z) along the vehicle's current slope
            // so ceiling and floor probes stay inside the driveable corridor on ramps and hills.
            float expectedFloorY = focusPos.y;
            if (target != null && target.up.y > 0.5f)
            {
                Vector3 carFwdFlat = new Vector3(target.forward.x, 0f, target.forward.z);
                if (carFwdFlat.sqrMagnitude > 0.001f)
                {
                    carFwdFlat.Normalize();
                    Vector3 horizOffset = new Vector3(camPos.x - focusPos.x, 0f, camPos.z - focusPos.z);
                    float behindDist = Vector3.Dot(horizOffset, -carFwdFlat);
                    float slopeDelta = Mathf.Clamp(behindDist * (-target.forward.y), -3.5f, 3.5f);
                    expectedFloorY = focusPos.y + slopeDelta;
                }
            }

            float airProbeOffset = Mathf.Clamp(computedRoofHeight * 0.65f, 0.55f, 1.35f);
            Vector3 carCeilOrigin = focusPos + Vector3.up * airProbeOffset;
            Vector3 camCeilOrigin = new Vector3(camPos.x, expectedFloorY + airProbeOffset, camPos.z);

            // Check whether camCeilOrigin is buried inside a rising hill behind the car; if so,
            // do not mistake the underside of the hill for a tunnel ceiling.
            bool camProbeUnderHill = false;
            Vector3 carToCamAir = camCeilOrigin - carCeilOrigin;
            float carToCamAirDist = carToCamAir.magnitude;
            if (carToCamAirDist > 0.2f)
            {
                RaycastHit[] slopeHits = Physics.RaycastAll(
                    carCeilOrigin,
                    carToCamAir / carToCamAirDist,
                    carToCamAirDist,
                    Physics.DefaultRaycastLayers,
                    QueryTriggerInteraction.Ignore);

                for (int i = 0; i < slopeHits.Length; i++)
                {
                    RaycastHit hit = slopeHits[i];
                    if (ShouldIgnoreCameraObstacle(hit.collider, carRoot)) continue;
                    if (hit.normal.y > 0.35f)
                    {
                        camProbeUnderHill = true;
                        break;
                    }
                }
            }

            bool hasCarCeiling;
            float carCeilingY;
            bool hasCamCeiling = false;
            float camCeilingY = 0f;

            bool prevBackfaces = Physics.queriesHitBackfaces;
            Physics.queriesHitBackfaces = true;
            try
            {
                hasCarCeiling = TryFindCeilingAbove(carCeilOrigin, 12.0f, carRoot, out carCeilingY);
                if (!camProbeUnderHill)
                {
                    hasCamCeiling = TryFindCeilingAbove(camCeilOrigin, 12.0f, carRoot, out camCeilingY);
                }
            }
            finally
            {
                Physics.queriesHitBackfaces = prevBackfaces;
            }

            bool hasGroundHit = false;
            float groundY = expectedFloorY;

            if (checkGround)
            {
                // 1. Linecast from above the car to the camera to prevent clipping into steep hill crests behind the car
                Vector3 crestAnchor = focusPos + Vector3.up * computedRoofHeight;
                if (hasCarCeiling)
                {
                    crestAnchor.y = Mathf.Min(crestAnchor.y, carCeilingY - 0.25f);
                }

                Vector3 toCamCrest = camPos - crestAnchor;
                float crestDist = toCamCrest.magnitude;
                if (crestDist > 0.2f)
                {
                    RaycastHit[] lineHits = Physics.SphereCastAll(
                        crestAnchor,
                        probeRadius,
                        toCamCrest / crestDist,
                        crestDist,
                        Physics.DefaultRaycastLayers,
                        QueryTriggerInteraction.Ignore);

                    for (int i = 0; i < lineHits.Length; i++)
                    {
                        RaycastHit hit = lineHits[i];
                        if (ShouldIgnoreCameraObstacle(hit.collider, carRoot)) continue;
                        if (hit.normal.y > 0.35f)
                        {
                            if (hasCamCeiling && hit.point.y >= camCeilingY - 0.35f) continue;
                            if (!hasGroundHit || hit.point.y > groundY)
                            {
                                groundY = hit.point.y;
                                hasGroundHit = true;
                            }
                        }
                    }
                }

                // 2. Vertical raycast downward at (camPos.x, camPos.z).
                // When a ceiling exists overhead, start strictly BELOW the ceiling so tunnel roofs,
                // overpasses, and upper carpark decks are never mistaken for the road beneath the camera.
                float rayTopY = hasCamCeiling
                    ? (camCeilingY - 0.10f)
                    : Mathf.Max(camPos.y + 4.0f, expectedFloorY + 6.0f);
                float maxValidGroundY = hasCamCeiling
                    ? (camCeilingY - 0.50f)
                    : (expectedFloorY + 5.0f);
                float rayLength = hasCamCeiling ? 12.0f : 16.0f;

                RaycastHit[] downHits = Physics.RaycastAll(
                    new Vector3(camPos.x, rayTopY, camPos.z),
                    Vector3.down,
                    rayLength,
                    Physics.DefaultRaycastLayers,
                    QueryTriggerInteraction.Ignore);

                for (int i = 0; i < downHits.Length; i++)
                {
                    RaycastHit hit = downHits[i];
                    if (ShouldIgnoreCameraObstacle(hit.collider, carRoot)) continue;
                    if (hit.normal.y > 0.35f && hit.point.y < maxValidGroundY)
                    {
                        if (!hasGroundHit || hit.point.y > groundY)
                        {
                            groundY = hit.point.y;
                            hasGroundHit = true;
                        }
                    }
                }

                if (hasGroundHit)
                {
                    float effectiveClearance = desiredGroundClearance;
                    if (hasCamCeiling)
                    {
                        float availableHeadroom = (camCeilingY - groundY) - ceilingClearance;
                        effectiveClearance = Mathf.Min(desiredGroundClearance, Mathf.Max(minFloorClearance, availableHeadroom));
                    }

                    float requiredY = groundY + effectiveClearance;
                    if (camPos.y < requiredY) camPos.y = requiredY;
                }
            }

            // Clamp vertically underneath any ceiling directly above the camera without changing horizontal distance.
            if (hasCamCeiling)
            {
                float maxAllowedY = camCeilingY - ceilingClearance;
                float floorBoundY = (hasGroundHit ? groundY : expectedFloorY) + minFloorClearance;
                if (maxAllowedY < floorBoundY)
                {
                    // Extremely tight gap: center vertically between floor and ceiling
                    maxAllowedY = (camCeilingY + (hasGroundHit ? groundY : expectedFloorY)) * 0.5f;
                }

                if (camPos.y > maxAllowedY)
                {
                    camPos.y = maxAllowedY;
                }
            }

            // 3. Check line-of-sight from the vehicle anchor to the camera.
            // If an overhead obstacle (tunnel portal, low bridge, sloped ramp ceiling) blocks the ray,
            // drop the camera vertically at the same horizontal distance before ever pulling it forward.
            Vector3 anchor = focusPos + Vector3.up * Mathf.Max(1.15f, computedLookHeight);
            if (hasCarCeiling)
            {
                anchor.y = Mathf.Min(anchor.y, carCeilingY - 0.25f);
            }

            Vector3 toCam = camPos - anchor;
            float dist = toCam.magnitude;
            if (dist <= 0.25f) return camPos;

            Physics.queriesHitBackfaces = true;
            try
            {
                if (!HasCameraObstruction(anchor, camPos, carRoot, probeRadius, out float highDist, out Vector3 highNormal))
                {
                    return camPos;
                }

                float minCamY = Mathf.Min((hasGroundHit ? groundY : expectedFloorY) + minFloorClearance, anchor.y);
                if (camPos.y > minCamY + 0.05f)
                {
                    Vector3 lowCandidate = new Vector3(camPos.x, minCamY, camPos.z);
                    bool lowBlocked = HasCameraObstruction(anchor, lowCandidate, carRoot, probeRadius, out float lowDist, out Vector3 lowNormal);

                    if (!lowBlocked)
                    {
                        // Pure overhead obstacle: drop vertically while keeping the exact same distance behind the car.
                        camPos.y = FindHighestClearY(anchor, camPos.x, camPos.z, minCamY, camPos.y, carRoot, probeRadius);
                        return camPos;
                    }

                    if (lowDist > highDist + 0.35f)
                    {
                        // Both a closer overhead obstacle and a further wall/pillar: pull horizontally only
                        // to the wall distance, then drop vertically underneath the overhead obstacle.
                        Vector3 toLow = lowCandidate - anchor;
                        float lowTotalDist = toLow.magnitude;
                        if (lowTotalDist > 0.25f)
                        {
                            Vector3 lowDir = toLow / lowTotalDist;
                            float safeLowDist = Mathf.Min(lowDist, Mathf.Max(minDistance, lowDist - wallClearance));
                            Vector3 pulledLow = anchor + lowDir * safeLowDist;
                            Vector3 horizNudge = new Vector3(lowNormal.x, 0f, lowNormal.z);
                            if (horizNudge.sqrMagnitude > 1e-4f)
                            {
                                horizNudge.Normalize();
                                if (Vector3.Dot(horizNudge, -lowDir) > 0f) pulledLow += horizNudge * 0.12f;
                                else pulledLow -= horizNudge * 0.12f;
                            }

                            float clearY = FindHighestClearY(anchor, pulledLow.x, pulledLow.z, pulledLow.y, camPos.y, carRoot, probeRadius);
                            return new Vector3(pulledLow.x, clearY, pulledLow.z);
                        }
                    }
                }

                // True vertical wall/building/terrain obstruction behind the car: pull forward in front of it.
                Vector3 dir = toCam / dist;
                float clampedDist = Mathf.Max(minDistance, highDist - wallClearance);
                clampedDist = Mathf.Min(clampedDist, highDist);
                camPos = anchor + dir * clampedDist;

                // Nudge slightly away from the surface normal so the camera near clip plane doesn't peek inside the wall
                if (Vector3.Dot(highNormal, -dir) > 0f)
                {
                    camPos += highNormal * 0.12f;
                }
                else
                {
                    camPos -= highNormal * 0.12f;
                }
            }
            finally
            {
                Physics.queriesHitBackfaces = prevBackfaces;
            }

            return camPos;
        }

        private static bool TryFindCeilingAbove(Vector3 origin, float maxHeight, Transform carRoot, out float ceilingY)
        {
            ceilingY = float.MaxValue;
            bool found = false;

            RaycastHit[] upHits = Physics.RaycastAll(
                origin,
                Vector3.up,
                maxHeight,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore);

            for (int i = 0; i < upHits.Length; i++)
            {
                RaycastHit hit = upHits[i];
                if (ShouldIgnoreCameraObstacle(hit.collider, carRoot)) continue;
                // Require a ceiling/roof/overpass surface rather than grazing a vertical wall
                if (Mathf.Abs(hit.normal.y) < 0.25f) continue;
                if (hit.point.y <= origin.y + 0.05f) continue;
                if (hit.point.y < ceilingY)
                {
                    ceilingY = hit.point.y;
                    found = true;
                }
            }

            return found;
        }

        private static bool HasCameraObstruction(
            Vector3 anchor,
            Vector3 candidate,
            Transform carRoot,
            float probeRadius,
            out float closestHitDist,
            out Vector3 closestHitNormal)
        {
            Vector3 toCand = candidate - anchor;
            float dist = toCand.magnitude;
            closestHitDist = dist;
            closestHitNormal = dist > 1e-4f ? (-toCand / dist) : Vector3.forward;
            if (dist <= 0.25f) return false;

            Vector3 dir = toCand / dist;
            bool foundObstacle = false;

            // 1. Raycast catches single-sided building walls, tunnel roofs, or terrain faces even at very close range
            RaycastHit[] rayHits = Physics.RaycastAll(
                anchor,
                dir,
                dist,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore);

            for (int i = 0; i < rayHits.Length; i++)
            {
                RaycastHit hit = rayHits[i];
                if (ShouldIgnoreCameraObstacle(hit.collider, carRoot)) continue;
                if (hit.distance < closestHitDist)
                {
                    closestHitDist = hit.distance;
                    closestHitNormal = hit.normal;
                    foundObstacle = true;
                }
            }

            // 2. SphereCast keeps a safety margin around the camera lens near ceilings, ledges, and building corners
            RaycastHit[] sphereHits = Physics.SphereCastAll(
                anchor,
                probeRadius,
                dir,
                dist,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore);

            for (int i = 0; i < sphereHits.Length; i++)
            {
                RaycastHit hit = sphereHits[i];
                if (ShouldIgnoreCameraObstacle(hit.collider, carRoot)) continue;
                if (hit.distance < closestHitDist)
                {
                    closestHitDist = hit.distance;
                    closestHitNormal = hit.normal;
                    foundObstacle = true;
                }
            }

            return foundObstacle;
        }

        private static float FindHighestClearY(
            Vector3 anchor,
            float camX,
            float camZ,
            float minY,
            float maxY,
            Transform carRoot,
            float probeRadius)
        {
            float lo = minY;
            float hi = maxY;
            for (int iter = 0; iter < 6; iter++)
            {
                float mid = (lo + hi) * 0.5f;
                Vector3 testPos = new Vector3(camX, mid, camZ);
                if (!HasCameraObstruction(anchor, testPos, carRoot, probeRadius, out _, out _))
                {
                    lo = mid;
                }
                else
                {
                    hi = mid;
                }
            }

            // Leave a small headroom cushion below the obstacle so the top of the frustum stays clear
            return Mathf.Max(minY, lo - 0.08f);
        }

        private static bool ShouldIgnoreCameraObstacle(Collider col, Transform carRoot)
        {
            if (col == null) return true;
            if (carRoot != null && col.transform.root == carRoot) return true;
            // Ignore dynamic vehicles (traffic, cops, opponents) and breakable sidewalk props
            if (col.attachedRigidbody != null) return true;
            if (col.GetComponentInParent<MM2.Archive.MM2BangerProp>() != null) return true;
            return false;
        }

        private void CheckModeSwitch()
        {
            if (MM2.UI.MM2Input.WasCameraSwitchPressedThisFrame())
            {
                currentMode = (CameraMode)(((int)currentMode + 1) % 4);
            }
        }
    }
}
