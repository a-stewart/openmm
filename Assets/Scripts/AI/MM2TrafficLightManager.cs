using System;
using System.Collections.Generic;
using MM2.Archive;
using MM2.UI;
using UnityEngine;

namespace MM2.AI
{
    /// <summary>
    /// Synchronizes 3D traffic light prop visuals (MM2 .pkg and MM1 .bms glow chunks, Day/Night variants,
    /// and Walk/Don't Walk signs) with the exact <see cref="MM2AiMapData.BaiIntersection"/> phase clock
    /// obeyed by <see cref="MM2TrafficManager"/>.
    /// Swaps pre-cached shared meshes/materials on each traffic light's existing MeshRenderer so
    /// MM2RoomVisibilityManager culling and Unity 6 GPU Resident Drawer batching remain untouched.
    /// </summary>
    public sealed class MM2TrafficLightManager : MonoBehaviour
    {
        public static MM2TrafficLightManager Instance { get; private set; }

        private const int StateCount = 9; // TrafficLightVisualState 0..8
        private const float UpdateIntervalSeconds = 0.10f;

        private struct TrafficLightBinding
        {
            public MeshFilter Filter;
            public MeshRenderer Renderer;
            public MM2BangerProp Banger;
            public string PkgName;
            public MM2BangerSpec Spec;
            public int IntersectionId;
            public MM2AiMapData.BaiIntersection Intersection;
            public int PhaseGroup;
            public MM2BangerMeshBundle[] StateBundles;
            public TrafficLightVisualState LastState;
            public bool KnockedDownHandled;
        }

        private readonly List<TrafficLightBinding> bindings = new List<TrafficLightBinding>(512);
        private readonly HashSet<int> registeredInstanceIds = new HashSet<int>();
        private readonly Dictionary<string, MM2BangerMeshBundle[]> bundleTableByPkg =
            new Dictionary<string, MM2BangerMeshBundle[]>(StringComparer.OrdinalIgnoreCase);

        private MM2AiMapData aiMap;
        private float updateTimer;
        private int lastTodIndex = -1;
        private bool initialized;

        public int RegisteredLightCount => bindings.Count;

        private void Awake()
        {
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
            bindings.Clear();
            registeredInstanceIds.Clear();
            bundleTableByPkg.Clear();
        }

        /// <summary>
        /// Registers a traffic light prop with an exact .bai intersection ID and phase group (0 or 1).
        /// </summary>
        public void RegisterTrafficLight(
            GameObject propGo,
            string pkgName,
            MM2BangerSpec spec,
            int intersectionId,
            int phaseGroup)
        {
            if (propGo == null || string.IsNullOrEmpty(pkgName)) return;
            int id = propGo.GetInstanceID();
            if (!registeredInstanceIds.Add(id)) return;

            MeshFilter mf = propGo.GetComponent<MeshFilter>();
            MeshRenderer mr = propGo.GetComponent<MeshRenderer>();
            MM2BangerProp banger = propGo.GetComponent<MM2BangerProp>();
            if (mf == null || mr == null || banger == null) return;

            bindings.Add(new TrafficLightBinding
            {
                Filter = mf,
                Renderer = mr,
                Banger = banger,
                PkgName = pkgName.Trim().ToLowerInvariant(),
                Spec = spec,
                IntersectionId = intersectionId,
                Intersection = null,
                PhaseGroup = phaseGroup & 1,
                StateBundles = null,
                LastState = (TrafficLightVisualState)(-1),
                KnockedDownHandled = false
            });
        }

