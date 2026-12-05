using System;
using System.Collections.Generic;
using UnityEngine;
using MM2.UI;
using MM2.Vehicle;

namespace MM2.Archive
{
    /// <summary>
    /// Decodes MM2 `city/&lt;map&gt;.cpvs` ("PVS0") compressed Potentially Visible Set tables
    /// and toggles per-room PSDL visual renderers and dormant street props at runtime.
    /// Supports configurable recursive PVS expansion:
    ///   0 = 1 Hop (MM2 Default) — rooms directly visible from the active room(s)
    ///   1 = 2 Hops (Extended)   — rooms visible from active room(s) + 1 recursive hop
    ///   2 = 3 Hops (Ultra Far)  — rooms visible from active room(s) + 2 recursive hops
    ///   3 = Full Map (No Culling) — all rooms always visible
    /// Physics colliders stay on separate always-active district chunks so AI/physics never lose collision.
    /// </summary>
    public sealed class MM2RoomVisibilityManager : MonoBehaviour
    {
        public static MM2RoomVisibilityManager ActiveInstance { get; private set; }

        public struct RoomBuildData
        {
            public Vector2[] PerimeterXZ;
            public int[] PortalNeighborIndices; // 0-based rIdx neighbors from PSDL perimeter
            public float MinX;
            public float MaxX;
            public float MinZ;
            public float MaxZ;
            public float MinY;
            public float MaxY;
            public Vector3 Center;
            public int ClusterIndex;
            public MeshRenderer RoomRenderer;
        }

        private struct PropRendererBinding
        {
            public Renderer Renderer;
            public MM2BangerProp Banger;
        }

        private sealed class RoomRuntimeEntry
        {
            public Vector2[] PerimeterXZ;
            public float MinX;
            public float MaxX;
            public float MinZ;
            public float MaxZ;
            public float MinY;
            public float MaxY;
            public Vector3 Center;
            public int ClusterIndex;
            public MeshRenderer RoomRenderer;
            public List<PropRendererBinding> PropRenderers;
            public bool CurrentlyVisible = true;
            public bool PropsCurrentlyVisible = true;
        }

        private const int SpatialGridN = 16;
        private const float SeamMarginMeters = 4.5f;
        private const float HighAerialHeightMargin = 26.0f;
        private const float PropCullRefreshStepSq = 14f * 14f;

        private string cityMapName = string.Empty;
        private RoomRuntimeEntry[] rooms;
        private int roomCount;
        private MeshRenderer[][] clusterRendererGroups;
        private bool[] clusterCurrentlyVisible;
        private bool[] clusterDesiredVisible;
        private int activeClusterRendererCount;
        private int wordsPerRoom;
        private ulong[] pvsFlatBits; // [roomCount * wordsPerRoom]
        private ulong[] activeBits;
        private ulong[] frontierBits;

        // 16x16 XZ spatial grid storing candidate room indices (0-based)
        private float gridMinX;
        private float gridMaxX;
        private float gridMinZ;
        private float gridMaxZ;
        private int[][] spatialBuckets;

        // Cached active state to skip redundant work when car/camera stay in the same rooms
        private int lastMode = -1;
        private int lastCarRoom = -2;
        private int lastCamRoom = -2;
        private int lastSeamRoom = -2;
        private bool lastHighAerial;
        private bool lastMenuOpen;
        private Vector3 lastPropCullPos = new Vector3(1e9f, 1e9f, 1e9f);
        private bool forceDirty = true;

        private ArcadeVehicleController cachedPlayerCar;

        public int TotalRoomCount => roomCount;
        public int VisibleRoomCount { get; private set; }
        public int CurrentRoomId => lastCarRoom >= 0 ? lastCarRoom + 1 : (lastCamRoom >= 0 ? lastCamRoom + 1 : 0);

        private void OnEnable()
        {
            ActiveInstance = this;
            forceDirty = true;
        }

        private void OnDisable()
        {
            if (ActiveInstance == this)
            {
                ActiveInstance = null;
            }
        }

        private void OnDestroy()
        {
            if (ActiveInstance == this)
            {
                ActiveInstance = null;
            }
        }

        public void ForceRefresh()
        {
            forceDirty = true;
        }

