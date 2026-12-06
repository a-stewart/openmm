using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEngine;
using MM2.Vehicle;

namespace MM2.Archive
{
    /// <summary>
    /// Populates ambient city life from MM2 `.pathset` files:
    /// - Animated bay/river ferries (`<map>_ferry.pathset`) with 3D spatial engine & horn audio
    /// - Animated sailboats, sailboards, tugs, water taxis, and ducks (`<map>_sailboat.pathset`)
    /// - Curbside parked vehicles (`<map>_parkedcar*.pathset`) that wake into dynamic rigidbodies when struck
    /// </summary>
    public static class MM2AmbientCityLife
    {
        public struct PathsetRecord
        {
            public string Name;
            public List<Vector3> UnityPoints;
        }

        private static readonly string[] DefaultSailboatModels =
        {
            "giz_sailboat01_f",
            "sp_sailboat01_f",
            "ap_sailboat01_f",
            "giz_sailboard01_f",
            "giz_tug01_l",
            "giz_watertaxi01_l"
        };

        /// <summary>
        /// Parses a binary `PTH1` `.pathset` file into world-space Unity waypoints (`(-x, y, z)`).
        /// </summary>
        public static List<PathsetRecord> ParsePathset(string virtualPath)
        {
            var records = new List<PathsetRecord>();
            if (string.IsNullOrEmpty(virtualPath)) return records;

            byte[] data = MM2ArchiveSystem.ReadFileBytes(virtualPath);
            if (data == null || data.Length < 12) return records;
            if (data[0] != 'P' || data[1] != 'T' || data[2] != 'H' || data[3] != '1') return records;

            uint nPaths = BitConverter.ToUInt32(data, 4);
            int off = 12;

            for (uint p = 0; p < nPaths && off + 44 <= data.Length; p++)
            {
                int nul = 0;
                while (nul < 32 && data[off + nul] != 0) nul++;
                string recName = nul > 0
                    ? Encoding.ASCII.GetString(data, off, nul).Trim().ToLowerInvariant()
                    : string.Empty;
                uint nPts = BitConverter.ToUInt32(data, off + 32);
                off += 44;

                if (nPts > 512u) break;

                var pts = new List<Vector3>((int)nPts);
                for (uint i = 0; i < nPts && off + 16 <= data.Length; i++)
                {
                    float x = BitConverter.ToSingle(data, off);
                    float y = BitConverter.ToSingle(data, off + 4);
                    float z = BitConverter.ToSingle(data, off + 8);
                    off += 16;

                    if (float.IsNaN(x) || float.IsNaN(y) || float.IsNaN(z) ||
                        float.IsInfinity(x) || float.IsInfinity(y) || float.IsInfinity(z) ||
                        Mathf.Abs(x) > 10000f || Mathf.Abs(y) > 1000f || Mathf.Abs(z) > 10000f)
                    {
                        continue;
                    }

                    // AGE (x, y, z) -> Unity city world (-x, y, z)
                    pts.Add(new Vector3(-x, y, z));
                }

                if (pts.Count > 0)
                {
                    records.Add(new PathsetRecord { Name = recName, UnityPoints = pts });
                }
            }

            return records;
        }

