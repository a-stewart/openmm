using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using MM2.AI;
using MM2.Archive;
using MM2.Vehicle;
using Unity.Profiling;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Debug = UnityEngine.Debug;

namespace MM2.UI
{
    /// <summary>
    /// Ultra-lightweight Release-build Stopwatch profiler for per-subsystem CPU timing.
    /// Costs a single static bool check when disabled.
    /// </summary>
    public static class MM2PerfProfiler
    {
        public static bool Enabled;

        private sealed class Bucket
        {
            public long TotalTicks;
            public int TotalCalls;
        }

        private static readonly Dictionary<string, Bucket> Buckets =
            new Dictionary<string, Bucket>(32, StringComparer.Ordinal);

        public static long Begin()
        {
            return Enabled ? Stopwatch.GetTimestamp() : 0L;
        }

        public static void End(string name, long startTicks)
        {
            if (!Enabled || startTicks == 0L) return;
            long elapsed = Stopwatch.GetTimestamp() - startTicks;
            if (!Buckets.TryGetValue(name, out Bucket b))
            {
                b = new Bucket();
                Buckets[name] = b;
            }
            b.TotalTicks += elapsed;
            b.TotalCalls++;
        }

        public static void Reset()
        {
            Buckets.Clear();
        }

        public static List<KeyValuePair<string, (double totalMs, int calls)>> SnapshotSorted()
        {
            double tickToMs = 1000.0 / Stopwatch.Frequency;
            var list = new List<KeyValuePair<string, (double totalMs, int calls)>>(Buckets.Count);
            foreach (var kv in Buckets)
            {
                list.Add(new KeyValuePair<string, (double, int)>(
                    kv.Key,
                    (kv.Value.TotalTicks * tickToMs, kv.Value.TotalCalls)));
            }
            list.Sort((a, b) => b.Value.totalMs.CompareTo(a.Value.totalMs));
            return list;
        }
    }

    [DefaultExecutionOrder(-5000)]
    internal sealed class MM2BenchmarkPhaseStart : MonoBehaviour
    {
        public MM2BenchmarkRunner Owner;

        private void FixedUpdate()
        {
            if (Owner != null) Owner.OnEarlyFixedUpdate();
        }

        private void Update()
        {
            if (Owner != null) Owner.OnEarlyUpdate();
        }

        private void LateUpdate()
        {
            if (Owner != null) Owner.OnEarlyLateUpdate();
        }
    }

    [DefaultExecutionOrder(5000)]
    internal sealed class MM2BenchmarkPhaseEnd : MonoBehaviour
    {
        public MM2BenchmarkRunner Owner;

        private void FixedUpdate()
        {
            if (Owner != null) Owner.OnLateFixedUpdate();
        }

        private void Update()
        {
            if (Owner != null) Owner.OnLateUpdate();
        }

        private void LateUpdate()
        {
            if (Owner != null) Owner.OnLateLateUpdate();
        }
    }

    /// <summary>
    /// Deterministic CLI Benchmark Mode (`--benchmark`) that boots straight into a chosen city,
    /// drives autonomously along the road network for a fixed duration, collects exact Release-build
    /// CPU/RenderThread/GPU/Phase/Per-Script/DrawCall telemetry, writes a JSON report, and exits cleanly.
    /// </summary>
    public sealed class MM2BenchmarkRunner : MonoBehaviour
    {
        public static MM2BenchmarkRunner Instance { get; private set; }

        private static bool parsedArgs;
        private static bool cliBenchmarkEnabled;
        private static string cliCity = "london";
        private static string cliVehicle = "";
        private static float cliDuration = 10f;
        private static float cliWarmup = 2.5f;
        private static string cliOutPath = "";
        private static int cliTraffic = -1;
        private static int cliCops = -1;
        private static int cliPeds = -1;
        private static int cliCulling = -1;
        private static int cliShadows = -1;
        private static int cliFsr = -1;
        private static int cliPhysics = -1;
        private static int cliAniso = -1;
        private static int cliAa = -1;
        private static int cliReflections = -1;
        private static int cliBloom = -1;
        private static int cliWater = -1;
        private static int cliDynLights = -1;
        private static int cliNormals = -1;
        private static int cliAtmosphere = -1;
        private static string cliTimeOfDay = "";
        private static string cliWeather = "";

        public static bool IsBenchmarkCommandLineActive
        {
            get
            {
                ParseCommandLineOnce();
                return cliBenchmarkEnabled;
            }
        }