        /// <summary>
        /// Initializes the visibility manager from parsed PSDL room footprints, batched spatial cluster renderers,
        /// and raw `.cpvs` bytes. Returns false if the `.cpvs` payload is invalid or incompatible with the room count.
        /// </summary>
        public bool Initialize(string mapName, RoomBuildData[] roomData, byte[] cpvsBytes, MeshRenderer[][] visualClusterRendererGroups = null)
        {
            cityMapName = mapName ?? string.Empty;
            if (roomData == null || roomData.Length == 0 || cpvsBytes == null || cpvsBytes.Length < 12)
            {
                return false;
            }

            // Validate PVS0 magic header
            if (cpvsBytes[0] != (byte)'P' || cpvsBytes[1] != (byte)'V' ||
                cpvsBytes[2] != (byte)'S' || cpvsBytes[3] != (byte)'0')
            {
                Debug.LogWarning($"[MM2RoomVisibilityManager] Invalid CPVS magic for '{cityMapName}'.");
                return false;
            }

            int cpvsRoomCount = (int)BitConverter.ToUInt32(cpvsBytes, 4);
            int numOffsets = cpvsRoomCount - 1;
            int dataStart = 8 + numOffsets * 4;
            if (numOffsets <= 0 || dataStart >= cpvsBytes.Length)
            {
                Debug.LogWarning($"[MM2RoomVisibilityManager] Truncated CPVS offset table for '{cityMapName}'.");
                return false;
            }

            roomCount = roomData.Length;
            wordsPerRoom = (roomCount + 63) >> 6;
            pvsFlatBits = new ulong[roomCount * wordsPerRoom];
            activeBits = new ulong[wordsPerRoom];
            frontierBits = new ulong[wordsPerRoom];
            rooms = new RoomRuntimeEntry[roomCount];

            clusterRendererGroups = visualClusterRendererGroups;
            activeClusterRendererCount = 0;
            if (clusterRendererGroups != null && clusterRendererGroups.Length > 0)
            {
                clusterCurrentlyVisible = new bool[clusterRendererGroups.Length];
                clusterDesiredVisible = new bool[clusterRendererGroups.Length];
                for (int c = 0; c < clusterRendererGroups.Length; c++)
                {
                    clusterCurrentlyVisible[c] = true;
                    if (clusterRendererGroups[c] != null && clusterRendererGroups[c].Length > 0)
                    {
                        activeClusterRendererCount++;
                    }
                }
            }
            else
            {
                clusterCurrentlyVisible = null;
                clusterDesiredVisible = null;
            }

            gridMinX = float.MaxValue;
            gridMaxX = float.MinValue;
            gridMinZ = float.MaxValue;
            gridMaxZ = float.MinValue;

            for (int r = 0; r < roomCount; r++)
            {
                RoomBuildData src = roomData[r];
                rooms[r] = new RoomRuntimeEntry
                {
                    PerimeterXZ = src.PerimeterXZ,
                    MinX = src.MinX,
                    MaxX = src.MaxX,
                    MinZ = src.MinZ,
                    MaxZ = src.MaxZ,
                    MinY = src.MinY,
                    MaxY = src.MaxY,
                    Center = src.Center,
                    ClusterIndex = src.ClusterIndex,
                    RoomRenderer = src.RoomRenderer,
                    PropRenderers = null,
                    CurrentlyVisible = true
                };

                if (src.MinX < gridMinX) gridMinX = src.MinX;
                if (src.MaxX > gridMaxX) gridMaxX = src.MaxX;
                if (src.MinZ < gridMinZ) gridMinZ = src.MinZ;
                if (src.MaxZ > gridMaxZ) gridMaxZ = src.MaxZ;
            }

            if (gridMinX >= gridMaxX) { gridMinX = -2000f; gridMaxX = 2000f; }
            if (gridMinZ >= gridMaxZ) { gridMinZ = -2000f; gridMaxZ = 2000f; }
            gridMinX -= 2f; gridMaxX += 2f;
            gridMinZ -= 2f; gridMaxZ += 2f;

            BuildSpatialGrid();

            // Decode RLE-compressed 2-bit-per-room visibility rows into compact 1-bit ulong bitsets.
            // PSDL room rIdx (0..roomCount-1, 1-based roomId = rIdx + 1) maps to CPVS row rIdx.
            int maxUnpackedBytes = (cpvsRoomCount + 3) >> 2;
            byte[] rowBuf = new byte[Mathf.Max(64, maxUnpackedBytes + 16)];
            int rowsToDecode = Mathf.Min(roomCount, numOffsets);

            for (int r = 0; r < rowsToDecode; r++)
            {
                uint relStart = BitConverter.ToUInt32(cpvsBytes, 8 + r * 4);
                int start = dataStart + (int)relStart;
                int end = (r + 1 < numOffsets)
                    ? dataStart + (int)BitConverter.ToUInt32(cpvsBytes, 8 + (r + 1) * 4)
                    : cpvsBytes.Length;

                int rowWordBase = r * wordsPerRoom;

                if (start >= dataStart && start < end && end <= cpvsBytes.Length)
                {
                    int outLen = 0;
                    int pos = start;
                    while (pos < end && outLen < rowBuf.Length)
                    {
                        byte ctrl = cpvsBytes[pos++];
                        if ((ctrl & 0x80) != 0)
                        {
                            int count = (ctrl & 0x7F) + 1;
                            int avail = Mathf.Min(count, end - pos);
                            int copy = Mathf.Min(avail, rowBuf.Length - outLen);
                            for (int k = 0; k < copy; k++)
                            {
                                rowBuf[outLen++] = cpvsBytes[pos + k];
                            }
                            pos += avail;
                        }
                        else
                        {
                            if (pos >= end) break;
                            byte val = cpvsBytes[pos++];
                            int fill = Mathf.Min((int)ctrl, rowBuf.Length - outLen);
                            for (int k = 0; k < fill; k++)
                            {
                                rowBuf[outLen++] = val;
                            }
                        }
                    }

                    // 2 bits per 1-based roomId (roomId 1..roomCount -> 0-based rIdx = roomId - 1)
                    int maxRoomId = Mathf.Min(roomCount, outLen * 4 - 1);
                    for (int otherRoomId = 1; otherRoomId <= maxRoomId; otherRoomId++)
                    {
                        byte b = rowBuf[otherRoomId >> 2];
                        if (((b >> ((otherRoomId & 3) * 2)) & 3) != 0)
                        {
                            int otherIdx = otherRoomId - 1;
                            pvsFlatBits[rowWordBase + (otherIdx >> 6)] |= 1UL << (otherIdx & 63);
                        }
                    }
                }

                // Always guarantee self-visibility and direct PSDL portal-neighbor visibility
                pvsFlatBits[rowWordBase + (r >> 6)] |= 1UL << (r & 63);
                int[] nbrs = roomData[r].PortalNeighborIndices;
                if (nbrs != null)
                {
                    for (int n = 0; n < nbrs.Length; n++)
                    {
                        int nb = nbrs[n];
                        if (nb >= 0 && nb < roomCount)
                        {
                            pvsFlatBits[rowWordBase + (nb >> 6)] |= 1UL << (nb & 63);
                        }
                    }
                }
            }

            // Ensure any rooms beyond rowsToDecode still see themselves & portal neighbors
            for (int r = rowsToDecode; r < roomCount; r++)
            {
                int rowWordBase = r * wordsPerRoom;
                pvsFlatBits[rowWordBase + (r >> 6)] |= 1UL << (r & 63);
                int[] nbrs = roomData[r].PortalNeighborIndices;
                if (nbrs != null)
                {
                    for (int n = 0; n < nbrs.Length; n++)
                    {
                        int nb = nbrs[n];
                        if (nb >= 0 && nb < roomCount)
                        {
                            pvsFlatBits[rowWordBase + (nb >> 6)] |= 1UL << (nb & 63);
                        }
                    }
                }
            }

            VisibleRoomCount = roomCount;
            ActiveInstance = this;
            forceDirty = true;
            return true;
        }