        /// <summary>
        /// Spawns animated maritime vessels (ferries, sailboats, tugs, water taxis, sailboards, ducks)
        /// from a `.pathset` file under <paramref name="parentRoot"/>.
        /// </summary>
        public static int SpawnMaritimePathset(
            string virtualPath,
            Transform parentRoot,
            bool isFerryPathset,
            int seed,
            float waterLevelY = -2.0f)
        {
            if (parentRoot == null || !MM2ArchiveSystem.FileExists(virtualPath)) return 0;

            List<PathsetRecord> records = ParsePathset(virtualPath);
            if (records.Count == 0) return 0;

            var rng = new System.Random(seed);
            var availableBoats = DiscoverAvailableSailboats();
            int spawned = 0;

            for (int r = 0; r < records.Count; r++)
            {
                PathsetRecord rec = records[r];
                if (rec.UnityPoints == null || rec.UnityPoints.Count < 2) continue;

                string pkgName = ResolveVesselPkgName(rec.Name, isFerryPathset, availableBoats, rng);
                if (string.IsNullOrEmpty(pkgName) || !MM2RuntimePkgLoader.HasMm2PkgModel(pkgName))
                {
                    continue;
                }

                GameObject vesselGo = new GameObject($"AmbientVessel_{pkgName}_{r}");
                vesselGo.transform.SetParent(parentRoot, false);

                GameObject hullPivot = new GameObject("HullPivot");
                hullPivot.transform.SetParent(vesselGo.transform, false);
                hullPivot.transform.localPosition = Vector3.zero;
                hullPivot.transform.localRotation = Quaternion.identity;

                if (!MM2RuntimePkgLoader.BuildRuntimePropOrTrainVisuals(pkgName, 0, hullPivot.transform, out _))
                {
                    UnityEngine.Object.Destroy(vesselGo);
                    continue;
                }

                bool isFerry = pkgName.Contains("ferry");
                bool isDuck = pkgName.Contains("duck");
                bool isSailboard = pkgName.Contains("sailboard");
                bool isTugOrTaxi = pkgName.Contains("tug") || pkgName.Contains("watertaxi");

                // Align long axis along +Z if authored along X, then center horizontally and float
                // the hull bottom right at the waterline (many MM2 boat/ferry .pkg meshes have negative
                // Y vertices extending 1m-7m below origin and large horizontal CG offsets).
                Bounds b = ComputeLocalBounds(vesselGo.transform);
                if (b.size.x > b.size.z * 1.4f)
                {
                    hullPivot.transform.localRotation = Quaternion.Euler(0f, 90f, 0f);
                    b = ComputeLocalBounds(vesselGo.transform);
                }

                float draft = isFerry ? 0.35f
                    : isTugOrTaxi ? 0.30f
                    : isDuck ? 0.03f
                    : 0.12f;
                hullPivot.transform.localPosition = new Vector3(-b.center.x, -b.min.y - draft, -b.center.z);

                float cruiseSpeed = isFerry ? 5.6f
                    : isDuck ? 1.1f
                    : isTugOrTaxi ? 4.8f
                    : isSailboard ? 4.2f
                    : 3.5f;
                cruiseSpeed *= (float)(0.85 + rng.NextDouble() * 0.30);

                // Add a solid deck/hull collider on ferries so cars jumping from piers can land on them
                if (isFerry)
                {
                    Bounds centeredBounds = ComputeLocalBounds(vesselGo.transform);
                    if (centeredBounds.size.sqrMagnitude > 0.1f)
                    {
                        BoxCollider box = vesselGo.AddComponent<BoxCollider>();
                        box.center = centeredBounds.center;
                        box.size = centeredBounds.size;
                    }
                }

                // Ensure every waypoint sits at or above the city water plane so vessels never submerge
                Vector3[] surfaceWaypoints = new Vector3[rec.UnityPoints.Count];
                for (int i = 0; i < rec.UnityPoints.Count; i++)
                {
                    Vector3 pt = rec.UnityPoints[i];
                    surfaceWaypoints[i] = new Vector3(pt.x, Mathf.Max(pt.y, waterLevelY), pt.z);
                }

                var mover = vesselGo.AddComponent<MM2MaritimeVessel>();
                mover.Initialize(
                    surfaceWaypoints,
                    cruiseSpeed,
                    bobAmplitude: isFerry ? 0.14f : (isDuck ? 0.05f : 0.20f),
                    rollAmplitudeDeg: isFerry ? 1.1f : (isDuck ? 3.2f : 3.8f),
                    phaseOffset: (float)(rng.NextDouble() * Mathf.PI * 2.0),
                    enableFerryAudio: isFerry);

                spawned++;
            }

            return spawned;
        }