        /// <summary>
        /// Scans a bangers root for unbound traffic light props (e.g. MM1 Chicago .bng poles or fallback
        /// crosswalk lights) and binds each one to the nearest signalized BaiIntersection and matching
        /// approach phase group derived from the pole's facing direction (+Z faces oncoming traffic).
        /// </summary>
        public int BindUnboundTrafficLights(Transform bangersRoot, MM2AiMapData map)
        {
            if (bangersRoot == null || map == null || map.Intersections.Count == 0) return 0;

            int boundCount = 0;
            int childCount = bangersRoot.childCount;
            const float maxMatchDistSq = 42f * 42f;

            for (int i = 0; i < childCount; i++)
            {
                Transform child = bangersRoot.GetChild(i);
                if (child == null) continue;
                GameObject go = child.gameObject;
                if (registeredInstanceIds.Contains(go.GetInstanceID())) continue;

                MM2BangerProp banger = go.GetComponent<MM2BangerProp>();
                if (banger == null || banger.Spec == null) continue;
                string pkgName = banger.Spec.PkgName;
                if (!MM2BangerSystem.IsTrafficLightPkg(pkgName)) continue;

                Vector3 pos = child.position;
                MM2AiMapData.BaiIntersection bestSignalInter = null;
                float bestSignalDistSq = maxMatchDistSq;
                MM2AiMapData.BaiIntersection bestAnyInter = null;
                float bestAnyDistSq = maxMatchDistSq;

                for (int j = 0; j < map.Intersections.Count; j++)
                {
                    MM2AiMapData.BaiIntersection inter = map.Intersections[j];
                    float dx = inter.Center.x - pos.x;
                    float dz = inter.Center.z - pos.z;
                    float dSq = dx * dx + dz * dz;

                    if (inter.HasTrafficLights)
                    {
                        if (dSq < bestSignalDistSq)
                        {
                            bestSignalDistSq = dSq;
                            bestSignalInter = inter;
                        }
                    }
                    else if (dSq < bestAnyDistSq)
                    {
                        bestAnyDistSq = dSq;
                        bestAnyInter = inter;
                    }
                }

                MM2AiMapData.BaiIntersection matched = bestSignalInter ?? bestAnyInter;
                if (matched == null) continue;

                // Both MM2 sp_traflit* and MM1 tplttrafc* face +Z (child.forward) toward oncoming traffic,
                // so the controlled vehicles travel along -child.forward into the intersection.
                Vector3 controlledTrafficDir = -child.forward;
                int phaseGroup = matched.GetPhaseGroupForApproachDirection(controlledTrafficDir);
                RegisterTrafficLight(go, pkgName, banger.Spec, matched.Id, phaseGroup);
                boundCount++;
            }

            return boundCount;
        }

        /// <summary>
        /// Pre-builds all cached state mesh bundles for registered traffic light models, resolves
        /// intersection references, and applies the initial synchronized state immediately.
        /// </summary>
        public void Initialize(MM2AiMapData map)
        {
            aiMap = map;
            ResolveIntersectionsAndWarmBundles();
            initialized = true;
            lastTodIndex = -1;
            ApplyAllLightStates(forceVisibleCheck: false);

            Debug.Log($"[MM2TrafficLightManager] Synchronized {bindings.Count} traffic lights across {(aiMap != null ? aiMap.Intersections.Count : 0)} intersections (DriveOnLeft={aiMap != null && aiMap.DriveOnLeft}).");
        }

        /// <summary>
        /// Hands over the race-session <see cref="MM2AiMapData"/> loaded by MM2RaceManager so ambient
        /// traffic and 3D traffic light props evaluate the exact same BaiIntersection instances.
        /// </summary>
        public void SyncAiMap(MM2AiMapData activeMap)
        {
            if (activeMap == null) return;
            aiMap = activeMap;
            ResolveIntersectionsAndWarmBundles();
            lastTodIndex = -1;
            if (initialized)
            {
                ApplyAllLightStates(forceVisibleCheck: false);
            }
        }

        private void ResolveIntersectionsAndWarmBundles()
        {
            for (int i = 0; i < bindings.Count; i++)
            {
                TrafficLightBinding b = bindings[i];
                if (aiMap != null && aiMap.IntersectionById.TryGetValue(b.IntersectionId, out MM2AiMapData.BaiIntersection inter))
                {
                    b.Intersection = inter;
                }
                if (b.StateBundles == null)
                {
                    b.StateBundles = GetOrBuildStateTable(b.PkgName, b.Spec);
                }
                bindings[i] = b;
            }
        }

        private MM2BangerMeshBundle[] GetOrBuildStateTable(string pkgName, MM2BangerSpec spec)
        {
            if (bundleTableByPkg.TryGetValue(pkgName, out MM2BangerMeshBundle[] existing))
            {
                return existing;
            }

            var table = new MM2BangerMeshBundle[StateCount];
            for (int s = 0; s < StateCount; s++)
            {
                table[s] = MM2BangerSystem.GetOrCreateTrafficLightBundle(pkgName, (TrafficLightVisualState)s, spec);
            }
            bundleTableByPkg[pkgName] = table;
            return table;
        }