        /// <summary>
        /// Assigns child prop/banger renderers under `bangersRoot` to their containing or nearest PSDL room
        /// so occluded streetlights, trees, signs, and trash cans also cull with their room.
        /// </summary>
        public int RegisterPropRenderers(Transform bangersRoot)
        {
            if (bangersRoot == null || rooms == null || roomCount == 0) return 0;

            int registeredCount = 0;
            int childCount = bangersRoot.childCount;
            for (int i = 0; i < childCount; i++)
            {
                Transform child = bangersRoot.GetChild(i);
                if (child == null) continue;

                int rIdx = FindBestRoomIndex(child.position, out _);
                if (rIdx < 0 || rIdx >= roomCount) continue;

                MM2BangerProp banger = child.GetComponent<MM2BangerProp>();
                Renderer[] childRenderers = child.GetComponentsInChildren<Renderer>(true);
                if (childRenderers == null || childRenderers.Length == 0) continue;

                RoomRuntimeEntry entry = rooms[rIdx];
                if (entry.PropRenderers == null)
                {
                    entry.PropRenderers = new List<PropRendererBinding>(8);
                }

                for (int r = 0; r < childRenderers.Length; r++)
                {
                    Renderer rend = childRenderers[r];
                    if (rend == null) continue;
                    entry.PropRenderers.Add(new PropRendererBinding
                    {
                        Renderer = rend,
                        Banger = banger
                    });
                    registeredCount++;
                }
            }

            Debug.Log($"[MM2RoomVisibilityManager] Initialized '{cityMapName}': {roomCount} PSDL rooms in {activeClusterRendererCount} batched clusters, {registeredCount} prop renderers (mode={MM2GameSession.RoomVisibilityMode}).");
            return registeredCount;
        }