        /// <summary>
        /// Spawns animated river vessels along an MM1 `city/<map>/anim_boat.csv` river spline
        /// (e.g. Chicago River), ping-ponging cleanly along the water channel independent of TrafficDensity.
        /// Gracefully skips if no compatible vessel model is present in the mounted archives.
        /// </summary>
        public static int SpawnMm1RiverBoatsFromCsv(
            string virtualPath,
            Transform parentRoot,
            float riverWaterLevelY = -5.0f,
            int vesselCount = 2)
        {
            if (parentRoot == null || string.IsNullOrEmpty(virtualPath)) return 0;
            string csvText = MM2ArchiveSystem.ReadFileText(virtualPath);
            if (string.IsNullOrEmpty(csvText)) return 0;

            var pts = new List<Vector3>(32);
            string[] lines = csvText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                string[] cols = line.Split(',');
                if (cols.Length < 3) continue;

                if (float.TryParse(cols[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float x) &&
                    float.TryParse(cols[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float y) &&
                    float.TryParse(cols[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float z))
                {
                    Vector3 uPt = new Vector3(-x, riverWaterLevelY, z);
                    if (pts.Count == 0 || (pts[pts.Count - 1] - uPt).sqrMagnitude > 0.25f)
                    {
                        pts.Add(uPt);
                    }
                }
            }
            if (pts.Count < 2) return 0;

            var candidateModels = new List<string>(3);
            if (MM2RuntimePkgLoader.HasMm2PkgModel("giz_tug01_l")) candidateModels.Add("giz_tug01_l");
            if (MM2RuntimePkgLoader.HasMm2PkgModel("giz_watertaxi01_l")) candidateModels.Add("giz_watertaxi01_l");
            if (MM2RuntimePkgLoader.HasMm2PkgModel("giz_carferry01_l")) candidateModels.Add("giz_carferry01_l");
            if (candidateModels.Count == 0) return 0;

            Vector3[] waypoints = pts.ToArray();
            int spawned = 0;
            int count = Mathf.Clamp(vesselCount, 1, 4);

            for (int i = 0; i < count; i++)
            {
                string pkgName = candidateModels[i % candidateModels.Count];
                GameObject vesselGo = new GameObject($"AmbientRiverVessel_{pkgName}_{i}");
                vesselGo.transform.SetParent(parentRoot, false);

                GameObject hullPivot = new GameObject("HullPivot");
                hullPivot.transform.SetParent(vesselGo.transform, false);
                hullPivot.transform.localPosition = Vector3.zero;
                hullPivot.transform.localRotation = Quaternion.identity;

                if (!MM2RuntimePkgLoader.BuildRuntimePropOrTrainVisuals(pkgName, 0, hullPivot.transform, out _))
                {
                    UnityEngine.Object.Destroy(vesselGo);
                    continue;
                }

                Bounds b = ComputeLocalBounds(vesselGo.transform);
                if (b.size.x > b.size.z * 1.4f)
                {
                    hullPivot.transform.localRotation = Quaternion.Euler(0f, 90f, 0f);
                    b = ComputeLocalBounds(vesselGo.transform);
                }

                hullPivot.transform.localPosition = new Vector3(-b.center.x, -b.min.y - 0.30f, -b.center.z);

                var mover = vesselGo.AddComponent<MM2MaritimeVessel>();
                float phaseOffset = ((i + 0.25f) / count) * Mathf.PI * 2f;
                mover.Initialize(
                    waypoints,
                    cruiseSpeedMs: 4.6f + i * 0.45f,
                    bobAmplitude: 0.14f,
                    rollAmplitudeDeg: 1.8f,
                    phaseOffset: phaseOffset,
                    enableFerryAudio: i == 0,
                    forceOpenPingPong: true,
                    waitForDrawbridges: true,
                    vesselHalfLength: Mathf.Max(3.5f, b.extents.z));
                spawned++;
            }

            return spawned;
        }

        /// <summary>
        /// Populates curbside parked vehicles along `<map>_parkedcar*.pathset` segments.
        /// </summary>
        public static int SpawnParkedCarsFromPathset(
            string virtualPath,
            Transform parentRoot,
            string mapName,
            int maxParkedCars = 28)
        {
            if (parentRoot == null || !MM2ArchiveSystem.FileExists(virtualPath)) return 0;

            List<PathsetRecord> records = ParsePathset(virtualPath);
            if (records.Count == 0) return 0;

            List<string> candidateModels = DiscoverParkedCarModels(mapName);
            if (candidateModels.Count == 0) return 0;

            GameObject parkedRoot = new GameObject("MM2_ParkedCars");
            parkedRoot.transform.SetParent(parentRoot, false);

            var rng = new System.Random((mapName ?? "city").GetHashCode() ^ 0x4A2B1C3D);

            // Avoid placing a parked car directly on top of the player spawn point
            Vector3 playerPos = Vector3.zero;
            bool hasPlayer = false;
            var playerCar = UnityEngine.Object.FindFirstObjectByType<ArcadeVehicleController>();
            if (playerCar != null)
            {
                playerPos = playerCar.transform.position;
                hasPlayer = true;
            }

            var placedPositions = new List<Vector3>(maxParkedCars);
            var spawnedCars = new List<GameObject>(maxParkedCars);
            int spawned = 0;

            for (int r = 0; r < records.Count && spawned < maxParkedCars; r++)
            {
                List<Vector3> pts = records[r].UnityPoints;
                if (pts == null || pts.Count < 2) continue;

                for (int s = 0; s + 1 < pts.Count && spawned < maxParkedCars; s++)
                {
                    Vector3 a = pts[s];
                    Vector3 b = pts[s + 1];
                    Vector3 delta = b - a;
                    float segLen = new Vector3(delta.x, 0f, delta.z).magnitude;
                    if (segLen < 6.0f) continue;

                    Vector3 dir = new Vector3(delta.x, 0f, delta.z) / segLen;
                    float cursor = 3.2f + (float)(rng.NextDouble() * 1.8);

                    while (cursor <= segLen - 3.2f && spawned < maxParkedCars)
                    {
                        float step = 8.2f + (float)(rng.NextDouble() * 2.4);

                        // Leave realistic empty parking gaps (~35% of slots empty)
                        if (rng.NextDouble() < 0.35)
                        {
                            cursor += step;
                            continue;
                        }

                        Vector3 basePos = Vector3.Lerp(a, b, cursor / segLen);
                        cursor += step;

                        if (hasPlayer && (basePos - playerPos).sqrMagnitude < 144f) continue;

                        bool tooClose = false;
                        for (int k = 0; k < placedPositions.Count; k++)
                        {
                            if ((placedPositions[k] - basePos).sqrMagnitude < 32f)
                            {
                                tooClose = true;
                                break;
                            }
                        }
                        if (tooClose) continue;

                        // Validate flat static road/curb surface at both front and rear axle positions
                        if (!TrySampleStaticGround(basePos, out Vector3 groundPos, out Vector3 groundNormal) ||
                            !TrySampleStaticGround(basePos + dir * 1.5f, out Vector3 frontPos, out _) ||
                            !TrySampleStaticGround(basePos - dir * 1.5f, out Vector3 rearPos, out _))
                        {
                            continue;
                        }
                        if (groundNormal.y < 0.88f || Mathf.Abs(frontPos.y - rearPos.y) > 0.35f)
                        {
                            continue;
                        }
                        groundPos.y = Mathf.Max(groundPos.y, (frontPos.y + rearPos.y) * 0.5f) + 0.04f;

                        string pkgName = candidateModels[rng.Next(candidateModels.Count)];
                        MM2RuntimePkgLoader.ParsedPkg pkg = MM2RuntimePkgLoader.LoadPkg(pkgName);
                        if (pkg == null) continue;

                        int pjIndex = rng.Next(Mathf.Max(1, pkg.NumPaintjobs));

                        GameObject carGo = new GameObject($"ParkedCar_{pkgName}_{spawned}");
                        carGo.transform.SetParent(parkedRoot.transform, false);

                        if (!MM2RuntimePkgLoader.BuildRuntimeVehicleVisuals(
                            pkgName,
                            pjIndex,
                            carGo.transform,
                            out _,
                            out _,
                            out _,
                            out _,
                            out _,
                            out _,
                            out _,
                            out _,
                            out _,
                            out _,
                            buildDetachableParts: false))
                        {
                            UnityEngine.Object.Destroy(carGo);
                            continue;
                        }

                        // Parked cars have their lights off — remove unused light meshes and wheel shadow casters for high FPS
                        Transform lightsTf = carGo.transform.Find("VehicleLights");
                        if (lightsTf != null) UnityEngine.Object.Destroy(lightsTf.gameObject);

                        Transform wheelsTf = carGo.transform.Find("VisualWheels");
                        if (wheelsTf != null)
                        {
                            MeshRenderer[] wheelRenderers = wheelsTf.GetComponentsInChildren<MeshRenderer>(true);
                            for (int w = 0; w < wheelRenderers.Length; w++)
                            {
                                if (wheelRenderers[w] != null)
                                {
                                    wheelRenderers[w].shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                                }
                            }
                        }

                        // Align to curb direction and slope normal, slight natural parking yaw variance
                        float yawJitter = (float)(rng.NextDouble() * 3.0 - 1.5);
                        Vector3 projectedFwd = Vector3.ProjectOnPlane(dir, groundNormal);
                        if (projectedFwd.sqrMagnitude < 0.001f) projectedFwd = dir;
                        Quaternion rot = Quaternion.LookRotation(projectedFwd.normalized, groundNormal) * Quaternion.Euler(0f, yawJitter, 0f);
                        carGo.transform.SetPositionAndRotation(groundPos, rot);

                        Bounds localBounds = ComputeLocalBounds(carGo.transform);
                        BoxCollider box = carGo.AddComponent<BoxCollider>();
                        box.center = new Vector3(localBounds.center.x, Mathf.Max(0.45f, localBounds.center.y), localBounds.center.z);
                        box.size = new Vector3(
                            Mathf.Clamp(localBounds.size.x, 1.5f, 2.5f),
                            Mathf.Clamp(localBounds.size.y, 1.15f, 2.5f),
                            Mathf.Clamp(localBounds.size.z, 3.3f, 5.8f));

                        Rigidbody rb = carGo.AddComponent<Rigidbody>();
                        rb.mass = 1450f;
                        rb.isKinematic = true;
                        rb.linearDamping = 0.7f;
                        rb.angularDamping = 1.2f;
                        rb.interpolation = RigidbodyInterpolation.Interpolate;

                        carGo.AddComponent<MM2ParkedCar>();

                        placedPositions.Add(groundPos);
                        spawnedCars.Add(carGo);
                        spawned++;
                    }
                }
            }

            if (spawned == 0)
            {
                UnityEngine.Object.Destroy(parkedRoot);
            }
            else
            {
                var culler = parkedRoot.AddComponent<MM2ParkedCarDistanceCuller>();
                culler.Initialize(spawnedCars.ToArray(), cullDistance: 145f);
            }

            return spawned;
        }

        private static bool TrySampleStaticGround(Vector3 probePos, out Vector3 point, out Vector3 normal)
        {
            point = probePos;
            normal = Vector3.up;
            RaycastHit[] hits = Physics.RaycastAll(
                probePos + Vector3.up * 3.5f,
                Vector3.down,
                8.5f,
                Physics.DefaultRaycastLayers,
                QueryTriggerInteraction.Ignore);

            float bestY = float.MinValue;
            bool found = false;
            for (int i = 0; i < hits.Length; i++)
            {
                Collider col = hits[i].collider;
                if (col == null || col.attachedRigidbody != null) continue;
                if (hits[i].normal.y < 0.70f) continue;
                if (hits[i].point.y > bestY)
                {
                    bestY = hits[i].point.y;
                    point = hits[i].point;
                    normal = hits[i].normal;
                    found = true;
                }
            }
            return found;
        }

        private static List<string> DiscoverAvailableSailboats()
        {
            var list = new List<string>();
            for (int i = 0; i < DefaultSailboatModels.Length; i++)
            {
                if (MM2RuntimePkgLoader.HasMm2PkgModel(DefaultSailboatModels[i]))
                {
                    list.Add(DefaultSailboatModels[i]);
                }
            }
            return list;
        }

        private static string ResolveVesselPkgName(
            string rawName,
            bool isFerryPathset,
            List<string> availableBoats,
            System.Random rng)
        {
            if (!string.IsNullOrEmpty(rawName) &&
                !rawName.StartsWith("path", StringComparison.OrdinalIgnoreCase) &&
                MM2RuntimePkgLoader.HasMm2PkgModel(rawName))
            {
                return rawName;
            }

            if (isFerryPathset)
            {
                if (MM2RuntimePkgLoader.HasMm2PkgModel("giz_carferry01_l")) return "giz_carferry01_l";
                if (MM2RuntimePkgLoader.HasMm2PkgModel("giz_carferry01_f")) return "giz_carferry01_f";
                return null;
            }

            if (availableBoats.Count > 0)
            {
                return availableBoats[rng.Next(availableBoats.Count)];
            }
            return null;
        }

        private static List<string> DiscoverParkedCarModels(string mapName)
        {
            var preferred = new List<string>();
            var fallback = new List<string>();
            string mapLower = (mapName ?? "").ToLowerInvariant();
            bool isLondon = mapLower.Contains("london");
            bool isSf = mapLower.Contains("sf") || mapLower.Contains("sanfran");

            List<string> pkgFiles = MM2ArchiveSystem.GetFilesWithPrefixAndExtension("geometry/", ".pkg");
            if (pkgFiles != null)
            {
                for (int i = 0; i < pkgFiles.Count; i++)
                {
                    string vPath = pkgFiles[i];
                    int slash = vPath.LastIndexOf('/');
                    string fileName = slash >= 0 ? vPath.Substring(slash + 1) : vPath;
                    if (fileName.Length <= 4) continue;
                    string stem = fileName.Substring(0, fileName.Length - 4).ToLowerInvariant();

                    if (!stem.StartsWith("va_")) continue;
                    // Exclude rail vehicles, buses, heavy semis, and boats from curbside parking
                    if (stem.Contains("bus") || stem.Contains("cable") || stem.Contains("ug_") ||
                        stem.Contains("train") || stem.Contains("semi") || stem.Contains("truck") ||
                        stem.Contains("limo") || stem.Contains("ferry") || stem.Contains("boat"))
                    {
                        continue;
                    }

                    if ((isLondon && (stem.EndsWith("_l") || stem.EndsWith("_s"))) ||
                        (isSf && (stem.EndsWith("_f") || stem.EndsWith("_s"))) ||
                        (!isLondon && !isSf))
                    {
                        preferred.Add(stem);
                    }
                    else
                    {
                        fallback.Add(stem);
                    }
                }
            }

            return preferred.Count > 0 ? preferred : fallback;
        }

        private static Bounds ComputeLocalBounds(Transform root)
        {
            MeshFilter[] filters = root.GetComponentsInChildren<MeshFilter>(true);
            bool hasBounds = false;
            Bounds combined = new Bounds(Vector3.zero, Vector3.zero);
            Matrix4x4 invRoot = root.worldToLocalMatrix;

            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter mf = filters[i];
                if (mf == null || mf.sharedMesh == null) continue;
                Bounds mb = mf.sharedMesh.bounds;
                Matrix4x4 mat = invRoot * mf.transform.localToWorldMatrix;

                Vector3 c = mb.center;
                Vector3 e = mb.extents;
                for (int sx = -1; sx <= 1; sx += 2)
                {
                    for (int sy = -1; sy <= 1; sy += 2)
                    {
                        for (int sz = -1; sz <= 1; sz += 2)
                        {
                            Vector3 pt = mat.MultiplyPoint3x4(c + new Vector3(e.x * sx, e.y * sy, e.z * sz));
                            if (!hasBounds)
                            {
                                combined = new Bounds(pt, Vector3.zero);
                                hasBounds = true;
                            }
                            else
                            {
                                combined.Encapsulate(pt);
                            }
                        }
                    }
                }
            }

            return hasBounds ? combined : new Bounds(new Vector3(0f, 0.7f, 0f), new Vector3(1.8f, 1.4f, 4.2f));
        }
    }

