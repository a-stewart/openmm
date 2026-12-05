using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif
using MM2.Archive;

namespace MM2.Vehicle
{
    [RequireComponent(typeof(ArcadeVehicleController))]
    public class VehicleAudio : MonoBehaviour
    {
        public enum RoadSurfaceKind
        {
            Asphalt = 0,
            WetAsphalt = 1,
            Grass = 2,
            DirtOrSand = 3,
            Cobble = 4,
            Snow = 5,
            ShallowWater = 6
        }

        public RoadSurfaceKind CurrentRoadSurface => currentSurface;

        [Header("Audio Clips")]
        public AudioClip engineIdleClip;
        public AudioClip engineDriveClip;
        public AudioClip hornClip;

        [Header("Engine Pitch Settings")]
        [Tooltip("Minimum engine pitch at idle")]
        public float minPitch = 0.8f;
        [Tooltip("Maximum engine pitch at top speed")]
        public float maxPitch = 2.2f;

        private ArcadeVehicleController controller;
        private AudioSource idleSource;
        private AudioSource driveSource;
        private AudioSource hornSource;
        private AudioSource skidSource;
        private AudioSource surfaceRollSource;
        private AudioSource suspensionSource;
        private AudioSource heavyReverseSource;
        private AudioSource heavyAirBrakeSource;

        private AudioClip sirenClip;

        // Cached dynamic surface/chassis clips loaded lazily from mounted archives
        private bool auxiliaryClipsLoaded;
        private AudioClip drySkidClip;
        private AudioClip wetSkidClip;
        private AudioClip grassSkidClip;
        private AudioClip cobbleSkidClip;
        private AudioClip snowSkidClip;

        private AudioClip grassRollClip;
        private AudioClip cobbleRollClip;
        private AudioClip snowRollClip;

        private AudioClip suspensionThumpClip;
        private AudioClip busAirBrakeClip;
        private AudioClip ddAirBrakeClip;
        private AudioClip semiAirBrakeClip;
        private AudioClip heavyReverseClip;

        // Heavy-vehicle profile state
        private string activeVehicleBasename = "";
        private bool isHeavyVehicle;
        private bool isSemiTruck;
        private bool isDoubleDeckerBus;

        // Live state tracking
        private RoadSurfaceKind currentSurface = RoadSurfaceKind.Asphalt;
        private float nextSurfaceProbeTime;
        private float smoothedSkidVolume;
        private float smoothedRollVolume;
        private float airborneDuration;
        private float lastSuspensionThumpTime = -10f;
        private bool wasBrakingHard;
        private float peakSpeedBeforeBrakeMph;
        private float lastAirBrakeTime = -10f;

        private void Awake()
        {
            controller = GetComponent<ArcadeVehicleController>();

            idleSource = CreateAudioSource(loop: true, spatialBlend: 0.5f);
            driveSource = CreateAudioSource(loop: true, spatialBlend: 0.5f);
            hornSource = CreateAudioSource(loop: false, spatialBlend: 0.5f);

            skidSource = CreateAudioSource(loop: true, spatialBlend: 0.35f);
            skidSource.volume = 0f;

            surfaceRollSource = CreateAudioSource(loop: true, spatialBlend: 0.35f);
            surfaceRollSource.volume = 0f;

            suspensionSource = CreateAudioSource(loop: false, spatialBlend: 0.35f);
            heavyReverseSource = CreateAudioSource(loop: true, spatialBlend: 0.45f);
            heavyReverseSource.volume = 0f;

            heavyAirBrakeSource = CreateAudioSource(loop: false, spatialBlend: 0.45f);

            if (engineIdleClip != null)
            {
                idleSource.clip = engineIdleClip;
                idleSource.Play();
            }

            if (engineDriveClip != null)
            {
                driveSource.clip = engineDriveClip;
                driveSource.Play();
            }

            if (hornClip != null)
            {
                hornSource.clip = hornClip;
            }
        }

        private AudioSource CreateAudioSource(bool loop, float spatialBlend)
        {
            AudioSource src = gameObject.AddComponent<AudioSource>();
            src.loop = loop;
            src.playOnAwake = false;
            src.spatialBlend = spatialBlend;
            return src;
        }