        /// <summary>
        /// Finds the best matching 0-based room index for a world position (used during city building
        /// for props without an authored room ID, and every frame for camera/vehicle room lookup).
        /// </summary>
        public int FindBestRoomIndex(Vector3 worldPos, out int secondaryNearRoom)
        {
            secondaryNearRoom = -1;
            if (rooms == null || roomCount == 0) return -1;

            int gx = GetGridCellX(worldPos.x);
            int gz = GetGridCellZ(worldPos.z);

            int bestPolyRoom = -1;
            float bestPolyYCost = float.MaxValue;

            int bestNearRoom = -1;
            float bestNearDistSq = float.MaxValue;

            int secondNearRoom = -1;
            float secondNearDistSq = float.MaxValue;

            // Search the containing cell and immediate 3x3 neighbor cells when near cell borders
            int minGx = Mathf.Max(0, gx - 1);
            int maxGx = Mathf.Min(SpatialGridN - 1, gx + 1);
            int minGz = Mathf.Max(0, gz - 1);
            int maxGz = Mathf.Min(SpatialGridN - 1, gz + 1);

            for (int cz = minGz; cz <= maxGz; cz++)
            {
                int rowOff = cz * SpatialGridN;
                for (int cx = minGx; cx <= maxGx; cx++)
                {
                    int[] bucket = spatialBuckets[rowOff + cx];
                    if (bucket == null) continue;

                    for (int i = 0; i < bucket.Length; i++)
                    {
                        int rIdx = bucket[i];
                        RoomRuntimeEntry r = rooms[rIdx];

                        float dx = 0f;
                        if (worldPos.x < r.MinX) dx = r.MinX - worldPos.x;
                        else if (worldPos.x > r.MaxX) dx = worldPos.x - r.MaxX;

                        float dz = 0f;
                        if (worldPos.z < r.MinZ) dz = r.MinZ - worldPos.z;
                        else if (worldPos.z > r.MaxZ) dz = worldPos.z - r.MaxZ;

                        float aabbDistSq = dx * dx + dz * dz;

                        if (aabbDistSq == 0f && r.PerimeterXZ != null && r.PerimeterXZ.Length >= 3 &&
                            PointInPolygonXZ(worldPos.x, worldPos.z, r.PerimeterXZ))
                        {
                            float yCost = ComputeVerticalDistance(worldPos.y, r.MinY, r.MaxY);
                            if (yCost < bestPolyYCost)
                            {
                                bestPolyYCost = yCost;
                                bestPolyRoom = rIdx;
                            }
                        }

                        // Track closest & second-closest rooms for fallback and seam margin
                        float dy = ComputeVerticalDistance(worldPos.y, r.MinY, r.MaxY);
                        float totalDistSq = aabbDistSq + dy * dy * 4f;
                        if (totalDistSq < bestNearDistSq)
                        {
                            if (bestNearRoom != rIdx)
                            {
                                secondNearDistSq = bestNearDistSq;
                                secondNearRoom = bestNearRoom;
                            }
                            bestNearDistSq = totalDistSq;
                            bestNearRoom = rIdx;
                        }
                        else if (rIdx != bestNearRoom && totalDistSq < secondNearDistSq)
                        {
                            secondNearDistSq = totalDistSq;
                            secondNearRoom = rIdx;
                        }
                    }
                }
            }

            int primary = bestPolyRoom >= 0 ? bestPolyRoom : bestNearRoom;
            if (primary < 0)
            {
                // Fallback brute-force scan if far outside city bounding box (e.g. bay/horizon)
                float bestFallbackSq = float.MaxValue;
                for (int r = 0; r < roomCount; r++)
                {
                    Vector3 d = rooms[r].Center - worldPos;
                    float sq = d.x * d.x + d.z * d.z;
                    if (sq < bestFallbackSq)
                    {
                        bestFallbackSq = sq;
                        primary = r;
                    }
                }
            }

            // Include an adjacent seam room when within SeamMarginMeters so crossing room boundaries never flickers
            float seamSq = SeamMarginMeters * SeamMarginMeters;
            if (bestNearRoom >= 0 && bestNearRoom != primary && bestNearDistSq <= seamSq)
            {
                secondaryNearRoom = bestNearRoom;
            }
            else if (secondNearRoom >= 0 && secondNearRoom != primary && secondNearDistSq <= seamSq)
            {
                secondaryNearRoom = secondNearRoom;
            }

            return primary;
        }