    /// <summary>
    /// Smoothly patrols a maritime vessel (ferry, sailboat, tug, water taxi, sailboard, duck)
    /// along its `.pathset` waypoints with gentle wave heave & roll and optional 3D ferry audio.
    /// </summary>
    public sealed class MM2MaritimeVessel : MonoBehaviour
    {
        private static readonly List<MM2MaritimeVessel> ActiveRiverVessels = new List<MM2MaritimeVessel>(8);

        private Vector3[] waypoints;
        private float speedMs = 4f;
        private float currentSpeedMs = 4f;
        private float bobAmp = 0.2f;
        private float rollAmpDeg = 3f;
        private float phase;
        private bool closedLoop;
        private bool waitForDrawbridges;
        private float halfLength = 6f;
        private int currentSeg;
        private float segProgress;
        private int direction = 1;
        private float currentYawDeg;

        private AudioSource engineAudio;
        private AudioSource hornAudio;
        private AudioClip hornClip;
        private float nextHornTime;

        private void OnDisable()
        {
            ActiveRiverVessels.Remove(this);
        }

        private void OnDestroy()
        {
            ActiveRiverVessels.Remove(this);
        }

        public void Initialize(
            Vector3[] points,
            float cruiseSpeedMs,
            float bobAmplitude,
            float rollAmplitudeDeg,
            float phaseOffset,
            bool enableFerryAudio,
            bool forceOpenPingPong = false,
            bool waitForDrawbridges = false,
            float vesselHalfLength = 6f)
        {
            waypoints = points;
            speedMs = Mathf.Max(0.5f, cruiseSpeedMs);
            currentSpeedMs = speedMs;
            bobAmp = bobAmplitude;
            rollAmpDeg = rollAmplitudeDeg;
            phase = phaseOffset;
            this.waitForDrawbridges = waitForDrawbridges;
            halfLength = Mathf.Clamp(vesselHalfLength, 2.5f, 22f);

            if (waitForDrawbridges && !ActiveRiverVessels.Contains(this))
            {
                ActiveRiverVessels.Add(this);
            }

            if (waypoints == null || waypoints.Length < 2) return;

            // Treat >= 4-point routes (or routes whose ends are close) as closed loops unless explicitly open ping-pong
            float endGap = Vector3.Distance(waypoints[0], waypoints[waypoints.Length - 1]);
            closedLoop = !forceOpenPingPong && (waypoints.Length >= 4 || endGap < 45f);

            // Start staggered along the route so multiple vessels don't bunch up
            currentSeg = Mathf.FloorToInt((phaseOffset / (Mathf.PI * 2f)) * (waypoints.Length - 1));
            currentSeg = Mathf.Clamp(currentSeg, 0, waypoints.Length - 2);
            segProgress = (phaseOffset * 0.37f) % 1f;

            Vector3 startPos = Vector3.Lerp(waypoints[currentSeg], waypoints[currentSeg + 1], segProgress);
            Vector3 initDir = waypoints[currentSeg + 1] - waypoints[currentSeg];
            initDir.y = 0f;
            currentYawDeg = initDir.sqrMagnitude > 0.001f ? Mathf.Atan2(initDir.x, initDir.z) * Mathf.Rad2Deg : 0f;
            transform.SetPositionAndRotation(startPos, Quaternion.Euler(0f, currentYawDeg, 0f));

            if (enableFerryAudio)
            {
                SetupFerryAudio();
            }
        }