        public void SetVehicleProfile(string vehicleBasename)
        {
            activeVehicleBasename = vehicleBasename != null ? vehicleBasename.ToLowerInvariant() : "";
            isSemiTruck = activeVehicleBasename.Contains("semi") || activeVehicleBasename.Contains("freight");
            isDoubleDeckerBus = activeVehicleBasename.Contains("ddbus");
            bool isBusOrFire = activeVehicleBasename.Contains("bus") || activeVehicleBasename.Contains("ftruck") || activeVehicleBasename.Contains("fire");
            bool isHeavyMass = controller != null && controller.carSimConfig != null && controller.carSimConfig.Mass >= 3600f;
            isHeavyVehicle = isSemiTruck || isDoubleDeckerBus || isBusOrFire || isHeavyMass;

            wasBrakingHard = false;
            peakSpeedBeforeBrakeMph = 0f;
            if (heavyReverseSource != null && heavyReverseSource.isPlaying)
            {
                heavyReverseSource.Stop();
            }
        }

        public void SwitchAudioClips(AudioClip newIdle, AudioClip newDrive, AudioClip newHorn)
        {
            if (newIdle != null)
            {
                engineIdleClip = newIdle;
                if (idleSource != null)
                {
                    idleSource.clip = newIdle;
                    if (gameObject.activeInHierarchy) idleSource.Play();
                }
            }

            if (newDrive != null)
            {
                engineDriveClip = newDrive;
                if (driveSource != null)
                {
                    driveSource.clip = newDrive;
                    if (gameObject.activeInHierarchy) driveSource.Play();
                }
            }

            if (newHorn != null)
            {
                hornClip = newHorn;
            }
            if (hornSource != null)
            {
                hornSource.Stop();
                hornSource.loop = false;
                hornSource.clip = newHorn;
            }
        }

        private void EnsureAuxiliaryClipsLoaded()
        {
            if (auxiliaryClipsLoaded) return;
            auxiliaryClipsLoaded = true;

            drySkidClip = LoadFirstAvailableClip("tireskid1.22k", "tireskid2.22k", "tireskid3.22k", "tireskid1", "skid");
            wetSkidClip = LoadFirstAvailableClip("wetskid.22k", "wetskid2.22k", "wetskid");
            grassSkidClip = LoadFirstAvailableClip("surfacegrassskid.22k", "grassskidwet.22k", "surfacegrassskid");
            cobbleSkidClip = LoadFirstAvailableClip("skidcobble.22k", "skidflagstone1.22k", "skidcobble");
            snowSkidClip = LoadFirstAvailableClip("snowskid.22k", "snowskid");

            grassRollClip = LoadFirstAvailableClip("surfacegrass.22k", "surfacegrass");
            cobbleRollClip = LoadFirstAvailableClip("caroncobble.22k", "caroncobble");
            snowRollClip = LoadFirstAvailableClip("surfacesnow.22k", "surfacesnow");

            suspensionThumpClip = LoadFirstAvailableClip("suspension3.22k", "suspension3");

            busAirBrakeClip = LoadFirstAvailableClip("busbreakstop.22k", "DDAirBreak.22k", "freightairblow.22k");
            ddAirBrakeClip = LoadFirstAvailableClip("DDAirBreak.22k", "busbreakstop.22k", "freightairblow.22k");
            semiAirBrakeClip = LoadFirstAvailableClip("freightairblow.22k", "busbreakstop.22k", "DDAirBreak.22k");
            heavyReverseClip = LoadFirstAvailableClip("freightreverse.22k", "reverse.22k", "freightreverse", "reverse");
        }

        private static AudioClip LoadFirstAvailableClip(params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                AudioClip clip = MM2RuntimeDecoders.LoadAudioClip(names[i]);
                if (clip != null) return clip;
            }
            return null;
        }