        private static float GetPropCullDistanceSq(int mode)
        {
            float dist = mode == 0 ? 165f : (mode == 1 ? 220f : (mode == 2 ? 260f : 300f));
            return dist * dist;
        }

        private static bool IsRoomWithinPropDistance(RoomRuntimeEntry r, float refX, float refZ, float maxDistSq)
        {
            float dx = 0f;
            if (refX < r.MinX) dx = r.MinX - refX;
            else if (refX > r.MaxX) dx = refX - r.MaxX;

            float dz = 0f;
            if (refZ < r.MinZ) dz = r.MinZ - refZ;
            else if (refZ > r.MaxZ) dz = refZ - r.MaxZ;

            return (dx * dx + dz * dz) <= maxDistSq;
        }

        private static void SetClusterGroupEnabled(MeshRenderer[] group, bool enabled)
        {
            if (group == null) return;
            for (int i = 0; i < group.Length; i++)
            {
                if (group[i] != null)
                {
                    group[i].enabled = enabled;
                }
            }
        }

        private static void SetRoomPropsEnabled(RoomRuntimeEntry entry, bool shouldBeVisible)
        {
            if (entry.PropsCurrentlyVisible == shouldBeVisible) return;
            entry.PropsCurrentlyVisible = shouldBeVisible;

            List<PropRendererBinding> props = entry.PropRenderers;
            if (props == null) return;
            for (int p = 0; p < props.Count; p++)
            {
                PropRendererBinding binding = props[p];
                if (binding.Renderer == null) continue;
                // Never hide a knocked-down/flying banger mid-air
                if (!shouldBeVisible && binding.Banger != null && binding.Banger.IsActivated)
                {
                    continue;
                }
                binding.Renderer.enabled = shouldBeVisible;
            }
        }

        private void LateUpdate()
        {
            long _pt = MM2PerfProfiler.Begin();
            LateUpdateImpl();
            MM2PerfProfiler.End("RoomVis.LateUpdate", _pt);
        }