        private static void ParseCommandLineOnce()
        {
            if (parsedArgs) return;
            parsedArgs = true;

            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--benchmark", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "-benchmark", StringComparison.OrdinalIgnoreCase))
                {
                    cliBenchmarkEnabled = true;
                }
                else if (string.Equals(a, "--city", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliCity = args[++i];
                }
                else if (string.Equals(a, "--vehicle", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliVehicle = args[++i];
                }
                else if (string.Equals(a, "--duration", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (float.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out float d))
                        cliDuration = Mathf.Clamp(d, 2f, 120f);
                }
                else if (string.Equals(a, "--warmup", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (float.TryParse(args[++i], NumberStyles.Float, CultureInfo.InvariantCulture, out float w))
                        cliWarmup = Mathf.Clamp(w, 0.5f, 30f);
                }
                else if (string.Equals(a, "--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliOutPath = args[++i];
                }
                else if (string.Equals(a, "--traffic", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliTraffic = Mathf.Clamp(v, 0, 100);
                }
                else if (string.Equals(a, "--cops", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliCops = Mathf.Clamp(v, 0, 100);
                }
                else if (string.Equals(a, "--peds", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliPeds = Mathf.Clamp(v, 0, 100);
                }
                else if (string.Equals(a, "--culling", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliCulling = Mathf.Clamp(v, 0, 3);
                }
                else if (string.Equals(a, "--shadows", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliShadows = Mathf.Clamp(v, 0, 4);
                }
                else if (string.Equals(a, "--fsr", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliFsr = Mathf.Clamp(v, 0, 4);
                }
                else if (string.Equals(a, "--physics", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliPhysics = Mathf.Clamp(v, 0, 1);
                }
                else if (string.Equals(a, "--aniso", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliAniso = Mathf.Clamp(v, 0, 3);
                }
                else if (string.Equals(a, "--aa", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliAa = Mathf.Clamp(v, 0, 3);
                }
                else if (string.Equals(a, "--reflections", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliReflections = Mathf.Clamp(v, 0, 2);
                }
                else if (string.Equals(a, "--bloom", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliBloom = Mathf.Clamp(v, 0, 3);
                }
                else if (string.Equals(a, "--water", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliWater = Mathf.Clamp(v, 0, 1);
                }
                else if (string.Equals(a, "--dynlights", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliDynLights = Mathf.Clamp(v, 0, 2);
                }
                else if (string.Equals(a, "--normals", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliNormals = Mathf.Clamp(v, 0, 2);
                }
                else if (string.Equals(a, "--atmosphere", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    if (int.TryParse(args[++i], out int v)) cliAtmosphere = Mathf.Clamp(v, 0, 1);
                }
                else if (string.Equals(a, "--time", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliTimeOfDay = args[++i];
                }
                else if (string.Equals(a, "--weather", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliWeather = args[++i];
                }
            }
        }

        public static void StartFromCommandLine()
        {
            ParseCommandLineOnce();
            if (!cliBenchmarkEnabled || Instance != null) return;

            GameObject go = new GameObject("MM2_BenchmarkRunner");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<MM2BenchmarkRunner>();
            Instance.BeginBootstrap();
        }

        public static bool TryGetAutopilotControls(out float steer, out float throttle, out bool handbrake)
        {
            if (Instance != null && Instance.autopilotActive)
            {
                steer = Instance.currentAutoSteer;
                throttle = Instance.currentAutoThrottle;
                handbrake = Instance.currentAutoHandbrake;
                return true;
            }
            steer = 0f;
            throttle = 0f;
            handbrake = false;
            return false;
        }

        // Benchmark state
        private bool sceneReady;
        private bool measuring;
        private bool finished;
        private bool autopilotActive;
        private float currentAutoSteer;
        private float currentAutoThrottle;
        private bool currentAutoHandbrake;
        private float phaseTimer;
        private int warmupFrameCount;

        // Deterministic BAI road-following autopilot
        private ArcadeVehicleController playerCar;
        private MM2AiMapData roadMap;
        private MM2AiMapData.BaiDirectedRoad currentRoad;
        private int currentLane;
        private float currentRoadDist;
        private System.Random autopilotRng;
        private float stuckTimer;

        // Frame-phase timestamps (Stopwatch ticks)
        private bool hooksInstalled;
        private long tFixedStart;
        private long tLastFixedEnd;
        private long tUpdateStart;
        private long tUpdateEnd;
        private long tLateStart;
        private long tLateEnd;
        private long tUrpStart;
        private long tUrpEnd;
        private long tCamStart;
        private long tPrevUrpEnd;
        private double accFixedThisFrameMs;
        private int fixedTicksThisFrame;
        private double accMainCamThisFrameMs;
        private double accMapCamThisFrameMs;
        private double accArrCamThisFrameMs;

        // Accumulated benchmark metrics
        private readonly List<double> frameTimesMs = new List<double>(1024);
        private double sumMainThreadMs;
        private double sumActiveCpuMs;
        private double sumRenderThreadMs;
        private double sumGpuMs;
        private double sumPresentWaitMs;
        private double sumPhaseFixedMs;
        private double sumPhaseFixedToUpdateMs;
        private double sumPhaseUpdateMs;
        private double sumPhaseLateMs;
        private double sumPhaseLateToUrpMs;
        private double sumPhaseUrpMs;
        private double sumPhaseEndUrpToNextMs;
        private double sumMainCamMs;
        private double sumMapCamMs;
        private double sumArrCamMs;
        private int sumFixedTicks;
        private long sumDrawCalls;
        private long maxDrawCalls;
        private long sumBatches;
        private long sumSetPass;
        private long maxSetPass;
        private long sumTriangles;
        private long sumVisibleRooms;
        private int totalRoomsSnapshot;
        private int measuredFrames;
        private int gcGen0Start;
        private int gcGen1Start;
        private int gcGen2Start;
        private long managedHeapStartBytes;
        private string sceneAuditSummary = "";

        private ProfilerRecorder recMainThread;
        private ProfilerRecorder recDrawCalls;
        private ProfilerRecorder recBatches;
        private ProfilerRecorder recSetPass;
        private ProfilerRecorder recTriangles;
        private readonly FrameTiming[] timingBuf = new FrameTiming[1];

        private void BeginBootstrap()
        {
            UnityEngine.Random.InitState(12345);
            autopilotRng = new System.Random(12345);

            MM2GameSession.EnsureSettingsLoaded();
            MM2ArchiveSystem.EnsureInitialized();
            MM2PlayerManager.EnsureInitialized();

            // Resolve requested city gracefully (works even if user only has MM1 or custom mod cities)
            string resolvedCity = ResolveCityDisplayName(cliCity);
            MM2GameSession.Location = resolvedCity;
            MM2GameSession.RaceType = "Cruise";
            MM2GameSession.RaceName = "Cruise";
            MM2GameSession.RaceIndex = 0;
            MM2GameSession.Transmission = "Automatic";
            MM2GameSession.TimeOfDay = string.IsNullOrEmpty(cliTimeOfDay) ? "Noon" : cliTimeOfDay;
            MM2GameSession.Weather = string.IsNullOrEmpty(cliWeather) ? "Clear" : cliWeather;
            if (cliTraffic >= 0) MM2GameSession.TrafficDensity = cliTraffic;
            if (cliCops >= 0) MM2GameSession.CopDensity = cliCops;
            if (cliPeds >= 0) MM2GameSession.PedestrianDensity = cliPeds;
            if (cliCulling >= 0) MM2GameSession.RoomVisibilityMode = cliCulling;
            if (cliShadows >= 0) MM2GameSession.ShadowQuality = cliShadows;
            if (cliFsr >= 0) MM2GameSession.FsrMode = cliFsr;
            if (cliPhysics >= 0) MM2GameSession.PhysicsEngine = cliPhysics;
            if (cliAniso >= 0) MM2GameSession.AnisotropicMode = cliAniso;
            if (cliAa >= 0) MM2GameSession.AntiAliasingMode = cliAa;
            if (cliReflections >= 0) MM2GameSession.VehicleReflectionMode = cliReflections;
            if (cliBloom >= 0) MM2GameSession.HdrBloomMode = cliBloom;
            if (cliWater >= 0) MM2GameSession.EnableEnhancedWater = cliWater > 0;
            if (cliDynLights >= 0) MM2GameSession.DynamicVehicleLightsMode = cliDynLights;
            if (cliNormals >= 0) MM2GameSession.SurfaceDetailMode = cliNormals;
            if (cliAtmosphere >= 0) MM2GameSession.EnableAtmosphere = cliAtmosphere > 0;
            MM2GameSession.ShowFpsCounter = true;
            MM2GameSession.EnableDebugMode = true;

            if (!string.IsNullOrEmpty(cliVehicle))
            {
                VehicleSpec vs = VehicleCatalog.GetSpecByBaseName(cliVehicle);
                if (vs != null && !string.IsNullOrEmpty(vs.DisplayName))
                {
                    MM2GameSession.VehicleName = vs.DisplayName;
                }
            }
            else if (string.IsNullOrEmpty(MM2GameSession.VehicleName))
            {
                string[] vNames = VehicleCatalog.VehicleNames;
                if (vNames != null && vNames.Length > 0)
                {
                    MM2GameSession.VehicleName = vNames[0];
                }
            }

            Debug.Log(
                $"[MM2Benchmark] Booting benchmark: city='{MM2GameSession.Location}' vehicle='{MM2GameSession.VehicleName}' " +
                $"duration={cliDuration:F1}s warmup={cliWarmup:F1}s traffic={MM2GameSession.TrafficDensity}% cops={MM2GameSession.CopDensity}% " +
                $"peds={MM2GameSession.PedestrianDensity}% culling={MM2GameSession.RoomVisibilityMode} shadows={MM2GameSession.ShadowQuality} " +
                $"fsr={MM2GameSession.FsrMode} physics={MM2GameSession.PhysicsEngine}");

            var earlyProbe = gameObject.AddComponent<MM2BenchmarkPhaseStart>();
            earlyProbe.Owner = this;
            var lateProbe = gameObject.AddComponent<MM2BenchmarkPhaseEnd>();
            lateProbe.Owner = this;

            SceneManager.sceneLoaded += OnSceneLoaded;
            MM2GameSession.LaunchedFromGoDrive = true;
            SceneManager.LoadScene("GoDrive");
        }

        private static string ResolveCityDisplayName(string requested)
        {
            IReadOnlyList<CitySpec> all = MM2RuntimeCityLoader.GetAllCities();
            if (all != null && all.Count > 0)
            {
                if (!string.IsNullOrEmpty(requested))
                {
                    for (int i = 0; i < all.Count; i++)
                    {
                        CitySpec c = all[i];
                        if (c == null) continue;
                        if (string.Equals(c.MapName, requested, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(c.DisplayName, requested, StringComparison.OrdinalIgnoreCase))
                        {
                            return !string.IsNullOrEmpty(c.DisplayName) ? c.DisplayName : c.MapName;
                        }
                    }
                }
                return !string.IsNullOrEmpty(all[0].DisplayName) ? all[0].DisplayName : all[0].MapName;
            }
            return string.IsNullOrEmpty(requested) ? "Default City" : requested;
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            if (!string.Equals(scene.name, "GoDrive", StringComparison.OrdinalIgnoreCase)) return;

            SceneManager.sceneLoaded -= OnSceneLoaded;
            MM2EnvironmentManager.ApplyUrpPerformanceSettings();

            playerCar = FindFirstObjectByType<ArcadeVehicleController>();
            CitySpec citySpec = MM2RuntimeCityLoader.GetCitySpec(MM2GameSession.Location);
            if (citySpec != null)
            {
                roadMap = MM2AiMapData.Load(citySpec.MapName, citySpec.RaceDir, citySpec.MapName);
            }

            InitAutopilotRoute();
            autopilotActive = true;
            sceneReady = true;
            measuring = false;
            phaseTimer = 0f;

            InstallTimingHooks();
            Debug.Log($"[MM2Benchmark] GoDrive ready. Warming up for {cliWarmup:F1}s before measuring {cliDuration:F1}s...");
        }

        private void InitAutopilotRoute()
        {
            currentRoad = null;
            currentLane = 0;
            currentRoadDist = 0f;
            if (playerCar == null || roadMap == null) return;

            currentRoad = roadMap.FindNearestRoad(playerCar.transform.position, playerCar.transform.forward, out currentLane, out currentRoadDist);
        }

        private void InstallTimingHooks()
        {
            if (hooksInstalled) return;
            hooksInstalled = true;
            recMainThread = ProfilerRecorder.StartNew(ProfilerCategory.Internal, "Main Thread", 1);
            recDrawCalls = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count", 1);
            recBatches = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Batches Count", 1);
            recSetPass = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count", 1);
            recTriangles = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Triangles Count", 1);

            RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
            RenderPipelineManager.endContextRendering += OnEndContextRendering;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
        }

        private void OnDestroy()
        {
            MM2PerfProfiler.Enabled = false;
            SceneManager.sceneLoaded -= OnSceneLoaded;
            if (hooksInstalled)
            {
                RenderPipelineManager.beginContextRendering -= OnBeginContextRendering;
                RenderPipelineManager.endContextRendering -= OnEndContextRendering;
                RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
                RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
                if (recMainThread.Valid) recMainThread.Dispose();
                if (recDrawCalls.Valid) recDrawCalls.Dispose();
                if (recBatches.Valid) recBatches.Dispose();
                if (recSetPass.Valid) recSetPass.Dispose();
                if (recTriangles.Valid) recTriangles.Dispose();
                hooksInstalled = false;
            }
            if (Instance == this) Instance = null;
        }

        internal void OnEarlyFixedUpdate()
        {
            tFixedStart = Stopwatch.GetTimestamp();
            if (tPrevUrpEnd != 0L && fixedTicksThisFrame == 0 && measuring)
            {
                // Gap from end of previous frame's URP to start of next frame's first FixedUpdate/Update
                double gapMs = (tFixedStart - tPrevUrpEnd) * 1000.0 / Stopwatch.Frequency;
                if (gapMs >= 0.0 && gapMs < 500.0) sumPhaseEndUrpToNextMs += gapMs;
                tPrevUrpEnd = 0L;
            }
        }

        internal void OnLateFixedUpdate()
        {
            if (tFixedStart != 0L)
            {
                tLastFixedEnd = Stopwatch.GetTimestamp();
                accFixedThisFrameMs += (tLastFixedEnd - tFixedStart) * 1000.0 / Stopwatch.Frequency;
                fixedTicksThisFrame++;
            }
        }

        internal void OnEarlyUpdate()
        {
            tUpdateStart = Stopwatch.GetTimestamp();
            if (tPrevUrpEnd != 0L && measuring)
            {
                double gapMs = (tUpdateStart - tPrevUrpEnd) * 1000.0 / Stopwatch.Frequency;
                if (gapMs >= 0.0 && gapMs < 500.0) sumPhaseEndUrpToNextMs += gapMs;
                tPrevUrpEnd = 0L;
            }
        }

        internal void OnLateUpdate()
        {
            tUpdateEnd = Stopwatch.GetTimestamp();
        }

        internal void OnEarlyLateUpdate()
        {
            tLateStart = Stopwatch.GetTimestamp();
        }

        internal void OnLateLateUpdate()
        {
            tLateEnd = Stopwatch.GetTimestamp();
        }

        private void OnBeginContextRendering(ScriptableRenderContext ctx, List<Camera> cameras)
        {
            if (IsScreenRenderContext(cameras))
            {
                tUrpStart = Stopwatch.GetTimestamp();
                accMainCamThisFrameMs = 0.0;
                accArrCamThisFrameMs = 0.0;
            }
        }

        private static bool IsScreenRenderContext(List<Camera> cameras)
        {
            if (cameras == null) return false;
            for (int i = 0; i < cameras.Count; i++)
            {
                Camera c = cameras[i];
                if (c != null && c.targetTexture == null) return true;
            }
            return false;
        }

        private void OnBeginCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            tCamStart = Stopwatch.GetTimestamp();
        }

        private void OnEndCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            double ms = (Stopwatch.GetTimestamp() - tCamStart) * 1000.0 / Stopwatch.Frequency;
            if (cam == null) return;
            if (cam.name == "Minimap_OrthoCamera") accMapCamThisFrameMs += ms;
            else if (cam.name == "HudArrow_PerspectiveCamera") accArrCamThisFrameMs += ms;
            else if (cam.targetTexture == null) accMainCamThisFrameMs += ms;
        }

        private void OnEndContextRendering(ScriptableRenderContext ctx, List<Camera> cameras)
        {
            if (!IsScreenRenderContext(cameras)) return;

            tUrpEnd = Stopwatch.GetTimestamp();
            double tickToMs = 1000.0 / Stopwatch.Frequency;

            if (measuring && !finished)
            {
                double dtMs = Time.unscaledDeltaTime * 1000.0;
                frameTimesMs.Add(dtMs);

                double mainMs = recMainThread.Valid ? recMainThread.LastValue * 1e-6 : dtMs;
                double gpuMs = 0.0;
                double rtMs = 0.0;
                double waitMs = 0.0;
                if (FrameTimingManager.GetLatestTimings(1, timingBuf) > 0)
                {
                    gpuMs = timingBuf[0].gpuFrameTime;
                    rtMs = timingBuf[0].cpuRenderThreadFrameTime;
                    waitMs = timingBuf[0].cpuMainThreadPresentWaitTime;
                }

                sumMainThreadMs += mainMs;
                sumActiveCpuMs += Math.Max(0.0, mainMs - waitMs);
                sumRenderThreadMs += rtMs;
                sumGpuMs += gpuMs;
                sumPresentWaitMs += waitMs;

                sumPhaseFixedMs += accFixedThisFrameMs;
                sumFixedTicks += fixedTicksThisFrame;
                if (fixedTicksThisFrame > 0 && tUpdateStart >= tLastFixedEnd && tLastFixedEnd != 0L)
                    sumPhaseFixedToUpdateMs += (tUpdateStart - tLastFixedEnd) * tickToMs;
                if (tUpdateEnd >= tUpdateStart && tUpdateStart != 0L)
                    sumPhaseUpdateMs += (tUpdateEnd - tUpdateStart) * tickToMs;
                if (tLateEnd >= tLateStart && tLateStart != 0L)
                    sumPhaseLateMs += (tLateEnd - tLateStart) * tickToMs;
                if (tUrpStart >= tLateEnd && tLateEnd != 0L)
                    sumPhaseLateToUrpMs += (tUrpStart - tLateEnd) * tickToMs;
                if (tUrpEnd >= tUrpStart && tUrpStart != 0L)
                    sumPhaseUrpMs += (tUrpEnd - tUrpStart) * tickToMs;

                sumMainCamMs += accMainCamThisFrameMs;
                sumMapCamMs += accMapCamThisFrameMs;
                sumArrCamMs += accArrCamThisFrameMs;

                long dc = recDrawCalls.Valid ? recDrawCalls.LastValue : 0L;
                long bat = recBatches.Valid ? recBatches.LastValue : 0L;
                long sp = recSetPass.Valid ? recSetPass.LastValue : 0L;
                long tri = recTriangles.Valid ? recTriangles.LastValue : 0L;

                sumDrawCalls += dc;
                if (dc > maxDrawCalls) maxDrawCalls = dc;
                sumBatches += bat;
                sumSetPass += sp;
                if (sp > maxSetPass) maxSetPass = sp;
                sumTriangles += tri;

                MM2RoomVisibilityManager vis = MM2RoomVisibilityManager.ActiveInstance;
                if (vis != null && vis.TotalRoomCount > 0)
                {
                    sumVisibleRooms += vis.VisibleRoomCount;
                    totalRoomsSnapshot = vis.TotalRoomCount;
                }

                measuredFrames++;
            }

            accFixedThisFrameMs = 0.0;
            accMapCamThisFrameMs = 0.0;
            fixedTicksThisFrame = 0;
            tPrevUrpEnd = tUrpEnd;
        }

        private void Update()
        {
            if (!sceneReady || finished) return;

            FrameTimingManager.CaptureFrameTimings();
            StepAutopilot(Time.unscaledDeltaTime);

            if (!measuring)
            {
                // Clamp delta during warmup so the initial LoadScene() stall never skips warmup or pollutes stats
                phaseTimer += Mathf.Min(Time.unscaledDeltaTime, 0.05f);
                warmupFrameCount++;
                if (phaseTimer >= cliWarmup && warmupFrameCount >= 30)
                {
                    measuring = true;
                    phaseTimer = 0f;
                    measuredFrames = 0;
                    frameTimesMs.Clear();
                    sumMainThreadMs = sumActiveCpuMs = sumRenderThreadMs = sumGpuMs = sumPresentWaitMs = 0.0;
                    sumPhaseFixedMs = sumPhaseFixedToUpdateMs = sumPhaseUpdateMs = sumPhaseLateMs = 0.0;
                    sumPhaseLateToUrpMs = sumPhaseUrpMs = sumPhaseEndUrpToNextMs = 0.0;
                    sumMainCamMs = sumMapCamMs = sumArrCamMs = 0.0;
                    sumFixedTicks = 0;
                    sumDrawCalls = maxDrawCalls = sumBatches = sumSetPass = maxSetPass = sumTriangles = sumVisibleRooms = 0L;
                    MM2PerfProfiler.Reset();
                    MM2PerfProfiler.Enabled = true;
                    gcGen0Start = GC.CollectionCount(0);
                    gcGen1Start = GC.CollectionCount(1);
                    gcGen2Start = GC.CollectionCount(2);
                    managedHeapStartBytes = GC.GetTotalMemory(false);
                    sceneAuditSummary = CaptureSceneAuditSummary();
                    Debug.Log($"[MM2Benchmark] Warmup complete ({warmupFrameCount} frames). Recording telemetry for {cliDuration:F1}s...");
                }
            }
            else
            {
                phaseTimer += Time.unscaledDeltaTime;
                if (phaseTimer >= cliDuration)
                {
                    FinishAndWriteReport();
                }
            }
        }

        private void StepAutopilot(float dt)
        {
            if (playerCar == null)
            {
                playerCar = FindFirstObjectByType<ArcadeVehicleController>();
                if (playerCar == null) return;
                InitAutopilotRoute();
            }

            float speedMph = playerCar.CurrentSpeedMph;
            if (speedMph < 2.5f) stuckTimer += dt;
            else stuckTimer = 0f;

            // Default gentle cruise if no BAI road data is available
            if (roadMap == null || currentRoad == null)
            {
                currentAutoSteer = 0f;
                currentAutoThrottle = speedMph < 35f ? 0.65f : 0.15f;
                currentAutoHandbrake = false;
                return;
            }

            // Re-project vehicle onto current road segment and look 16m ahead
            Vector3 carPos = playerCar.transform.position;
            float bestD = currentRoadDist;
            float bestSq = float.MaxValue;
            float searchStart = Mathf.Max(0f, currentRoadDist - 12f);
            float searchEnd = Mathf.Min(currentRoad.TotalLength, currentRoadDist + 32f);
            for (float d = searchStart; d <= searchEnd; d += 3f)
            {
                currentRoad.SampleLanePose(currentLane, d, out Vector3 p, out _, out _);
                float dx = p.x - carPos.x;
                float dz = p.z - carPos.z;
                float sq = dx * dx + dz * dz;
                if (sq < bestSq)
                {
                    bestSq = sq;
                    bestD = d;
                }
            }
            currentRoadDist = bestD;

            // Advance to next road when near intersection or if pushed far off-road
            if (bestSq > 28f * 28f || stuckTimer > 2.2f)
            {
                currentRoad = roadMap.FindNearestRoad(carPos, playerCar.transform.forward, out currentLane, out currentRoadDist);
                stuckTimer = 0f;
            }
            else if (currentRoadDist >= currentRoad.TotalLength - 14f)
            {
                var next = roadMap.ChooseNextOutgoingRoad(currentRoad, autopilotRng);
                if (next != null)
                {
                    currentRoad = next;
                    currentLane = Mathf.Clamp(currentLane, 0, Mathf.Max(0, currentRoad.LaneCount - 1));
                    currentRoadDist = 0f;
                }
            }

            if (currentRoad == null)
            {
                currentAutoSteer = 0f;
                currentAutoThrottle = 0.5f;
                currentAutoHandbrake = false;
                return;
            }

            float lookAheadDist = Mathf.Min(currentRoad.TotalLength, currentRoadDist + 16f);
            currentRoad.SampleLanePose(currentLane, lookAheadDist, out Vector3 targetPos, out _, out _);
            Vector3 toTarget = targetPos - carPos;
            toTarget.y = 0f;
            Vector3 fwd = playerCar.transform.forward;
            fwd.y = 0f;
            if (toTarget.sqrMagnitude > 0.25f && fwd.sqrMagnitude > 0.01f)
            {
                float signedAngle = Vector3.SignedAngle(fwd.normalized, toTarget.normalized, Vector3.up);
                currentAutoSteer = Mathf.Clamp(signedAngle / 28f, -1f, 1f);
            }
            else
            {
                currentAutoSteer = 0f;
            }

            float targetMph = Mathf.Abs(currentAutoSteer) > 0.55f ? 26f : 42f;
            currentAutoThrottle = speedMph < targetMph ? 0.75f : (speedMph > targetMph + 8f ? -0.25f : 0.15f);
            currentAutoHandbrake = false;
        }

        private string CaptureSceneAuditSummary()
        {
            var groups = new Dictionary<string, (int rnd, int sub, int transp, int shadow)>(StringComparer.OrdinalIgnoreCase);
            Renderer[] allRenderers = FindObjectsByType<Renderer>(FindObjectsSortMode.None);
            int totalRnd = 0, totalSub = 0, totalTransp = 0, totalShadow = 0;

            for (int i = 0; i < allRenderers.Length; i++)
            {
                Renderer r = allRenderers[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;

                string grp = "Other";
                Transform tf = r.transform;
                while (tf != null)
                {
                    string n = tf.name;
                    if (n.EndsWith("_RoomClusters", StringComparison.OrdinalIgnoreCase)) { grp = "RoomClusters"; break; }
                    if (n.EndsWith("_Landmarks", StringComparison.OrdinalIgnoreCase)) { grp = "Landmarks"; break; }
                    if (n.EndsWith("_Bangers", StringComparison.OrdinalIgnoreCase)) { grp = "Bangers"; break; }
                    if (n.EndsWith("_Drawbridges", StringComparison.OrdinalIgnoreCase)) { grp = "Drawbridges"; break; }
                    if (n == "MM2_ParkedCars") { grp = "ParkedCars"; break; }
                    if (n.IndexOf("Traffic", StringComparison.OrdinalIgnoreCase) >= 0) { grp = "Traffic"; break; }
                    if (n.IndexOf("Police", StringComparison.OrdinalIgnoreCase) >= 0) { grp = "Police"; break; }
                    if (n.IndexOf("Pedestrian", StringComparison.OrdinalIgnoreCase) >= 0) { grp = "Pedestrians"; break; }
                    if (n.IndexOf("SpecialTraffic", StringComparison.OrdinalIgnoreCase) >= 0) { grp = "SpecialTraffic"; break; }
                    if (n == "PlayerVehicle") { grp = "PlayerVehicle"; break; }
                    if (n == "MM2_MinimapWorld") { grp = "Minimap"; break; }
                    tf = tf.parent;
                }

                Material[] mats = r.sharedMaterials;
                int subCount = (mats != null && mats.Length > 0) ? mats.Length : 1;
                int transpCount = 0;
                if (mats != null)
                {
                    for (int m = 0; m < mats.Length; m++)
                    {
                        if (mats[m] != null && mats[m].renderQueue >= (int)RenderQueue.Transparent) transpCount++;
                    }
                }
                int sh = r.shadowCastingMode != ShadowCastingMode.Off ? 1 : 0;
                totalRnd++;
                totalSub += subCount;
                totalTransp += transpCount;
                totalShadow += sh;
                groups.TryGetValue(grp, out var cur);
                groups[grp] = (cur.rnd + 1, cur.sub + subCount, cur.transp + transpCount, cur.shadow + sh);
            }

            var sb = new StringBuilder();
            sb.Append($"Total(rnd={totalRnd},sub={totalSub},transp={totalTransp},sh={totalShadow})");
            foreach (var kv in groups)
            {
                sb.Append($" | {kv.Key}(rnd={kv.Value.rnd},sub={kv.Value.sub},tr={kv.Value.transp},sh={kv.Value.shadow})");
            }
            return sb.ToString();
        }

        private void FinishAndWriteReport()
        {
            finished = true;
            measuring = false;
            autopilotActive = false;
            MM2PerfProfiler.Enabled = false;

            int n = Math.Max(1, measuredFrames);
            double totalDurationMs = 0.0;
            for (int i = 0; i < frameTimesMs.Count; i++) totalDurationMs += frameTimesMs[i];
            double avgFrameMs = totalDurationMs / n;
            double avgFps = avgFrameMs > 0.001 ? 1000.0 / avgFrameMs : 0.0;

            var sorted = new List<double>(frameTimesMs);
            sorted.Sort();
            double p50Ms = sorted.Count > 0 ? sorted[sorted.Count / 2] : avgFrameMs;
            double p95Ms = sorted.Count > 0 ? sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95))] : avgFrameMs;
            double p99Ms = sorted.Count > 0 ? sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.99))] : avgFrameMs;
            double maxFrameMs = sorted.Count > 0 ? sorted[sorted.Count - 1] : avgFrameMs;
            double onePercentLowFps = p99Ms > 0.001 ? 1000.0 / p99Ms : 0.0;
            double minFps = maxFrameMs > 0.001 ? 1000.0 / maxFrameMs : 0.0;

            int gen0 = GC.CollectionCount(0) - gcGen0Start;
            int gen1 = GC.CollectionCount(1) - gcGen1Start;
            int gen2 = GC.CollectionCount(2) - gcGen2Start;
            double heapMb = GC.GetTotalMemory(false) / (1024.0 * 1024.0);
            double heapDeltaKbPerFrame = ((GC.GetTotalMemory(false) - managedHeapStartBytes) / 1024.0) / n;

            var scriptBuckets = MM2PerfProfiler.SnapshotSorted();

            string outPath = cliOutPath;
            if (string.IsNullOrEmpty(outPath))
            {
                DirectoryInfo parentDir = Directory.GetParent(Application.dataPath);
                string rootDir = parentDir != null ? parentDir.FullName : Application.dataPath;
                outPath = Path.Combine(rootDir, "benchmark_results.json");
            }

            var ic = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendLine($"  \"timestamp\": \"{DateTime.Now.ToString("O", ic)}\",");
            sb.AppendLine($"  \"city\": \"{EscapeJson(MM2GameSession.Location)}\",");
            sb.AppendLine($"  \"vehicle\": \"{EscapeJson(MM2GameSession.VehicleName)}\",");
            sb.AppendLine($"  \"resolution\": \"{Screen.width}x{Screen.height}\",");
            sb.AppendLine($"  \"graphicsDevice\": \"{EscapeJson(SystemInfo.graphicsDeviceName)}\",");
            sb.AppendLine($"  \"graphicsAPI\": \"{EscapeJson(SystemInfo.graphicsDeviceType.ToString())}\",");
            sb.AppendLine($"  \"settings\": {{");
            sb.AppendLine($"    \"cullingMode\": {MM2GameSession.RoomVisibilityMode},");
            sb.AppendLine($"    \"shadowQuality\": {MM2GameSession.ShadowQuality},");
            sb.AppendLine($"    \"fsrMode\": {MM2GameSession.FsrMode},");
            sb.AppendLine($"    \"anisotropicMode\": {MM2GameSession.AnisotropicMode},");
            sb.AppendLine($"    \"antiAliasingMode\": {MM2GameSession.AntiAliasingMode},");
            sb.AppendLine($"    \"ssao\": {(MM2GameSession.EnableSsao ? "true" : "false")},");
            sb.AppendLine($"    \"reflectionMode\": {MM2GameSession.VehicleReflectionMode},");
            sb.AppendLine($"    \"hdrBloomMode\": {MM2GameSession.HdrBloomMode},");
            sb.AppendLine($"    \"enhancedWater\": {(MM2GameSession.EnableEnhancedWater ? "true" : "false")},");
            sb.AppendLine($"    \"dynamicVehicleLights\": {MM2GameSession.DynamicVehicleLightsMode},");
            sb.AppendLine($"    \"surfaceDetailMode\": {MM2GameSession.SurfaceDetailMode},");
            sb.AppendLine($"    \"atmosphere\": {(MM2GameSession.EnableAtmosphere ? "true" : "false")},");
            sb.AppendLine($"    \"physicsEngine\": {MM2GameSession.PhysicsEngine},");
            sb.AppendLine($"    \"trafficDensity\": {MM2GameSession.TrafficDensity},");
            sb.AppendLine($"    \"copDensity\": {MM2GameSession.CopDensity},");
            sb.AppendLine($"    \"pedDensity\": {MM2GameSession.PedestrianDensity}");
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"summary\": {{");
            sb.AppendLine($"    \"frames\": {measuredFrames},");
            sb.AppendLine($"    \"durationSeconds\": {(totalDurationMs / 1000.0).ToString("F2", ic)},");
            sb.AppendLine($"    \"avgFps\": {avgFps.ToString("F2", ic)},");
            sb.AppendLine($"    \"onePercentLowFps\": {onePercentLowFps.ToString("F2", ic)},");
            sb.AppendLine($"    \"minFps\": {minFps.ToString("F2", ic)},");
            sb.AppendLine($"    \"avgFrameMs\": {avgFrameMs.ToString("F2", ic)},");
            sb.AppendLine($"    \"p50FrameMs\": {p50Ms.ToString("F2", ic)},");
            sb.AppendLine($"    \"p95FrameMs\": {p95Ms.ToString("F2", ic)},");
            sb.AppendLine($"    \"p99FrameMs\": {p99Ms.ToString("F2", ic)},");
            sb.AppendLine($"    \"maxFrameMs\": {maxFrameMs.ToString("F2", ic)}");
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"timingsAvgMs\": {{");
            sb.AppendLine($"    \"mainThreadTotal\": {(sumMainThreadMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"activeCpu\": {(sumActiveCpuMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"renderThread\": {(sumRenderThreadMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"gpu\": {(sumGpuMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"presentWait\": {(sumPresentWaitMs / n).ToString("F3", ic)}");
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"framePhasesAvgMs\": {{");
            sb.AppendLine($"    \"fixedUpdate\": {(sumPhaseFixedMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"fixedToUpdatePhysX\": {(sumPhaseFixedToUpdateMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"fixedTicksPerFrame\": {((double)sumFixedTicks / n).ToString("F2", ic)},");
            sb.AppendLine($"    \"update\": {(sumPhaseUpdateMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"lateUpdate\": {(sumPhaseLateMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"lateUpdateToUrp\": {(sumPhaseLateToUrpMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"urpContext\": {(sumPhaseUrpMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"urpMainCam\": {(sumMainCamMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"urpMinimapCam\": {(sumMapCamMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"urpArrowCam\": {(sumArrCamMs / n).ToString("F3", ic)},");
            sb.AppendLine($"    \"endUrpToNextFrame\": {(sumPhaseEndUrpToNextMs / n).ToString("F3", ic)}");
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"scriptsAvgMs\": {{");
            for (int i = 0; i < scriptBuckets.Count; i++)
            {
                var kv = scriptBuckets[i];
                double avgMs = kv.Value.totalMs / n;
                string comma = (i + 1 < scriptBuckets.Count) ? "," : "";
                sb.AppendLine($"    \"{EscapeJson(kv.Key)}\": {avgMs.ToString("F3", ic)}{comma}");
            }
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"renderStats\": {{");
            sb.AppendLine($"    \"avgDrawCalls\": {(sumDrawCalls / n)},");
            sb.AppendLine($"    \"maxDrawCalls\": {maxDrawCalls},");
            sb.AppendLine($"    \"avgBatches\": {(sumBatches / n)},");
            sb.AppendLine($"    \"avgSetPassCalls\": {(sumSetPass / n)},");
            sb.AppendLine($"    \"maxSetPassCalls\": {maxSetPass},");
            sb.AppendLine($"    \"avgTriangles\": {(sumTriangles / n)},");
            sb.AppendLine($"    \"avgVisibleRooms\": {(sumVisibleRooms / n)},");
            sb.AppendLine($"    \"totalRooms\": {totalRoomsSnapshot}");
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"gc\": {{");
            sb.AppendLine($"    \"gen0\": {gen0},");
            sb.AppendLine($"    \"gen1\": {gen1},");
            sb.AppendLine($"    \"gen2\": {gen2},");
            sb.AppendLine($"    \"managedHeapMB\": {heapMb.ToString("F2", ic)},");
            sb.AppendLine($"    \"netHeapDeltaKBPerFrame\": {heapDeltaKbPerFrame.ToString("F2", ic)}");
            sb.AppendLine($"  }},");
            sb.AppendLine($"  \"sceneAudit\": \"{EscapeJson(sceneAuditSummary)}\"");
            sb.AppendLine("}");

            try
            {
                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(outPath, sb.ToString(), Encoding.UTF8);
                Debug.Log($"[MM2Benchmark] DONE! Avg {avgFps:F1} FPS (1% low {onePercentLowFps:F1}, {avgFrameMs:F1}ms) | Written to: {outPath}");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[MM2Benchmark] Failed to write report to '{outPath}': {ex.Message}");
            }

#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit(0);
#endif
        }

        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
        }
    }
}