        private void Update()
        {
            if (controller == null) return;

            EnsureAuxiliaryClipsLoaded();

            var dmg = controller.VehicleDamage;
            if (dmg != null && dmg.IsTotaled)
            {
                SilenceAllLoops();
                if (controller.sirensOn) controller.SetSirens(false);
                return;
            }

            float speedMph = controller.CurrentSpeedMph;
            float speedRatio = Mathf.Clamp01(speedMph / Mathf.Max(1f, controller.maxSpeedMph));
            float throttle = Mathf.Abs(controller.CurrentThrottle);

            // Dynamically blend pitch between idle and high rev
            float targetPitch = Mathf.Lerp(minPitch, maxPitch, (speedRatio * 0.7f) + (throttle * 0.3f));

            // Add subtle engine sputter/flutter when smoking & heavily damaged
            if (dmg != null && dmg.Damage01 > 0.60f)
            {
                float sputterStrength = Mathf.InverseLerp(0.60f, 1.0f, dmg.Damage01) * 0.14f;
                float flutter = Mathf.Sin(Time.time * 34f) * 0.6f + Mathf.Sin(Time.time * 53f) * 0.4f;
                targetPitch = Mathf.Max(0.45f, targetPitch + flutter * sputterStrength);
            }

            if (idleSource != null)
            {
                idleSource.pitch = Mathf.Lerp(idleSource.pitch, targetPitch, Time.deltaTime * 6f);
                idleSource.volume = Mathf.Lerp(0.8f, 0.2f, speedRatio);
            }

            if (driveSource != null)
            {
                driveSource.pitch = Mathf.Lerp(driveSource.pitch, targetPitch, Time.deltaTime * 6f);
                driveSource.volume = Mathf.Lerp(0.2f, 1.0f, (speedRatio * 0.6f) + (throttle * 0.4f));
            }

            // Probe ground material periodically for surface-aware tire squeal & rolling sound
            if (Time.time >= nextSurfaceProbeTime)
            {
                nextSurfaceProbeTime = Time.time + 0.14f;
                currentSurface = DetectCurrentRoadSurface();
            }

            UpdateTireSquealAndSurfaceAudio(speedMph);
            UpdateSuspensionAudio();
            UpdateHeavyVehicleAudio(speedMph);
            UpdateHornAndSirenInput();
        }

        private void SilenceAllLoops()
        {
            if (idleSource != null) idleSource.volume = Mathf.MoveTowards(idleSource.volume, 0f, Time.deltaTime * 3f);
            if (driveSource != null) driveSource.volume = Mathf.MoveTowards(driveSource.volume, 0f, Time.deltaTime * 3f);
            if (skidSource != null) skidSource.volume = Mathf.MoveTowards(skidSource.volume, 0f, Time.deltaTime * 5f);
            if (surfaceRollSource != null) surfaceRollSource.volume = Mathf.MoveTowards(surfaceRollSource.volume, 0f, Time.deltaTime * 5f);
            if (heavyReverseSource != null && heavyReverseSource.isPlaying) heavyReverseSource.Stop();
            if (hornSource != null && hornSource.isPlaying) hornSource.Stop();
        }