        private void LateUpdateImpl()
        {
            if (rooms == null || roomCount == 0) return;

            bool isMenuOpen = MM2MenuController.IsMenuOpen;
            int rawMode = Mathf.Clamp(MM2GameSession.RoomVisibilityMode, 0, 3);
            // In the Live 3D UI menu background the camera orbits elevated above the street;
            // enforce at least 2 hops while in the menu so ground roads beneath the skyline stay solid.
            int mode = isMenuOpen ? Mathf.Max(rawMode, 1) : rawMode;

            Camera cam = ResolveActiveCamera();
            if (cachedPlayerCar == null)
            {
                cachedPlayerCar = ArcadeVehicleController.ActivePlayerCar;
            }

            Vector3 camPos = cam != null ? cam.transform.position : Vector3.zero;
            bool hasCam = cam != null;
            bool hasCar = !isMenuOpen && cachedPlayerCar != null && cachedPlayerCar.gameObject.activeInHierarchy;
            Vector3 propRefPos = hasCam ? camPos : (hasCar ? cachedPlayerCar.transform.position : Vector3.zero);
            bool hasPropRef = hasCam || hasCar;
            float propMovedSq = (propRefPos.x - lastPropCullPos.x) * (propRefPos.x - lastPropCullPos.x) +
                                (propRefPos.z - lastPropCullPos.z) * (propRefPos.z - lastPropCullPos.z);
            bool propCullDirty = hasPropRef && propMovedSq >= PropCullRefreshStepSq;
            float propCullDistSq = GetPropCullDistanceSq(mode);

            if (mode == 3)
            {
                if (forceDirty || lastMode != 3 || lastMenuOpen != isMenuOpen || propCullDirty)
                {
                    SetAllRoomsVisible(hasPropRef, propRefPos.x, propRefPos.z, propCullDistSq);
                    lastMode = 3;
                    lastMenuOpen = isMenuOpen;
                    if (hasPropRef) lastPropCullPos = propRefPos;
                    forceDirty = false;
                }
                return;
            }

            int carRoom = -1;
            int seamRoom = -1;
            if (hasCar)
            {
                carRoom = FindBestRoomIndex(cachedPlayerCar.transform.position, out seamRoom);
            }

            int camRoom = -1;
            int camSeamRoom = -1;
            if (hasCam)
            {
                camRoom = FindBestRoomIndex(camPos, out camSeamRoom);
                if (seamRoom < 0) seamRoom = camSeamRoom;
                if (isMenuOpen && carRoom < 0)
                {
                    // Also seed the street room beneath the menu flyover focal point ahead of the camera
                    carRoom = FindBestRoomIndex(camPos + cam.transform.forward * 18f, out _);
                }
            }

            if (carRoom < 0 && camRoom < 0)
            {
                if (forceDirty || lastMode != mode || lastMenuOpen != isMenuOpen || propCullDirty)
                {
                    SetAllRoomsVisible(hasPropRef, propRefPos.x, propRefPos.z, propCullDistSq);
                    lastMode = mode;
                    lastMenuOpen = isMenuOpen;
                    if (hasPropRef) lastPropCullPos = propRefPos;
                    forceDirty = false;
                }
                return;
            }

            // Aerial / high-altitude camera fallback (e.g. Live 3D UI flyover or giant ramp jumps)
            int refRoom = camRoom >= 0 ? camRoom : carRoom;
            bool isHighAerial = hasCam && refRoom >= 0 && camPos.y > (rooms[refRoom].MaxY + HighAerialHeightMargin);

            bool pvsChanged = forceDirty ||
                mode != lastMode ||
                isMenuOpen != lastMenuOpen ||
                carRoom != lastCarRoom ||
                camRoom != lastCamRoom ||
                seamRoom != lastSeamRoom ||
                isHighAerial != lastHighAerial;

            if (!pvsChanged && !propCullDirty)
            {
                return;
            }

            lastMode = mode;
            lastMenuOpen = isMenuOpen;
            lastCarRoom = carRoom;
            lastCamRoom = camRoom;
            lastSeamRoom = seamRoom;
            lastHighAerial = isHighAerial;
            if (hasPropRef) lastPropCullPos = propRefPos;
            forceDirty = false;

            if (isHighAerial)
            {
                SetAllRoomsVisible(hasPropRef, propRefPos.x, propRefPos.z, propCullDistSq);
                return;
            }

            if (pvsChanged)
            {
                // 1. Seed Depth-1 visibility from car room + camera room + seam neighbor room
                Array.Clear(activeBits, 0, wordsPerRoom);
                if (carRoom >= 0) OrRoomPvsInto(carRoom, activeBits);
                if (camRoom >= 0 && camRoom != carRoom) OrRoomPvsInto(camRoom, activeBits);
                if (seamRoom >= 0 && seamRoom != carRoom && seamRoom != camRoom) OrRoomPvsInto(seamRoom, activeBits);

                // 2. Recursive expansion:
                //    mode 0 (1 Hop)  -> 0 extra hops
                //    mode 1 (2 Hops) -> 1 extra hop
                //    mode 2 (3 Hops) -> 2 extra hops
                for (int hop = 0; hop < mode; hop++)
                {
                    Array.Copy(activeBits, frontierBits, wordsPerRoom);
                    for (int w = 0; w < wordsPerRoom; w++)
                    {
                        ulong word = frontierBits[w];
                        int baseIdx = w << 6;
                        while (word != 0UL)
                        {
                            int bit = TrailingZeroCount64(word);
                            word &= word - 1UL;
                            int rIdx = baseIdx + bit;
                            if (rIdx < roomCount)
                            {
                                OrRoomPvsInto(rIdx, activeBits);
                            }
                        }
                    }
                }
            }

            // 3. Apply delta visibility updates to batched room clusters & distance-culled per-room prop renderers
            int clusterCount = clusterDesiredVisible != null ? clusterDesiredVisible.Length : 0;
            if (pvsChanged && clusterCount > 0)
            {
                Array.Clear(clusterDesiredVisible, 0, clusterCount);
            }

            int visCount = 0;
            for (int r = 0; r < roomCount; r++)
            {
                bool shouldBeVisible = ((activeBits[r >> 6] >> (r & 63)) & 1UL) != 0UL;
                RoomRuntimeEntry entry = rooms[r];
                if (shouldBeVisible)
                {
                    visCount++;
                    if (pvsChanged)
                    {
                        int cIdx = entry.ClusterIndex;
                        if ((uint)cIdx < (uint)clusterCount)
                        {
                            clusterDesiredVisible[cIdx] = true;
                        }
                    }
                }

                if (entry.CurrentlyVisible != shouldBeVisible)
                {
                    entry.CurrentlyVisible = shouldBeVisible;
                    if (entry.RoomRenderer != null)
                    {
                        entry.RoomRenderer.enabled = shouldBeVisible;
                    }
                }

                bool propsShouldBeVisible = shouldBeVisible &&
                    (!hasPropRef || IsRoomWithinPropDistance(entry, propRefPos.x, propRefPos.z, propCullDistSq));
                SetRoomPropsEnabled(entry, propsShouldBeVisible);
            }

            if (pvsChanged && clusterCount > 0 && clusterRendererGroups != null && clusterCurrentlyVisible != null)
            {
                for (int c = 0; c < clusterCount; c++)
                {
                    bool vis = clusterDesiredVisible[c];
                    if (clusterCurrentlyVisible[c] == vis) continue;
                    clusterCurrentlyVisible[c] = vis;
                    SetClusterGroupEnabled(clusterRendererGroups[c], vis);
                }
            }

            VisibleRoomCount = visCount;
        }