        private void SetupFerryAudio()
        {
            AudioClip engClip = MM2RuntimeDecoders.LoadAudioClip("ferryengine.22k");
            if (engClip == null) engClip = MM2RuntimeDecoders.LoadAudioClip("ferryengine.11k");
            if (engClip != null)
            {
                engineAudio = gameObject.AddComponent<AudioSource>();
                engineAudio.clip = engClip;
                engineAudio.loop = true;
                engineAudio.spatialBlend = 1f;
                engineAudio.rolloffMode = AudioRolloffMode.Linear;
                engineAudio.minDistance = 18f;
                engineAudio.maxDistance = 150f;
                engineAudio.volume = 0.32f;
                engineAudio.Play();
            }

            hornClip = MM2RuntimeDecoders.LoadAudioClip("ferryhorn.22k");
            if (hornClip == null) hornClip = MM2RuntimeDecoders.LoadAudioClip("ferryhorn.11k");
            if (hornClip != null)
            {
                hornAudio = gameObject.AddComponent<AudioSource>();
                hornAudio.loop = false;
                hornAudio.spatialBlend = 1f;
                hornAudio.rolloffMode = AudioRolloffMode.Linear;
                hornAudio.minDistance = 28f;
                hornAudio.maxDistance = 240f;
                nextHornTime = Time.time + UnityEngine.Random.Range(16f, 45f);
            }
        }