        private void Update()
        {
            if (!initialized || bindings.Count == 0 || aiMap == null) return;

            long _pt = MM2PerfProfiler.Begin();

            int todIdx = MM2EnvironmentManager.CurrentTimeOfDayIndex;
            bool todChanged = todIdx != lastTodIndex;

            updateTimer += Time.deltaTime;
            if (!todChanged && updateTimer < UpdateIntervalSeconds)
            {
                MM2PerfProfiler.End("TrafficLights.Update", _pt);
                return;
            }

            updateTimer = 0f;
            lastTodIndex = todIdx;
            ApplyAllLightStates(forceVisibleCheck: !todChanged);

            MM2PerfProfiler.End("TrafficLights.Update", _pt);
        }

        private void ApplyAllLightStates(bool forceVisibleCheck)
        {
            float worldTime = Time.time;
            bool isNight = MM2EnvironmentManager.CurrentTimeOfDayIndex == 3;
            bool useRedYellow = aiMap != null && aiMap.DriveOnLeft;

            for (int i = 0; i < bindings.Count; i++)
            {
                TrafficLightBinding b = bindings[i];
                if (b.KnockedDownHandled) continue;
                if (b.Banger == null || b.Filter == null || b.Renderer == null)
                {
                    b.KnockedDownHandled = true;
                    bindings[i] = b;
                    continue;
                }

                if (b.Banger.IsActivated)
                {
                    // Pole was struck by a vehicle: extinguish glow quads once and stop updating it
                    if (b.StateBundles != null)
                    {
                        MM2BangerMeshBundle offBundle = b.StateBundles[(int)TrafficLightVisualState.Off];
                        if (offBundle != null && b.LastState != TrafficLightVisualState.Off)
                        {
                            b.Banger.ApplyTrafficLightBundle(offBundle, b.Filter, b.Renderer);
                            b.LastState = TrafficLightVisualState.Off;
                        }
                    }
                    b.KnockedDownHandled = true;
                    bindings[i] = b;
                    continue;
                }

                // Skip lights currently culled by MM2RoomVisibilityManager
                if (forceVisibleCheck && !b.Renderer.enabled) continue;
                if (b.Intersection == null || b.StateBundles == null) continue;

                MM2AiMapData.TrafficLightPhase phase =
                    b.Intersection.GetLightPhaseForGroup(b.PhaseGroup, worldTime, useRedYellow);
                TrafficLightVisualState desiredState = MapPhaseToVisualState(phase, isNight);

                if (desiredState != b.LastState)
                {
                    MM2BangerMeshBundle bundle = b.StateBundles[(int)desiredState];
                    if (bundle != null)
                    {
                        b.Banger.ApplyTrafficLightBundle(bundle, b.Filter, b.Renderer);
                        b.LastState = desiredState;
                        bindings[i] = b;
                    }
                }
            }
        }

        private static TrafficLightVisualState MapPhaseToVisualState(MM2AiMapData.TrafficLightPhase phase, bool isNight)
        {
            if (isNight)
            {
                switch (phase)
                {
                    case MM2AiMapData.TrafficLightPhase.Green: return TrafficLightVisualState.GreenNight;
                    case MM2AiMapData.TrafficLightPhase.Yellow: return TrafficLightVisualState.YellowNight;
                    case MM2AiMapData.TrafficLightPhase.RedYellow: return TrafficLightVisualState.RedYellowNight;
                    default: return TrafficLightVisualState.RedNight;
                }
            }

            switch (phase)
            {
                case MM2AiMapData.TrafficLightPhase.Green: return TrafficLightVisualState.GreenDay;
                case MM2AiMapData.TrafficLightPhase.Yellow: return TrafficLightVisualState.YellowDay;
                case MM2AiMapData.TrafficLightPhase.RedYellow: return TrafficLightVisualState.RedYellowDay;
                default: return TrafficLightVisualState.RedDay;
            }
        }
    }
}