        private void SetAllRoomsVisible(bool cullPropsByDist, float refX, float refZ, float propDistSq)
        {
            if (clusterRendererGroups != null && clusterCurrentlyVisible != null)
            {
                for (int c = 0; c < clusterRendererGroups.Length; c++)
                {
                    if (clusterCurrentlyVisible[c]) continue;
                    clusterCurrentlyVisible[c] = true;
                    SetClusterGroupEnabled(clusterRendererGroups[c], true);
                }
            }

            for (int r = 0; r < roomCount; r++)
            {
                RoomRuntimeEntry entry = rooms[r];
                if (!entry.CurrentlyVisible)
                {
                    entry.CurrentlyVisible = true;
                    if (entry.RoomRenderer != null)
                    {
                        entry.RoomRenderer.enabled = true;
                    }
                }
                bool propsVisible = !cullPropsByDist || IsRoomWithinPropDistance(entry, refX, refZ, propDistSq);
                SetRoomPropsEnabled(entry, propsVisible);
            }
            VisibleRoomCount = roomCount;
        }

        private void OrRoomPvsInto(int rIdx, ulong[] dst)
        {
            int srcBase = rIdx * wordsPerRoom;
            for (int w = 0; w < wordsPerRoom; w++)
            {
                dst[w] |= pvsFlatBits[srcBase + w];
            }
        }