        private void Update()
        {
            if (waypoints == null || waypoints.Length < 2) return;

            float dt = Time.deltaTime;
            int nextIdx = GetNextIndex(currentSeg, direction);
            Vector3 from = waypoints[currentSeg];
            Vector3 to = waypoints[nextIdx];
            float segLen = Mathf.Max(0.25f, Vector3.Distance(from, to));

            Vector3 curPos = Vector3.Lerp(from, to, segProgress);
            Vector3 flatDir = to - from;
            flatDir.y = 0f;
            Vector3 travelDir = flatDir.sqrMagnitude > 0.001f
                ? flatDir.normalized
                : new Vector3(Mathf.Sin(currentYawDeg * Mathf.Deg2Rad), 0f, Mathf.Cos(currentYawDeg * Mathf.Deg2Rad));

            float targetSpeedMs = speedMs;
            if (waitForDrawbridges)
            {
                targetSpeedMs = ComputeDrawbridgeLimitedSpeed(curPos, travelDir, speedMs);
            }

            float accelRate = targetSpeedMs < currentSpeedMs ? 2.6f : 1.8f;
            currentSpeedMs = Mathf.MoveTowards(currentSpeedMs, targetSpeedMs, accelRate * dt);

            if (currentSpeedMs > 0.001f)
            {
                segProgress += (currentSpeedMs * dt) / segLen;
                while (segProgress >= 1f)
                {
                    segProgress -= 1f;
                    currentSeg = nextIdx;
                    if (!closedLoop)
                    {
                        if (currentSeg >= waypoints.Length - 1) direction = -1;
                        else if (currentSeg <= 0) direction = 1;
                    }
                    nextIdx = GetNextIndex(currentSeg, direction);
                    from = waypoints[currentSeg];
                    to = waypoints[nextIdx];
                    segLen = Mathf.Max(0.25f, Vector3.Distance(from, to));
                }
            }

            Vector3 basePos = Vector3.Lerp(from, to, segProgress);
            flatDir = to - from;
            flatDir.y = 0f;
            if (flatDir.sqrMagnitude > 0.001f && currentSpeedMs > 0.15f)
            {
                float targetYaw = Mathf.Atan2(flatDir.x, flatDir.z) * Mathf.Rad2Deg;
                currentYawDeg = Mathf.MoveTowardsAngle(currentYawDeg, targetYaw, 26f * dt);
            }

            float t = Time.time + phase;
            float heaveY = Mathf.Sin(t * 1.35f) * bobAmp;
            float pitchDeg = Mathf.Sin(t * 1.10f + 0.7f) * (rollAmpDeg * 0.45f);
            float rollDeg = Mathf.Cos(t * 0.92f) * rollAmpDeg;

            transform.position = new Vector3(basePos.x, basePos.y + heaveY, basePos.z);
            transform.rotation = Quaternion.Euler(pitchDeg, currentYawDeg, rollDeg);

            if (hornAudio != null && hornClip != null && Time.time >= nextHornTime)
            {
                nextHornTime = Time.time + UnityEngine.Random.Range(28f, 65f);
                hornAudio.PlayOneShot(hornClip, 0.45f);
            }
        }