        private void UpdateTireSquealAndSurfaceAudio(float speedMph)
        {
            IVehiclePhysicsEngine engine = controller.ActivePhysicsEngine;
            int groundedCount = 0;
            float maxSlip = 0f;

            if (engine != null)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (engine.TryGetWheelContact(i, out VehicleWheelContact c) && c.Grounded)
                    {
                        groundedCount++;
                        if (c.SlipIntensity > maxSlip) maxSlip = c.SlipIntensity;
                    }
                }
            }

            // 1. Tire squeal / skid loop
            if (skidSource != null)
            {
                AudioClip desiredSkid = SelectSkidClipForSurface(currentSurface);
                if (desiredSkid != null && skidSource.clip != desiredSkid)
                {
                    bool wasPlaying = skidSource.isPlaying;
                    skidSource.clip = desiredSkid;
                    if (wasPlaying) skidSource.Play();
                }

                float targetSkidVol = 0f;
                if (groundedCount > 0 && speedMph > 2.5f && maxSlip > 0.24f)
                {
                    float slipNorm = Mathf.Clamp01((maxSlip - 0.24f) / 0.76f);
                    float speedGate = Mathf.Clamp01((speedMph - 2.5f) / 14f);
                    targetSkidVol = slipNorm * speedGate * 0.56f;
                }

                smoothedSkidVolume = Mathf.MoveTowards(
                    smoothedSkidVolume,
                    targetSkidVol,
                    Time.deltaTime * (targetSkidVol > smoothedSkidVolume ? 5.5f : 3.2f));

                skidSource.volume = smoothedSkidVolume;
                skidSource.pitch = Mathf.Lerp(0.84f, 1.16f, Mathf.Clamp01(speedMph / 75f) * 0.55f + maxSlip * 0.45f);

                if (smoothedSkidVolume > 0.01f)
                {
                    if (skidSource.clip != null && !skidSource.isPlaying) skidSource.Play();
                }
                else if (skidSource.isPlaying)
                {
                    skidSource.Stop();
                }
            }

            // 2. Specialty surface rolling audio (cobblestone, grass/dirt, snow)
            if (surfaceRollSource != null)
            {
                AudioClip desiredRoll = SelectRollingClipForSurface(currentSurface);
                if (desiredRoll != null && surfaceRollSource.clip != desiredRoll)
                {
                    surfaceRollSource.clip = desiredRoll;
                    if (surfaceRollSource.isPlaying) surfaceRollSource.Play();
                }

                float targetRollVol = 0f;
                if (desiredRoll != null && groundedCount > 0 && speedMph > 3.5f)
                {
                    targetRollVol = Mathf.Clamp01((speedMph - 3.5f) / 40f) * 0.42f;
                }

                smoothedRollVolume = Mathf.MoveTowards(smoothedRollVolume, targetRollVol, Time.deltaTime * 3.0f);
                surfaceRollSource.volume = smoothedRollVolume;
                surfaceRollSource.pitch = Mathf.Lerp(0.75f, 1.32f, Mathf.Clamp01(speedMph / 65f));

                if (smoothedRollVolume > 0.01f && desiredRoll != null)
                {
                    if (!surfaceRollSource.isPlaying) surfaceRollSource.Play();
                }
                else if (surfaceRollSource.isPlaying)
                {
                    surfaceRollSource.Stop();
                }
            }
        }

        private void UpdateSuspensionAudio()
        {
            if (suspensionSource == null || suspensionThumpClip == null) return;

            IVehiclePhysicsEngine engine = controller.ActivePhysicsEngine;
            if (engine == null) return;

            int groundedCount = 0;
            float maxCompRate = 0f;
            for (int i = 0; i < 4; i++)
            {
                if (engine.TryGetWheelContact(i, out VehicleWheelContact c) && c.Grounded)
                {
                    groundedCount++;
                    if (c.CompressionRate > maxCompRate) maxCompRate = c.CompressionRate;
                }
            }

            if (groundedCount == 0)
            {
                airborneDuration += Time.deltaTime;
                return;
            }

            bool landedHard = airborneDuration >= 0.18f;
            float prevAirborne = airborneDuration;
            airborneDuration = 0f;

            if (Time.time - lastSuspensionThumpTime < 0.28f) return;

            if (landedHard || maxCompRate >= 2.75f)
            {
                lastSuspensionThumpTime = Time.time;
                float airSeverity = landedHard ? Mathf.Clamp01((prevAirborne - 0.12f) / 0.75f) : 0f;
                float compSeverity = Mathf.Clamp01((maxCompRate - 2.0f) / 6.0f);
                float vol = Mathf.Lerp(0.24f, 0.72f, Mathf.Max(airSeverity, compSeverity));
                suspensionSource.pitch = Random.Range(0.88f, 1.10f);
                suspensionSource.PlayOneShot(suspensionThumpClip, vol);
            }
        }

        private void UpdateHeavyVehicleAudio(float speedMph)
        {
            if (!isHeavyVehicle)
            {
                if (heavyReverseSource != null && heavyReverseSource.isPlaying) heavyReverseSource.Stop();
                return;
            }

            // Reverse warning beeper while reversing
            if (heavyReverseSource != null && heavyReverseClip != null)
            {
                bool reversing = controller.IsReversing && !ArcadeVehicleController.IsInputLocked;
                if (reversing)
                {
                    if (heavyReverseSource.clip != heavyReverseClip) heavyReverseSource.clip = heavyReverseClip;
                    heavyReverseSource.volume = 0.42f;
                    heavyReverseSource.pitch = 1.0f;
                    if (!heavyReverseSource.isPlaying) heavyReverseSource.Play();
                }
                else if (heavyReverseSource.isPlaying)
                {
                    heavyReverseSource.Stop();
                }
            }

            // Pneumatic air-brake release hiss after firm braking
            float fwdMs = controller.ForwardSpeedMs;
            bool brakingHard = controller.IsHandbrakeActive || (fwdMs > 1.2f && controller.CurrentThrottle < -0.25f);
            if (brakingHard)
            {
                if (!wasBrakingHard)
                {
                    peakSpeedBeforeBrakeMph = speedMph;
                }
                else if (speedMph > peakSpeedBeforeBrakeMph)
                {
                    peakSpeedBeforeBrakeMph = speedMph;
                }
                wasBrakingHard = true;
            }
            else if (wasBrakingHard)
            {
                wasBrakingHard = false;
                if (peakSpeedBeforeBrakeMph >= 12f && Time.time - lastAirBrakeTime >= 1.6f)
                {
                    PlayHeavyAirBrake(Mathf.Clamp01((peakSpeedBeforeBrakeMph - 10f) / 35f));
                }
                peakSpeedBeforeBrakeMph = 0f;
            }

            // Also hiss right as a heavy vehicle finishes braking to a near-stop
            if (wasBrakingHard && peakSpeedBeforeBrakeMph >= 15f && speedMph < 2.2f && Time.time - lastAirBrakeTime >= 1.8f)
            {
                PlayHeavyAirBrake(Mathf.Clamp01((peakSpeedBeforeBrakeMph - 12f) / 35f));
                peakSpeedBeforeBrakeMph = 0f;
            }
        }

        private void PlayHeavyAirBrake(float intensity01)
        {
            if (heavyAirBrakeSource == null) return;
            AudioClip clip = isSemiTruck ? semiAirBrakeClip : (isDoubleDeckerBus ? ddAirBrakeClip : busAirBrakeClip);
            if (clip == null) return;

            lastAirBrakeTime = Time.time;
            heavyAirBrakeSource.pitch = Random.Range(0.94f, 1.06f);
            heavyAirBrakeSource.PlayOneShot(clip, Mathf.Lerp(0.32f, 0.65f, intensity01));
        }

        private AudioClip SelectSkidClipForSurface(RoadSurfaceKind surface)
        {
            switch (surface)
            {
                case RoadSurfaceKind.WetAsphalt:
                case RoadSurfaceKind.ShallowWater:
                    return wetSkidClip != null ? wetSkidClip : drySkidClip;
                case RoadSurfaceKind.Grass:
                case RoadSurfaceKind.DirtOrSand:
                    return grassSkidClip != null ? grassSkidClip : drySkidClip;
                case RoadSurfaceKind.Cobble:
                    return cobbleSkidClip != null ? cobbleSkidClip : drySkidClip;
                case RoadSurfaceKind.Snow:
                    return snowSkidClip != null ? snowSkidClip : drySkidClip;
                default:
                    return drySkidClip;
            }
        }

        private AudioClip SelectRollingClipForSurface(RoadSurfaceKind surface)
        {
            switch (surface)
            {
                case RoadSurfaceKind.Grass:
                case RoadSurfaceKind.DirtOrSand:
                    return grassRollClip;
                case RoadSurfaceKind.Cobble:
                    return cobbleRollClip;
                case RoadSurfaceKind.Snow:
                    return snowRollClip;
                default:
                    return null;
            }
        }

        private RoadSurfaceKind DetectCurrentRoadSurface()
        {
            bool isWetWeather = MM2EnvironmentManager.CurrentWeatherIndex == 3 ||
                                MM2EnvironmentManager.WeatherFriction < 0.88f;

            Vector3 origin = transform.position + transform.up * 0.65f;
            if (Physics.Raycast(origin, -transform.up, out RaycastHit hit, 2.2f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            {
                string matName = ResolveHitMaterialName(hit);
                if (!string.IsNullOrEmpty(matName))
                {
                    string lower = matName.ToLowerInvariant();
                    if (lower.Contains("s_pond") || lower.Contains("s_water") || lower.Contains("t_water") ||
                        lower.Contains("lagoon") || lower.Contains("fountain") || lower.Contains("puddle"))
                    {
                        return RoadSurfaceKind.ShallowWater;
                    }
                    if (lower.Contains("snow") || lower.Contains("ice"))
                    {
                        return RoadSurfaceKind.Snow;
                    }
                    if (lower.Contains("dirt") || lower.Contains("mud") || lower.Contains("sand") ||
                        lower.Contains("soil") || lower.Contains("gravel") || lower.Contains("beach") ||
                        lower.Contains("ruble") || lower.Contains("rubble"))
                    {
                        return RoadSurfaceKind.DirtOrSand;
                    }
                    if (lower.Contains("grass") || lower.Contains("turf") || lower.Contains("lawn") ||
                        lower.Contains("park_g"))
                    {
                        return RoadSurfaceKind.Grass;
                    }
                    if (lower.Contains("cobble") || lower.Contains("flagstone") || lower.Contains("brick") ||
                        lower.Contains("pave"))
                    {
                        return RoadSurfaceKind.Cobble;
                    }
                }
            }

            return isWetWeather ? RoadSurfaceKind.WetAsphalt : RoadSurfaceKind.Asphalt;
        }

        public static string ResolveHitMaterialName(RaycastHit hit)
        {
            Collider col = hit.collider;
            if (col == null) return null;

            MeshRenderer mr = col.GetComponent<MeshRenderer>();
            if (mr == null) return col.name;

            Material[] mats = mr.sharedMaterials;
            if (mats == null || mats.Length == 0) return col.name;
            if (mats.Length == 1) return mats[0] != null ? mats[0].name : col.name;

            MeshCollider mc = col as MeshCollider;
            if (mc != null && mc.sharedMesh != null && hit.triangleIndex >= 0)
            {
                Mesh mesh = mc.sharedMesh;
                int subCount = mesh.subMeshCount;
                int triIndex = hit.triangleIndex;
                for (int s = 0; s < subCount && s < mats.Length; s++)
                {
                    var desc = mesh.GetSubMesh(s);
                    int firstTri = desc.indexStart / 3;
                    int triCount = desc.indexCount / 3;
                    if (triIndex >= firstTri && triIndex < firstTri + triCount)
                    {
                        return mats[s] != null ? mats[s].name : col.name;
                    }
                }
            }

            return mats[0] != null ? mats[0].name : col.name;
        }

        private void UpdateHornAndSirenInput()
        {
            if (Time.timeScale < 0.01f) return;
            var raceMgr = MM2.UI.MM2RaceManager.Instance;
            if (raceMgr != null && raceMgr.IsRaceFinished) return;

            bool hornPressed = false;
            bool hornJustPressed = false;
#if ENABLE_INPUT_SYSTEM
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.hKey.isPressed || kb.enterKey.isPressed || kb.numpadEnterKey.isPressed) hornPressed = true;
                if (kb.hKey.wasPressedThisFrame || kb.enterKey.wasPressedThisFrame || kb.numpadEnterKey.wasPressedThisFrame) hornJustPressed = true;
            }
            var gp = Gamepad.current;
            if (gp != null)
            {
                if (gp.buttonWest.isPressed) hornPressed = true;
                if (gp.buttonWest.wasPressedThisFrame) hornJustPressed = true;
            }
#else
            if (Input.GetKey(KeyCode.H) || Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter)) hornPressed = true;
            if (Input.GetKeyDown(KeyCode.H) || Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) hornJustPressed = true;
#endif
            if (controller.HasSirens)
            {
                if (hornJustPressed && !ArcadeVehicleController.IsInputLocked)
                {
                    controller.SetSirens(!controller.sirensOn);
                    if (hornSource != null)
                    {
                        if (controller.sirensOn)
                        {
                            if (sirenClip == null)
                            {
                                sirenClip = MM2RuntimeDecoders.LoadAudioClip("police1whailerloop.11k");
                                if (sirenClip == null)
                                    sirenClip = MM2RuntimeDecoders.LoadAudioClip("police2sirenloop.11k");
                            }
                            hornSource.clip = sirenClip != null ? sirenClip : hornClip;
                            hornSource.loop = true;
                            if (hornSource.clip != null && !hornSource.isPlaying)
                            {
                                hornSource.Play();
                            }
                        }
                        else
                        {
                            hornSource.loop = false;
                            if (hornSource.isPlaying) hornSource.Stop();
                        }
                    }
                }
            }
            else if (hornPressed && hornSource != null && !hornSource.isPlaying)
            {
                hornSource.loop = false;
                hornSource.Play();
            }
        }
    }
}