        private Camera ResolveActiveCamera()
        {
            // When the menu is open, the Live 3D UI Background renders through MenuBg_Camera
            // rather than Camera.main (which sits at the scene origin or previous gameplay position).
            if (MM2MenuController.IsMenuOpen)
            {
                Camera[] menuCams = Camera.allCameras;
                for (int i = 0; i < menuCams.Length; i++)
                {
                    Camera c = menuCams[i];
                    if (c != null && c.enabled && c.gameObject.activeInHierarchy &&
                        string.Equals(c.name, "MenuBg_Camera", StringComparison.OrdinalIgnoreCase))
                    {
                        return c;
                    }
                }
            }

            Camera main = Camera.main;
            if (main != null && main.enabled && main.gameObject.activeInHierarchy)
            {
                return main;
            }

            Camera[] allCams = Camera.allCameras;
            for (int i = 0; i < allCams.Length; i++)
            {
                Camera c = allCams[i];
                if (c == null || !c.enabled) continue;
                string n = c.name;
                if (n.IndexOf("Display1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Turntable", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    n.IndexOf("Mirror", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }
                return c;
            }
            return null;
        }

        private void BuildSpatialGrid()
        {
            var lists = new List<int>[SpatialGridN * SpatialGridN];
            for (int r = 0; r < roomCount; r++)
            {
                RoomRuntimeEntry entry = rooms[r];
                int minGx = GetGridCellX(entry.MinX);
                int maxGx = GetGridCellX(entry.MaxX);
                int minGz = GetGridCellZ(entry.MinZ);
                int maxGz = GetGridCellZ(entry.MaxZ);

                for (int gz = minGz; gz <= maxGz; gz++)
                {
                    int rowOff = gz * SpatialGridN;
                    for (int gx = minGx; gx <= maxGx; gx++)
                    {
                        int idx = rowOff + gx;
                        if (lists[idx] == null) lists[idx] = new List<int>(16);
                        lists[idx].Add(r);
                    }
                }
            }

            spatialBuckets = new int[SpatialGridN * SpatialGridN][];
            for (int i = 0; i < lists.Length; i++)
            {
                if (lists[i] != null)
                {
                    spatialBuckets[i] = lists[i].ToArray();
                }
            }
        }

        private int GetGridCellX(float x)
        {
            float span = Mathf.Max(1f, gridMaxX - gridMinX);
            return Mathf.Clamp((int)((x - gridMinX) / span * SpatialGridN), 0, SpatialGridN - 1);
        }

        private int GetGridCellZ(float z)
        {
            float span = Mathf.Max(1f, gridMaxZ - gridMinZ);
            return Mathf.Clamp((int)((z - gridMinZ) / span * SpatialGridN), 0, SpatialGridN - 1);
        }

        private static float ComputeVerticalDistance(float y, float minY, float maxY)
        {
            if (y < minY - 1.5f) return (minY - 1.5f) - y;
            if (y > maxY + 4.0f) return y - (maxY + 4.0f);
            return 0f;
        }

        private static bool PointInPolygonXZ(float px, float pz, Vector2[] poly)
        {
            bool inside = false;
            int n = poly.Length;
            for (int i = 0, j = n - 1; i < n; j = i++)
            {
                float xi = poly[i].x, zi = poly[i].y;
                float xj = poly[j].x, zj = poly[j].y;

                bool intersect = ((zi > pz) != (zj > pz)) &&
                    (px < (xj - xi) * (pz - zi) / ((zj - zi) + 1e-7f) + xi);
                if (intersect) inside = !inside;
            }
            return inside;
        }

        private static int TrailingZeroCount64(ulong v)
        {
            if (v == 0UL) return 64;
            int n = 0;
            if ((v & 0x00000000FFFFFFFFUL) == 0UL) { n += 32; v >>= 32; }
            if ((v & 0x000000000000FFFFUL) == 0UL) { n += 16; v >>= 16; }
            if ((v & 0x00000000000000FFUL) == 0UL) { n += 8; v >>= 8; }
            if ((v & 0x000000000000000FUL) == 0UL) { n += 4; v >>= 4; }
            if ((v & 0x0000000000000003UL) == 0UL) { n += 2; v >>= 2; }
            if ((v & 0x0000000000000001UL) == 0UL) { n += 1; }
            return n;
        }
    }
}