        private float ComputeDrawbridgeLimitedSpeed(Vector3 curPos, Vector3 travelDir, float desiredSpeed)
        {
            float limited = desiredSpeed;

            // 1. Check Chicago drawbridges ahead along the river channel
            IReadOnlyList<MM2DrawbridgeGroup> bridges = MM2DrawbridgeGroup.ActiveBridgeList;
            if (bridges != null)
            {
                float passClearance = halfLength + 12f;
                float stopMargin = halfLength + 16f;
                float lookAheadDist = halfLength + 48f;

                for (int i = 0; i < bridges.Count; i++)
                {
                    MM2DrawbridgeGroup bridge = bridges[i];
                    if (bridge == null) continue;

                    Vector3 bc = bridge.BridgeCenter;
                    float dx = bc.x - curPos.x;
                    float dz = bc.z - curPos.z;
                    float distSq = dx * dx + dz * dz;
                    if (distSq > (lookAheadDist + 28f) * (lookAheadDist + 28f)) continue;

                    float fwdDist = dx * travelDir.x + dz * travelDir.z;
                    float latSq = distSq - fwdDist * fwdDist;
                    if (latSq > 28f * 28f) continue;

                    // Already crossing underneath an open span: keep moving and ask bridge to hold open until stern clears
                    if (Mathf.Abs(fwdDist) <= passClearance)
                    {
                        if (bridge.IsOpenForVesselPassage)
                        {
                            bridge.NotifyVesselPassingThrough();
                        }
                        continue;
                    }

                    // Approaching a closed timed drawbridge ahead: decelerate smoothly and hold station before the span
                    if (fwdDist > passClearance && fwdDist < lookAheadDist &&
                        bridge.CanOpenAutomatically && !bridge.IsOpenForVesselPassage)
                    {
                        float distToStopLine = fwdDist - stopMargin;
                        if (distToStopLine <= 0.5f)
                        {
                            return 0f;
                        }
                        float approachSpeed = Mathf.Sqrt(2f * 1.4f * distToStopLine);
                        if (approachSpeed < limited)
                        {
                            limited = approachSpeed;
                        }
                    }
                }
            }

            // 2. Also hold behind another river vessel waiting ahead in the same direction
            for (int i = 0; i < ActiveRiverVessels.Count; i++)
            {
                MM2MaritimeVessel other = ActiveRiverVessels[i];
                if (other == null || other == this) continue;
                if (other.direction != direction) continue;

                Vector3 op = other.transform.position;
                float dx = op.x - curPos.x;
                float dz = op.z - curPos.z;
                float fwdDist = dx * travelDir.x + dz * travelDir.z;
                float minSpacing = halfLength + other.halfLength + 10f;
                if (fwdDist <= 0f || fwdDist > minSpacing + 24f) continue;

                float latSq = (dx * dx + dz * dz) - fwdDist * fwdDist;
                if (latSq > 18f * 18f) continue;

                float gap = fwdDist - minSpacing;
                if (gap <= 0.5f)
                {
                    return 0f;
                }
                float followSpeed = Mathf.Max(other.currentSpeedMs, Mathf.Sqrt(2f * 1.4f * gap));
                if (followSpeed < limited)
                {
                    limited = followSpeed;
                }
            }

            return limited;
        }

