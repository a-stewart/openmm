using System;
using System.Collections.Generic;
using System.Globalization;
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

        private struct EngineSampleBand
        {
            public AudioClip Clip;
            public AudioSource Source;
            public float MinVolume;
            public float MaxVolume;
            public float FadeInStartRpm;
            public float FadeInEndRpm;
            public float FadeOutStartRpm;
            public float FadeOutEndRpm;
            public float MinPitch;
            public float MaxPitch;
            public float PitchStartRpm;
            public float PitchEndRpm;
        }

        private ArcadeVehicleController controller;
        private AudioSource idleSource;
        private AudioSource driveSource;
        private AudioSource hornSource;
        private AudioSource skidSource;
        private AudioSource surfaceRollSource;
        private AudioSource suspensionSource;
        private AudioSource heavyReverseSource;
        private AudioSource heavyAirBrakeSource;
        private AudioSource gearShiftSource;
        private AudioSource reverseWhineSource;
        private AudioReverbFilter tunnelReverbFilter;

        private readonly List<EngineSampleBand> multiSampleBands = new List<EngineSampleBand>(6);
        private bool usingMultiSampleEngine;
        private AudioClip gearShiftClip;
        private float gearShiftVolume = 0.55f;
        private AudioClip reverseWhineClip;
        private float reverseWhineVolume = 0.45f;
        private int lastObservedSimGear = -1;
        private float lastGearShiftSoundTime = -10f;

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
            gearShiftSource = CreateAudioSource(loop: false, spatialBlend: 0.35f);
            reverseWhineSource = CreateAudioSource(loop: true, spatialBlend: 0.40f);
            reverseWhineSource.volume = 0f;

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
            lastObservedSimGear = -1;
            if (heavyReverseSource != null && heavyReverseSource.isPlaying)
            {
                heavyReverseSource.Stop();
            }
            if (reverseWhineSource != null && reverseWhineSource.isPlaying)
            {
                reverseWhineSource.Stop();
            }

            TryLoadMultiSampleEngineProfile(activeVehicleBasename);
        }

        private void ClearMultiSampleBands()
        {
            for (int i = 0; i < multiSampleBands.Count; i++)
            {
                if (multiSampleBands[i].Source != null)
                {
                    multiSampleBands[i].Source.Stop();
                    multiSampleBands[i].Source.volume = 0f;
                }
            }
            multiSampleBands.Clear();
            usingMultiSampleEngine = false;
        }

        private void TryLoadMultiSampleEngineProfile(string vehicleBasename)
        {
            ClearMultiSampleBands();
            gearShiftClip = null;
            reverseWhineClip = null;

            if (string.IsNullOrEmpty(vehicleBasename)) return;

            string mappedBase = vehicleBasename switch
            {
                "vpdblbus" => "vpddbus",
                "vphumvee" => "vp4x4",
                "vpfire" => "vpsemi",
                _ => vehicleBasename
            };

            string csvText = MM2ArchiveSystem.ReadFileText($"aud/cardata/player/{mappedBase}.csv");
            if (string.IsNullOrEmpty(csvText) && !string.Equals(mappedBase, vehicleBasename, StringComparison.Ordinal))
            {
                csvText = MM2ArchiveSystem.ReadFileText($"aud/cardata/player/{vehicleBasename}.csv");
            }
            if (string.IsNullOrEmpty(csvText))
            {
                // Keep subtle fallback shift & reverse whine clips even for MM1/mod vehicles without an MM2 engine CSV
                gearShiftClip = isHeavyVehicle
                    ? LoadFirstAvailableClip("truckgearshift.22k", "truckgearshift", "camerogearchange.22k")
                    : LoadFirstAvailableClip("camerogearchange.22k", "camerogearchange");
                gearShiftVolume = isHeavyVehicle ? 0.42f : 0.24f;
                reverseWhineClip = LoadFirstAvailableClip("reverse.22k", "reverse");
                reverseWhineVolume = 0.28f;
                return;
            }

            string[] lines = csvText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            int headerIdx = -1;

            // Parse Row 1 header (horn & clutch/gearshift/reverse clip)
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith("Engine wave name", StringComparison.OrdinalIgnoreCase))
                {
                    headerIdx = i;
                    break;
                }
                if (line.StartsWith("Horn wave name", StringComparison.OrdinalIgnoreCase)) continue;

                string[] cols = line.Split(',');
                if (cols.Length >= 6)
                {
                    string clutchName = cols[4].Trim();
                    float clutchVol = ParseCsvFloat(cols[5], 0.85f);
                    if (!string.IsNullOrEmpty(clutchName))
                    {
                        AudioClip cClip = LoadFirstAvailableClip($"{clutchName}.22k", clutchName);
                        if (cClip != null)
                        {
                            string clLow = clutchName.ToLowerInvariant();
                            if (clLow.Contains("shift") || clLow.Contains("gear"))
                            {
                                gearShiftClip = cClip;
                                gearShiftVolume = Mathf.Clamp(clutchVol * 0.55f, 0.20f, 0.65f);
                            }
                            else if (clLow.Contains("reverse"))
                            {
                                reverseWhineClip = cClip;
                                reverseWhineVolume = Mathf.Clamp(clutchVol * 0.36f, 0.18f, 0.45f);
                            }
                        }
                    }
                }
            }

            if (gearShiftClip == null)
            {
                gearShiftClip = isHeavyVehicle
                    ? LoadFirstAvailableClip("truckgearshift.22k", "truckgearshift", "camerogearchange.22k")
                    : LoadFirstAvailableClip("camerogearchange.22k", "camerogearchange");
                gearShiftVolume = isHeavyVehicle ? 0.42f : 0.24f;
            }
            if (reverseWhineClip == null)
            {
                reverseWhineClip = LoadFirstAvailableClip("reverse.22k", "reverse");
                reverseWhineVolume = 0.28f;
            }

            if (headerIdx < 0) return;

            var parsedBands = new List<EngineSampleBand>(6);
            for (int i = headerIdx + 1; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0) continue;
                string[] cols = line.Split(',');
                if (cols.Length < 11) continue;

                string waveName = cols[0].Trim();
                if (string.IsNullOrEmpty(waveName)) continue;

                AudioClip clip = LoadFirstAvailableClip($"{waveName}.22k", $"{waveName}.11k", waveName);
                if (clip == null) continue;

                var band = new EngineSampleBand
                {
                    Clip = clip,
                    MinVolume = Mathf.Clamp01(ParseCsvFloat(cols[1], 0.5f)),
                    MaxVolume = Mathf.Clamp01(ParseCsvFloat(cols[2], 0.9f)),
                    FadeInStartRpm = ParseCsvFloat(cols[3], 1f),
                    FadeInEndRpm = ParseCsvFloat(cols[4], 1000f),
                    FadeOutStartRpm = ParseCsvFloat(cols[5], 4000f),
                    FadeOutEndRpm = ParseCsvFloat(cols[6], 8000f),
                    MinPitch = Mathf.Clamp(ParseCsvFloat(cols[7], 0.7f), 0.35f, 3.0f),
                    MaxPitch = Mathf.Clamp(ParseCsvFloat(cols[8], 2.0f), 0.5f, 3.5f),
                    PitchStartRpm = ParseCsvFloat(cols[9], 1f),
                    PitchEndRpm = ParseCsvFloat(cols[10], 8000f)
                };
                parsedBands.Add(band);
            }

            if (parsedBands.Count < 2) return;

            for (int i = 0; i < parsedBands.Count; i++)
            {
                EngineSampleBand band = parsedBands[i];
                AudioSource src = CreateAudioSource(loop: true, spatialBlend: 0.5f);
                src.clip = band.Clip;
                src.volume = 0f;
                src.pitch = 1f;
                if (gameObject.activeInHierarchy) src.Play();
                band.Source = src;
                multiSampleBands.Add(band);
            }

            usingMultiSampleEngine = multiSampleBands.Count >= 2;
            if (usingMultiSampleEngine)
            {
                if (idleSource != null) idleSource.volume = 0f;
                if (driveSource != null) driveSource.volume = 0f;
            }
        }

        private static float ParseCsvFloat(string s, float fallback)
        {
            if (string.IsNullOrWhiteSpace(s)) return fallback;
            return float.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float v) &&
                   !float.IsNaN(v) && !float.IsInfinity(v)
                ? v
                : fallback;
        }

        public void SwitchAudioClips(AudioClip newIdle, AudioClip newDrive, AudioClip newHorn)
        {
            if (newIdle != null)
            {
                engineIdleClip = newIdle;
                if (idleSource != null)
                {
                    idleSource.clip = newIdle;
                    if (!usingMultiSampleEngine && gameObject.activeInHierarchy) idleSource.Play();
                }
            }

            if (newDrive != null)
            {
                engineDriveClip = newDrive;
                if (driveSource != null)
                {
                    driveSource.clip = newDrive;
                    if (!usingMultiSampleEngine && gameObject.activeInHierarchy) driveSource.Play();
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

            // Add subtle engine sputter/flutter when smoking & heavily damaged
            float damagePitchOffset = 0f;
            if (dmg != null && dmg.Damage01 > 0.60f)
            {
                float sputterStrength = Mathf.InverseLerp(0.60f, 1.0f, dmg.Damage01) * 0.14f;
                float flutter = Mathf.Sin(Time.time * 34f) * 0.6f + Mathf.Sin(Time.time * 53f) * 0.4f;
                damagePitchOffset = flutter * sputterStrength;
            }

            if (usingMultiSampleEngine && multiSampleBands.Count >= 2)
            {
                UpdateMultiSampleEngine(speedRatio, throttle, damagePitchOffset);
            }
            else
            {
                // Dynamically blend pitch between idle and high rev (MM1 & mod vehicle fallback)
                float targetPitch = Mathf.Max(0.45f, Mathf.Lerp(minPitch, maxPitch, (speedRatio * 0.7f) + (throttle * 0.3f)) + damagePitchOffset);

                if (idleSource != null)
                {
                    if (!idleSource.isPlaying && idleSource.clip != null) idleSource.Play();
                    idleSource.pitch = Mathf.Lerp(idleSource.pitch, targetPitch, Time.deltaTime * 6f);
                    idleSource.volume = Mathf.Lerp(0.8f, 0.2f, speedRatio);
                }

                if (driveSource != null)
                {
                    if (!driveSource.isPlaying && driveSource.clip != null) driveSource.Play();
                    driveSource.pitch = Mathf.Lerp(driveSource.pitch, targetPitch, Time.deltaTime * 6f);
                    driveSource.volume = Mathf.Lerp(0.2f, 1.0f, (speedRatio * 0.6f) + (throttle * 0.4f));
                }
            }

            UpdateGearShiftAndReverseWhine(speedMph);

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
            UpdateTunnelReverb();
        }

        private void UpdateTunnelReverb()
        {
            float factor = MM2EnvironmentManager.SubterraneanFactor01;
            if (factor < 0.02f)
            {
                if (tunnelReverbFilter != null && tunnelReverbFilter.enabled)
                {
                    tunnelReverbFilter.enabled = false;
                }
                return;
            }

            if (tunnelReverbFilter == null)
            {
                tunnelReverbFilter = GetComponent<AudioReverbFilter>();
                if (tunnelReverbFilter == null)
                {
                    tunnelReverbFilter = gameObject.AddComponent<AudioReverbFilter>();
                }
                tunnelReverbFilter.reverbPreset = AudioReverbPreset.User;
                tunnelReverbFilter.dryLevel = 0f;
                tunnelReverbFilter.roomHF = -420f;
                tunnelReverbFilter.roomLF = -120f;
                tunnelReverbFilter.decayTime = 1.65f;
                tunnelReverbFilter.decayHFRatio = 0.68f;
                tunnelReverbFilter.reflectionsDelay = 0.018f;
                tunnelReverbFilter.reverbDelay = 0.032f;
                tunnelReverbFilter.hfReference = 5000f;
                tunnelReverbFilter.lfReference = 250f;
                tunnelReverbFilter.diffusion = 85f;
                tunnelReverbFilter.density = 90f;
            }

            if (!tunnelReverbFilter.enabled)
            {
                tunnelReverbFilter.enabled = true;
            }

            tunnelReverbFilter.room = Mathf.Lerp(-3200f, -650f, factor);
            tunnelReverbFilter.reflectionsLevel = Mathf.Lerp(-2600f, -450f, factor);
            tunnelReverbFilter.reverbLevel = Mathf.Lerp(-2400f, -350f, factor);
        }

        private void UpdateMultiSampleEngine(float speedRatio, float throttle, float damagePitchOffset)
        {
            if (idleSource != null && idleSource.volume > 0f) idleSource.volume = 0f;
            if (driveSource != null && driveSource.volume > 0f) driveSource.volume = 0f;

            float simRpm = controller.CurrentEngineRPM;
            if (simRpm < 300f)
            {
                simRpm = Mathf.Lerp(850f, 6500f, speedRatio * 0.75f + throttle * 0.25f);
            }

            // Normalize sum of band weights so multi-band overlap stays balanced without clipping
            float totalWeight = 0f;
            for (int i = 0; i < multiSampleBands.Count; i++)
            {
                EngineSampleBand b = multiSampleBands[i];
                float fadeIn = (b.FadeInEndRpm > b.FadeInStartRpm)
                    ? Mathf.Clamp01((simRpm - b.FadeInStartRpm) / (b.FadeInEndRpm - b.FadeInStartRpm))
                    : (simRpm >= b.FadeInStartRpm ? 1f : 0f);
                float fadeOut = (b.FadeOutEndRpm > b.FadeOutStartRpm)
                    ? 1f - Mathf.Clamp01((simRpm - b.FadeOutStartRpm) / (b.FadeOutEndRpm - b.FadeOutStartRpm))
                    : (simRpm <= b.FadeOutEndRpm ? 1f : 0f);
                totalWeight += Mathf.Clamp01(fadeIn * fadeOut);
            }

            float normScale = totalWeight > 1.25f ? (1.15f / totalWeight) : 0.92f;
            float loadScale = Mathf.Lerp(0.72f, 1.0f, throttle * 0.65f + speedRatio * 0.35f);

            for (int i = 0; i < multiSampleBands.Count; i++)
            {
                EngineSampleBand b = multiSampleBands[i];
                if (b.Source == null) continue;
                if (!b.Source.isPlaying && b.Clip != null) b.Source.Play();

                float fadeIn = (b.FadeInEndRpm > b.FadeInStartRpm)
                    ? Mathf.Clamp01((simRpm - b.FadeInStartRpm) / (b.FadeInEndRpm - b.FadeInStartRpm))
                    : (simRpm >= b.FadeInStartRpm ? 1f : 0f);
                float fadeOut = (b.FadeOutEndRpm > b.FadeOutStartRpm)
                    ? 1f - Mathf.Clamp01((simRpm - b.FadeOutStartRpm) / (b.FadeOutEndRpm - b.FadeOutStartRpm))
                    : (simRpm <= b.FadeOutEndRpm ? 1f : 0f);
                float bandFade = Mathf.Clamp01(fadeIn * fadeOut);

                float pitchT = (b.PitchEndRpm > b.PitchStartRpm)
                    ? Mathf.Clamp01((simRpm - b.PitchStartRpm) / (b.PitchEndRpm - b.PitchStartRpm))
                    : 0f;
                float targetPitch = Mathf.Clamp(Mathf.Lerp(b.MinPitch, b.MaxPitch, pitchT) + damagePitchOffset, 0.42f, 2.75f);
                float targetVol = bandFade * Mathf.Lerp(b.MinVolume, b.MaxVolume, loadScale) * normScale;

                b.Source.pitch = Mathf.Lerp(b.Source.pitch, targetPitch, Time.deltaTime * 10f);
                b.Source.volume = Mathf.Lerp(b.Source.volume, targetVol, Time.deltaTime * 10f);
            }
        }

        private void UpdateGearShiftAndReverseWhine(float speedMph)
        {
            int curGear = controller.CurrentSimGear;
            if (lastObservedSimGear >= 2 && curGear >= 2 && curGear != lastObservedSimGear)
            {
                if (gearShiftSource != null && gearShiftClip != null && speedMph > 6f && Time.time - lastGearShiftSoundTime >= 0.28f)
                {
                    lastGearShiftSoundTime = Time.time;
                    bool upshift = curGear > lastObservedSimGear;
                    gearShiftSource.pitch = upshift ? UnityEngine.Random.Range(0.96f, 1.06f) : UnityEngine.Random.Range(0.84f, 0.94f);
                    gearShiftSource.PlayOneShot(gearShiftClip, gearShiftVolume);
                }
            }
            lastObservedSimGear = curGear;

            if (reverseWhineSource != null && reverseWhineClip != null)
            {
                bool reversingFast = controller.IsReversing && speedMph > 2.0f && !isHeavyVehicle;
                if (reversingFast)
                {
                    if (reverseWhineSource.clip != reverseWhineClip) reverseWhineSource.clip = reverseWhineClip;
                    float revT = Mathf.Clamp01((speedMph - 2f) / 32f);
                    reverseWhineSource.pitch = Mathf.Lerp(0.75f, 1.65f, revT);
                    reverseWhineSource.volume = Mathf.Lerp(reverseWhineSource.volume, revT * reverseWhineVolume, Time.deltaTime * 8f);
                    if (!reverseWhineSource.isPlaying) reverseWhineSource.Play();
                }
                else
                {
                    reverseWhineSource.volume = Mathf.MoveTowards(reverseWhineSource.volume, 0f, Time.deltaTime * 4f);
                    if (reverseWhineSource.volume <= 0.005f && reverseWhineSource.isPlaying)
                    {
                        reverseWhineSource.Stop();
                    }
                }
            }
        }

        private void SilenceAllLoops()
        {
            for (int i = 0; i < multiSampleBands.Count; i++)
            {
                if (multiSampleBands[i].Source != null)
                {
                    multiSampleBands[i].Source.volume = Mathf.MoveTowards(multiSampleBands[i].Source.volume, 0f, Time.deltaTime * 3f);
                }
            }
            if (reverseWhineSource != null)
            {
                reverseWhineSource.volume = Mathf.MoveTowards(reverseWhineSource.volume, 0f, Time.deltaTime * 4f);
            }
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
                suspensionSource.pitch = UnityEngine.Random.Range(0.88f, 1.10f);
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
            heavyAirBrakeSource.pitch = UnityEngine.Random.Range(0.94f, 1.06f);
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