        private int GetNextIndex(int index, int dir)
        {
            if (closedLoop)
            {
                return (index + 1) % waypoints.Length;
            }
            return Mathf.Clamp(index + dir, 0, waypoints.Length - 1);
        }
    }

    /// <summary>
    /// Dormant kinematic curbside parked car that wakes into a dynamic rigidbody when struck by a vehicle.
    /// </summary>
    public sealed class MM2ParkedCar : MonoBehaviour
    {
        private Rigidbody rb;
        private bool awakened;
        private float settleTimer;

        private void Awake()
        {
            rb = GetComponent<Rigidbody>();
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (awakened || rb == null) return;
            Rigidbody otherRb = collision.rigidbody;
            if (otherRb == null) return;

            float relSpeed = collision.relativeVelocity.magnitude;
            if (relSpeed < 2.2f) return;

            awakened = true;
            rb.isKinematic = false;

            Vector3 pushDir = (transform.position - collision.transform.position);
            pushDir.y = 0f;
            if (pushDir.sqrMagnitude < 0.001f) pushDir = collision.transform.forward;
            pushDir.Normalize();

            float impulseScale = Mathf.Clamp(relSpeed * 0.55f, 2.0f, 16.0f);
            rb.linearVelocity = pushDir * impulseScale + Vector3.up * Mathf.Clamp(relSpeed * 0.08f, 0.2f, 2.0f);
            rb.angularVelocity = new Vector3(
                UnityEngine.Random.Range(-0.8f, 0.8f),
                UnityEngine.Random.Range(-3.5f, 3.5f),
                UnityEngine.Random.Range(-0.8f, 0.8f));

            if (collision.contactCount > 0)
            {
                ContactPoint cp = collision.GetContact(0);
                MM2CollisionEffects.EmitDebrisFlecks(cp.point, cp.normal, collision.relativeVelocity, Mathf.Clamp01(relSpeed / 22f));
            }
        }

        private void FixedUpdate()
        {
            if (!awakened || rb == null || rb.isKinematic) return;

            // Put disturbed parked cars back to sleep once they come to rest so they stop burning physics budget
            if (rb.linearVelocity.sqrMagnitude < 0.06f && rb.angularVelocity.sqrMagnitude < 0.04f)
            {
                settleTimer += Time.fixedDeltaTime;
                if (settleTimer >= 2.0f)
                {
                    rb.linearVelocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    rb.isKinematic = true;
                    awakened = false;
                    settleTimer = 0f;
                }
            }
            else
            {
                settleTimer = 0f;
            }
        }
    }

    /// <summary>
    /// Lightweight periodic distance culler for curbside parked cars so distant parked vehicles
    /// never submit draw calls or shadow passes.
    /// </summary>
    public sealed class MM2ParkedCarDistanceCuller : MonoBehaviour
    {
        private GameObject[] cars;
        private float cullDistSq = 145f * 145f;
        private float nextCheckTime;

        public void Initialize(GameObject[] parkedCars, float cullDistance)
        {
            cars = parkedCars;
            cullDistSq = cullDistance * cullDistance;
            nextCheckTime = 0f;
        }

        private void Update()
        {
            if (cars == null || cars.Length == 0 || Time.time < nextCheckTime) return;
            nextCheckTime = Time.time + 0.35f;

            Camera cam = Camera.main;
            if (cam == null) return;
            Vector3 camPos = cam.transform.position;

            for (int i = 0; i < cars.Length; i++)
            {
                GameObject c = cars[i];
                if (c == null) continue;
                bool visible = (c.transform.position - camPos).sqrMagnitude <= cullDistSq;
                if (c.activeSelf != visible)
                {
                    c.SetActive(visible);
                }
            }
        }
    }
}
