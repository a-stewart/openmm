using System;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif
using MM2.Archive;

namespace MM2.Vehicle
{
    [RequireComponent(typeof(Rigidbody))]
    public class ArcadeVehicleController : MonoBehaviour
    {
        public static ArcadeVehicleController ActivePlayerCar { get; private set; }

        [Header("Wheel Colliders")]
        public WheelCollider frontLeftCollider;
        public WheelCollider frontRightCollider;
        public WheelCollider rearLeftCollider;
        public WheelCollider rearRightCollider;

        [Header("Wheel Visual Transforms")]
        public Transform frontLeftMesh;
        public Transform frontRightMesh;
        public Transform rearLeftMesh;
        public Transform rearRightMesh;

        [Header("Vehicle Light Meshes")]
        public GameObject headlightsGlowObj;
        public GameObject brakelightsGlowObj;
        public GameObject reverselightsGlowObj;
        public GameObject siren0GlowObj;
        public GameObject siren1GlowObj;
        public bool headlightsOn;
        public bool sirensOn;
        private Light leftHeadlightBeam;
        private Light rightHeadlightBeam;
        private Light rearBrakeGlowLight;
        private Light playerSirenLight;
        private int lastAppliedDynamicLightsMode = -1;

        public bool HasSirens => siren0GlowObj != null || siren1GlowObj != null;

        [Header("Vehicle Simulation Physics")]
        [Tooltip("Vehicle simulation parameters parsed from .vehcarsim, .vehGyro, .vehStuck, and .asNode")]
        public MM2CarSimConfig carSimConfig = new MM2CarSimConfig();

        [Header("Engine & Transmission")]
        [Tooltip("Vehicle physics mass in kg")]
        public float vehicleMassKg = 1400f;
        [Tooltip("Motor torque applied to drive wheels")]
        public float motorTorque = 3600f;
        [Tooltip("Braking torque applied when reversing throttle or holding brakes")]
        public float brakeTorque = 16000f;
        [Tooltip("Direct arcade deceleration (m/s^2) when actively braking")]
        public float brakeDecelAssist = 24f;
        [Tooltip("Passive engine/rolling brake torque when throttle is released")]
        public float coastBrakeTorque = 2200f;
        [Tooltip("Passive speed decay (m/s^2) when letting off the gas so the car stops within a few seconds")]
        public float coastDeceleration = 4.8f;
        [Tooltip("Proportional aerodynamic/rolling drag per m/s when coasting")]
        public float coastLinearDrag = 0.08f;
        [Tooltip("Target physics top speed in Miles Per Hour (.vehcarsim Trans.High)")]
        public float maxSpeedMph = 115f;
        [Tooltip("Max front wheel steering angle in degrees (.vehcarsim SteeringLimit 0.40 rad = 23 deg)")]
        public float maxSteerAngle = 24f;
        [Tooltip("Steering responsiveness retained at top speed (0.28 = retains 28% steer angle at top speed)")]
        public float highSpeedSteerReduction = 0.28f;

        [Header("Arcade Grip, Cornering & Drift")]
        [Tooltip("Forward tire friction stiffness (MM2 StaticFric ~ 2.4 - 2.6)")]
        public float forwardGripStiffness = 2.45f;
        [Tooltip("Front lateral tire friction stiffness for crisp turn-in")]
        public float frontSidewaysGripStiffness = 2.15f;
        [Tooltip("Rear lateral tire friction stiffness (slightly lower than front for natural oversteer at limit)")]
        public float rearSidewaysGripStiffness = 1.95f;
        [Tooltip("Gentle lateral velocity damping (1/s) to supplement WheelCollider tire grip without feeling on rails")]
        public float lateralGripAssist = 3.2f;
        [Tooltip("Unused legacy field kept for scene serialization compatibility")]
        public float velocityTurnAlign = 0.0f;
        [Tooltip("Gentle yaw responsiveness assist during cornering")]
        public float steerYawAssist = 0.45f;
        [Tooltip("Lower stiffness during handbrake for arcade slides (default: 0.35)")]
        [Range(0.1f, 1.0f)]
        public float handbrakeDriftStiffness = 0.35f;
        [Tooltip("Deceleration (m/s^2) when holding handbrake")]
        public float handbrakeDecelAssist = 11f;
        [Tooltip("Extra downforce to keep vehicle planted over crests and jumps")]
        public float downforce = 165f;
        [Tooltip("Anti-roll stabilizer bar force to prevent rollovers on hard turns")]
        public float antiRollForce = 5500f;
        [Tooltip("Center of mass offset (Y should be negative to lower center of gravity)")]
        public Vector3 centerOfMassOffset = new Vector3(0f, -0.45f, 0.05f);

        [Header("Current Telemetry")]
        [SerializeField] private float currentSpeedMph;
        [SerializeField] private float currentThrottle;
        [SerializeField] private float currentSteer;
        [SerializeField] private bool isHandbrakeActive;
        [SerializeField] private float currentEngineRpm;
        [SerializeField] private int currentSimGear = 2;

        [SerializeField] private Rigidbody rb;
        private float rawSteerInput;
        private float rawThrottleInput;
        private bool pendingShiftUp;
        private bool pendingShiftDown;
        private ParticleSystem tireSmokeFL;
        private ParticleSystem tireSmokeFR;
        private ParticleSystem tireSmokeRL;
        private ParticleSystem tireSmokeRR;
        private readonly VehicleWheelContact[] wheelParticleContacts = new VehicleWheelContact[4];
        private VehicleAudio cachedVehicleAudio;
        private MM2SkidmarkSystem skidmarkSystem;

        // Pluggable physics engine strategy
        private IVehiclePhysicsEngine physicsEngine;
        private VehiclePhysicsEngineType activeEngineType = VehiclePhysicsEngineType.Arcade;
        private readonly VehiclePhysicsContext physicsContext = new VehiclePhysicsContext();
        private bool hasExplicitWheelMounts;
        private bool engineInitialized;

        // Fallback telemetry instances when AuthenticMM2 is active and callers inspect SimEngine/SimTransmission
        private readonly MM2Engine fallbackSimEngine = new MM2Engine();
        private readonly MM2Transmission fallbackSimTrans = new MM2Transmission();

        public static bool IsInputLocked =>
            MM2.UI.MM2RaceManager.Instance != null &&
            (MM2.UI.MM2RaceManager.Instance.IsCountdownLockActive ||
             MM2.UI.MM2RaceManager.Instance.IsRaceFinished ||
             MM2.UI.MM2RaceManager.Instance.IsSinkingInWater ||
             MM2.UI.MM2RaceManager.Instance.IsPlayerTotaled ||
             MM2.UI.MM2RaceManager.Instance.IsCruiseRepairZoomingIn);

        public MM2VehicleDamage VehicleDamage { get; set; }
        public VehiclePhysicsEngineType ActivePhysicsEngineType => activeEngineType;
        public IVehiclePhysicsEngine ActivePhysicsEngine => physicsEngine;
        public float CurrentSpeedMph => currentSpeedMph;
        public float CurrentThrottle => currentThrottle;
        public float CurrentSteer => currentSteer;
        public bool IsHandbrakeActive => isHandbrakeActive;
        public float CurrentEngineRPM => currentEngineRpm;
        public int CurrentSimGear => currentSimGear;
        public Rigidbody VehicleRigidbody => rb != null ? rb : (rb = GetComponent<Rigidbody>());
        public float ForwardSpeedMs => VehicleRigidbody != null ? Vector3.Dot(VehicleRigidbody.linearVelocity, transform.forward) : 0f;
        public bool IsReversing
        {
            get
            {
                if (physicsEngine != null)
                {
                    return physicsEngine.Telemetry.IsReversing;
                }
                float fwd = ForwardSpeedMs;
                if (currentThrottle > 0.05f || fwd > 0.25f) return false;
                return fwd < -0.45f || (fwd <= 0.25f && currentThrottle < -0.05f);
            }
        }
        public MM2Engine SimEngine => (physicsEngine is ArcadePhysicsEngine arcade) ? arcade.SimEngine : fallbackSimEngine;
        public MM2Transmission SimTransmission => (physicsEngine is ArcadePhysicsEngine arcade) ? arcade.SimTransmission : fallbackSimTrans;

        private void OnEnable()
        {
            ActivePlayerCar = this;
        }

        private void OnDisable()
        {
            if (ActivePlayerCar == this) ActivePlayerCar = null;
        }

        private void OnDestroy()
        {
            if (ActivePlayerCar == this) ActivePlayerCar = null;
        }

        private void Awake()
        {
            ActivePlayerCar = this;
            rb = GetComponent<Rigidbody>();
            rb.interpolation = RigidbodyInterpolation.Interpolate;
            rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

            MM2.UI.MM2GameSession.EnsureSettingsLoaded();
            activeEngineType = GetConfiguredEngineType();

            EnforceMinimumBaseTune();
            ApplyPhysicsAndWheelTune();
            EnsureSkidmarkSystem();
        }

        private void EnsureSkidmarkSystem()
        {
            if (skidmarkSystem == null)
            {
                skidmarkSystem = GetComponent<MM2SkidmarkSystem>();
                if (skidmarkSystem == null)
                {
                    skidmarkSystem = gameObject.AddComponent<MM2SkidmarkSystem>();
                }
            }
        }

        private static VehiclePhysicsEngineType GetConfiguredEngineType()
        {
            return MM2.UI.MM2GameSession.PhysicsEngine == (int)VehiclePhysicsEngineType.AuthenticMM2
                ? VehiclePhysicsEngineType.AuthenticMM2
                : VehiclePhysicsEngineType.Arcade;
        }

        /// <summary>
        /// Switches the active vehicle physics engine backend at runtime.
        /// </summary>
        public void SetPhysicsEngine(VehiclePhysicsEngineType engineType)
        {
            if (physicsEngine != null && activeEngineType == engineType && engineInitialized)
            {
                return;
            }

            if (physicsEngine != null)
            {
                physicsEngine.Shutdown();
                physicsEngine = null;
            }

            activeEngineType = engineType;
            engineInitialized = false;
            ApplyPhysicsAndWheelTune();
        }

        /// <summary>
        /// Supplies authentic un-offset wheel pivot mounts (from `.mtx` / `.bms`) for the active vehicle.
        /// </summary>
        public void SetWheelMounts(VehicleWheelMount fl, VehicleWheelMount fr, VehicleWheelMount rl, VehicleWheelMount rr)
        {
            physicsContext.WheelMounts[0] = fl;
            physicsContext.WheelMounts[1] = fr;
            physicsContext.WheelMounts[2] = rl;
            physicsContext.WheelMounts[3] = rr;
            hasExplicitWheelMounts = true;
        }

        /// <summary>
        /// Clears transient physics engine state (tire deflection, shaft velocity, stuck timer, steering filter).
        /// </summary>
        public void ResetPhysicsState()
        {
            pendingShiftUp = false;
            pendingShiftDown = false;
            if (physicsEngine != null)
            {
                physicsEngine.ResetState();
            }
            if (skidmarkSystem != null)
            {
                skidmarkSystem.BreakAllRibbons();
            }
        }

        /// <summary>
        /// Applies the `.vehcarsim`, `.vehGyro`, `.vehStuck`, and `.asNode` configuration to this vehicle.
        /// </summary>
        public void ApplyMM2CarSimConfig(MM2CarSimConfig cfg)
        {
            if (cfg == null) return;
            carSimConfig = cfg;
            engineInitialized = false;
        }

        /// <summary>
        /// Ensures older serialized scene/prefab values are upgraded to the high-grip, strong-brake MM2 base tune.
        /// </summary>
        public void EnforceMinimumBaseTune()
        {
            if (vehicleMassKg <= 100f || vehicleMassKg > 3800f) vehicleMassKg = 1300f;
            if (carSimConfig != null && carSimConfig.TransHigh > 30f)
            {
                float redlineRatio = Mathf.Clamp(carSimConfig.EngineMaxRPM / Mathf.Max(1000f, carSimConfig.EngineOptRPM), 1.05f, 1.25f);
                maxSpeedMph = carSimConfig.TransHigh * redlineRatio;
            }
            else if (maxSpeedMph > 145f || maxSpeedMph < 60f)
            {
                maxSpeedMph = 135f;
            }
            if (motorTorque < 3200f) motorTorque = 3600f;
            if (brakeTorque < 12000f) brakeTorque = 16000f;
            if (brakeDecelAssist < 15f) brakeDecelAssist = 24f;
            if (coastBrakeTorque < 1000f) coastBrakeTorque = 2200f;
            if (coastDeceleration < 3.0f) coastDeceleration = 4.8f;
            if (coastLinearDrag < 0.04f) coastLinearDrag = 0.08f;
            if (maxSteerAngle > 30f || maxSteerAngle < 18f) maxSteerAngle = 24f;
            if (highSpeedSteerReduction > 0.45f || highSpeedSteerReduction < 0.20f) highSpeedSteerReduction = 0.34f;
            if (forwardGripStiffness < 2.0f || forwardGripStiffness > 2.8f) forwardGripStiffness = 2.45f;
            if (frontSidewaysGripStiffness < 1.8f || frontSidewaysGripStiffness > 2.5f) frontSidewaysGripStiffness = 2.15f;
            if (rearSidewaysGripStiffness < 1.6f || rearSidewaysGripStiffness > 2.3f) rearSidewaysGripStiffness = 1.95f;
            if (lateralGripAssist < 1.5f || lateralGripAssist > 5.0f) lateralGripAssist = 3.2f;
            velocityTurnAlign = 0.0f;
            if (steerYawAssist > 0.8f || steerYawAssist < 0.2f) steerYawAssist = 0.45f;
            if (handbrakeDecelAssist < 6.0f) handbrakeDecelAssist = 11f;
            if (downforce < 140f) downforce = 165f;
            if (antiRollForce < 5000f) antiRollForce = 5500f;
        }

        /// <summary>
        /// Initializes the active <see cref="IVehiclePhysicsEngine"/> and applies Rigidbody &amp; wheel parameters.
        /// </summary>
        public void ApplyPhysicsAndWheelTune()
        {
            if (rb == null) rb = GetComponent<Rigidbody>();
            if (carSimConfig == null) carSimConfig = new MM2CarSimConfig();
            carSimConfig.EnsureValidDefaults();

            carSimConfig.Mass = vehicleMassKg;
            if (carSimConfig.TransHigh > 30f)
            {
                float redlineRatio = Mathf.Clamp(carSimConfig.EngineMaxRPM / Mathf.Max(1000f, carSimConfig.EngineOptRPM), 1.05f, 1.25f);
                maxSpeedMph = carSimConfig.TransHigh * redlineRatio;
            }

            VehiclePhysicsEngineType desiredType = GetConfiguredEngineType();
            if (physicsEngine != null && physicsEngine.EngineType != desiredType)
            {
                physicsEngine.Shutdown();
                physicsEngine = null;
            }

            activeEngineType = desiredType;
            if (physicsEngine == null)
            {
                physicsEngine = CreatePhysicsEngine(activeEngineType);
            }

            PopulatePhysicsContext();
            physicsEngine.Initialize(physicsContext);

            // Keep fallback telemetry metadata valid when AuthenticMM2 is active
            fallbackSimEngine.ApplyConfig(carSimConfig);
            float driveRad = Mathf.Max(0.25f, physicsContext.WheelMounts[carSimConfig.DrivetrainType == 1 ? 0 : 2].Radius);
            fallbackSimTrans.ApplyConfig(carSimConfig, driveRad, fallbackSimEngine);

            engineInitialized = true;
        }

        private static IVehiclePhysicsEngine CreatePhysicsEngine(VehiclePhysicsEngineType type)
        {
            switch (type)
            {
                case VehiclePhysicsEngineType.AuthenticMM2:
                    return new AuthenticMM2PhysicsEngine();
                case VehiclePhysicsEngineType.Arcade:
                default:
                    return new ArcadePhysicsEngine();
            }
        }

        private void PopulatePhysicsContext()
        {
            physicsContext.Transform = transform;
            physicsContext.Rigidbody = rb;
            physicsContext.Config = carSimConfig;

            physicsContext.WheelColliders[0] = frontLeftCollider;
            physicsContext.WheelColliders[1] = frontRightCollider;
            physicsContext.WheelColliders[2] = rearLeftCollider;
            physicsContext.WheelColliders[3] = rearRightCollider;

            if (!hasExplicitWheelMounts)
            {
                Vector3 suspOffset = new Vector3(0f, 0.04f, 0f);
                physicsContext.WheelMounts[0] = new VehicleWheelMount(
                    frontLeftCollider != null ? frontLeftCollider.transform.localPosition - suspOffset : new Vector3(-0.74f, 0.34f, 1.40f),
                    frontLeftCollider != null ? frontLeftCollider.radius : 0.35f,
                    carSimConfig.WheelWidthFront);
                physicsContext.WheelMounts[1] = new VehicleWheelMount(
                    frontRightCollider != null ? frontRightCollider.transform.localPosition - suspOffset : new Vector3(0.74f, 0.34f, 1.40f),
                    frontRightCollider != null ? frontRightCollider.radius : 0.35f,
                    carSimConfig.WheelWidthFront);
                physicsContext.WheelMounts[2] = new VehicleWheelMount(
                    rearLeftCollider != null ? rearLeftCollider.transform.localPosition - suspOffset : new Vector3(-0.74f, 0.34f, -1.40f),
                    rearLeftCollider != null ? rearLeftCollider.radius : 0.35f,
                    carSimConfig.WheelWidthBack);
                physicsContext.WheelMounts[3] = new VehicleWheelMount(
                    rearRightCollider != null ? rearRightCollider.transform.localPosition - suspOffset : new Vector3(0.74f, 0.34f, -1.40f),
                    rearRightCollider != null ? rearRightCollider.radius : 0.35f,
                    carSimConfig.WheelWidthBack);
            }

            physicsContext.VehicleMassKg = vehicleMassKg;
            physicsContext.MotorTorque = motorTorque;
            physicsContext.BrakeTorque = brakeTorque;
            physicsContext.BrakeDecelAssist = brakeDecelAssist;
            physicsContext.CoastBrakeTorque = coastBrakeTorque;
            physicsContext.CoastDeceleration = coastDeceleration;
            physicsContext.CoastLinearDrag = coastLinearDrag;
            physicsContext.MaxSpeedMph = maxSpeedMph;
            physicsContext.MaxSteerAngle = maxSteerAngle;
            physicsContext.HighSpeedSteerReduction = highSpeedSteerReduction;
            physicsContext.ForwardGripStiffness = forwardGripStiffness;
            physicsContext.FrontSidewaysGripStiffness = frontSidewaysGripStiffness;
            physicsContext.RearSidewaysGripStiffness = rearSidewaysGripStiffness;
            physicsContext.LateralGripAssist = lateralGripAssist;
            physicsContext.SteerYawAssist = steerYawAssist;
            physicsContext.HandbrakeDriftStiffness = handbrakeDriftStiffness;
            physicsContext.HandbrakeDecelAssist = handbrakeDecelAssist;
            physicsContext.Downforce = downforce;
            physicsContext.AntiRollForce = antiRollForce;
            physicsContext.ArcadeCenterOfMassOffset = centerOfMassOffset;
        }

        public float GetEffectiveWeatherFriction()
        {
            float handling = carSimConfig != null ? carSimConfig.CarFrictionHandling : 1.0f;
            return MM2EnvironmentManager.GetEffectiveTireFrictionMultiplier(handling);
        }

        public void RefreshWeatherTireGrip()
        {
            if (physicsEngine != null)
            {
                physicsEngine.RefreshWeatherGrip(GetEffectiveWeatherFriction());
            }
        }

        private void Update()
        {
            long _pt = MM2.UI.MM2PerfProfiler.Begin();
            ReadInput();
            UpdateWheelMeshes();
            UpdateTireSmoke();
            MM2.UI.MM2PerfProfiler.End("Vehicle.Update", _pt);
        }

        private void FixedUpdate()
        {
            long _pt = MM2.UI.MM2PerfProfiler.Begin();
            VehiclePhysicsEngineType desiredType = GetConfiguredEngineType();
            if (!engineInitialized || rb == null || physicsEngine == null || physicsEngine.EngineType != desiredType)
            {
                ApplyPhysicsAndWheelTune();
            }

            var rm = MM2.UI.MM2RaceManager.Instance;
            bool isCountdownHold = rm != null && rm.IsCountdownLockActive;
            bool isWaterSinking = rm != null && rm.IsSinkingInWater;
            bool isTotaled = VehicleDamage != null && VehicleDamage.IsTotaled;
            bool isManual = string.Equals(MM2.UI.MM2GameSession.Transmission, "Manual", StringComparison.OrdinalIgnoreCase);

            var stepInput = new VehiclePhysicsInput
            {
                RawSteer = rawSteerInput,
                IsAnalogWheel = MM2.UI.MM2Input.IsWheelMode && MM2.UI.MM2Input.HasConnectedWheel,
                Throttle = currentThrottle,
                RawThrottle = rawThrottleInput,
                Handbrake = isHandbrakeActive,
                IsInputLocked = IsInputLocked,
                IsCountdownHold = isCountdownHold,
                IsTotaled = isTotaled,
                IsWaterSinking = isWaterSinking,
                ManualTransmission = isManual,
                ManualShiftUp = pendingShiftUp,
                ManualShiftDown = pendingShiftDown,
                Damage01 = VehicleDamage != null ? VehicleDamage.Damage01 : 0f,
                WeatherFriction = GetEffectiveWeatherFriction()
            };

            pendingShiftUp = false;
            pendingShiftDown = false;

            physicsEngine.StepFixed(in stepInput, Time.fixedDeltaTime);

            VehiclePhysicsTelemetry t = physicsEngine.Telemetry;
            currentSpeedMph = t.SpeedMph;
            currentSteer = t.FilteredSteer;
            currentEngineRpm = t.EngineRpm;
            currentSimGear = t.CurrentGear;
            MM2.UI.MM2PerfProfiler.End("Vehicle.FixedUpdate", _pt);
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (physicsEngine != null)
            {
                physicsEngine.OnVehicleCollision(collision);
            }
        }

        private void OnCollisionStay(Collision collision)
        {
            if (physicsEngine != null)
            {
                physicsEngine.OnVehicleCollision(collision);
            }
        }

        private void ReadInput()
        {
            float steer, throttle;
            bool handbrake;
            if (MM2.UI.MM2BenchmarkRunner.TryGetAutopilotControls(out float autoSteer, out float autoThrottle, out bool autoHandbrake))
            {
                steer = autoSteer;
                throttle = autoThrottle;
                handbrake = autoHandbrake;
            }
            else
            {
                MM2.UI.MM2Input.ReadDrivingControls(out steer, out throttle, out handbrake);
            }
            if (!IsInputLocked && (VehicleDamage == null || !VehicleDamage.IsTotaled))
            {
                if (MM2.UI.MM2Input.WasHeadlightsTogglePressedThisFrame()) SetHeadlights(!headlightsOn);
                if (MM2.UI.MM2Input.WasShiftUpPressedThisFrame()) pendingShiftUp = true;
                if (MM2.UI.MM2Input.WasShiftDownPressedThisFrame()) pendingShiftDown = true;
            }

            rawThrottleInput = Mathf.Clamp(throttle, -1f, 1f);

            if (IsInputLocked || (VehicleDamage != null && VehicleDamage.IsTotaled))
            {
                rawSteerInput = 0f;
                currentThrottle = 0f;
                var rm = MM2.UI.MM2RaceManager.Instance;
                isHandbrakeActive = (VehicleDamage != null && VehicleDamage.IsTotaled) ||
                                    (rm != null && (rm.IsRaceFinished || rm.IsPlayerTotaled || rm.IsCruiseRepairZoomingIn) && !rm.IsSinkingInWater);
                UpdateVehicleLights();
                return;
            }

            rawSteerInput = Mathf.Clamp(steer, -1f, 1f);
            currentThrottle = rawThrottleInput;
            isHandbrakeActive = handbrake;
            UpdateVehicleLights();
        }

        public void SetHeadlights(bool enabled)
        {
            headlightsOn = enabled;
            if (headlightsGlowObj != null && headlightsGlowObj.activeSelf != headlightsOn)
            {
                headlightsGlowObj.SetActive(headlightsOn);
            }
            EnsureHeadlightBeams();
            ApplyHeadlightBeamTuning();
            if (leftHeadlightBeam != null) leftHeadlightBeam.enabled = headlightsOn;
            if (rightHeadlightBeam != null) rightHeadlightBeam.enabled = headlightsOn;
        }

        public void SetSirens(bool enabled)
        {
            sirensOn = enabled && HasSirens;
            if (!sirensOn)
            {
                if (siren0GlowObj != null && siren0GlowObj.activeSelf) siren0GlowObj.SetActive(false);
                if (siren1GlowObj != null && siren1GlowObj.activeSelf) siren1GlowObj.SetActive(false);
                if (playerSirenLight != null && playerSirenLight.enabled) playerSirenLight.enabled = false;
            }
        }

        public void RefreshDynamicLightsMode()
        {
            lastAppliedDynamicLightsMode = -1;
            ApplyHeadlightBeamTuning();
            if (MM2.UI.MM2GameSession.DynamicVehicleLightsMode <= 0)
            {
                if (rearBrakeGlowLight != null && rearBrakeGlowLight.enabled) rearBrakeGlowLight.enabled = false;
                if (playerSirenLight != null && playerSirenLight.enabled) playerSirenLight.enabled = false;
            }
        }

        private void EnsureHeadlightBeams()
        {
            if (leftHeadlightBeam != null && rightHeadlightBeam != null) return;

            float beamX = frontLeftCollider != null ? Mathf.Abs(frontLeftCollider.transform.localPosition.x) * 0.85f : 0.62f;
            float beamY = frontLeftCollider != null ? frontLeftCollider.transform.localPosition.y + 0.35f : 0.68f;
            float beamZ = frontLeftCollider != null ? Mathf.Abs(frontLeftCollider.transform.localPosition.z) + 0.65f : 2.05f;

            leftHeadlightBeam = GetOrCreateHeadlightSpot("MM2_HeadlightBeam_L", new Vector3(-beamX, beamY, beamZ));
            rightHeadlightBeam = GetOrCreateHeadlightSpot("MM2_HeadlightBeam_R", new Vector3(beamX, beamY, beamZ));
        }

        private void ApplyHeadlightBeamTuning()
        {
            int mode = MM2.UI.MM2GameSession.DynamicVehicleLightsMode;
            if (lastAppliedDynamicLightsMode == mode) return;
            lastAppliedDynamicLightsMode = mode;

            bool enhanced = mode >= 1;
            Color beamColor = enhanced ? new Color(1.0f, 0.95f, 0.84f, 1f) : new Color(1.0f, 0.96f, 0.86f, 1f);
            float range = enhanced ? 86f : 68f;
            float spotAngle = enhanced ? 70f : 56f;
            float innerAngle = enhanced ? 36f : 28f;
            float intensity = enhanced ? 28f : 18f;

            if (leftHeadlightBeam != null)
            {
                leftHeadlightBeam.color = beamColor;
                leftHeadlightBeam.range = range;
                leftHeadlightBeam.spotAngle = spotAngle;
                leftHeadlightBeam.innerSpotAngle = innerAngle;
                leftHeadlightBeam.intensity = intensity;
            }
            if (rightHeadlightBeam != null)
            {
                rightHeadlightBeam.color = beamColor;
                rightHeadlightBeam.range = range;
                rightHeadlightBeam.spotAngle = spotAngle;
                rightHeadlightBeam.innerSpotAngle = innerAngle;
                rightHeadlightBeam.intensity = intensity;
            }
        }

        private Light GetOrCreateRearBrakeLight()
        {
            if (rearBrakeGlowLight != null) return rearBrakeGlowLight;

            float rearY = rearLeftCollider != null ? rearLeftCollider.transform.localPosition.y + 0.38f : 0.62f;
            float rearZ = rearLeftCollider != null ? -Mathf.Abs(rearLeftCollider.transform.localPosition.z) - 0.92f : -2.25f;

            Transform t = transform.Find("MM2_RearBrakeGlow");
            GameObject go = t != null ? t.gameObject : new GameObject("MM2_RearBrakeGlow");
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(0f, rearY, rearZ);

            Light pt = go.GetComponent<Light>();
            if (pt == null) pt = go.AddComponent<Light>();
            pt.type = LightType.Point;
            pt.shadows = LightShadows.None;
            pt.color = new Color(1f, 0.10f, 0.08f, 1f);
            pt.range = 9.5f;
            pt.intensity = 4.2f;
            pt.enabled = false;
            rearBrakeGlowLight = pt;
            return rearBrakeGlowLight;
        }

        private Light GetOrCreatePlayerSirenLight()
        {
            if (playerSirenLight != null) return playerSirenLight;

            float roofY = 1.65f;
            if (siren0GlowObj != null)
            {
                roofY = Mathf.Max(1.1f, siren0GlowObj.transform.localPosition.y + 0.25f);
            }

            Transform t = transform.Find("MM2_PlayerSirenStrobe");
            GameObject go = t != null ? t.gameObject : new GameObject("MM2_PlayerSirenStrobe");
            go.transform.SetParent(transform, false);
            go.transform.localPosition = new Vector3(0f, roofY, 0f);

            Light pt = go.GetComponent<Light>();
            if (pt == null) pt = go.AddComponent<Light>();
            pt.type = LightType.Point;
            pt.shadows = LightShadows.None;
            pt.range = 20f;
            pt.intensity = 10.5f;
            pt.enabled = false;
            playerSirenLight = pt;
            return playerSirenLight;
        }

        private Light GetOrCreateHeadlightSpot(string childName, Vector3 localPos)
        {
            Transform t = transform.Find(childName);
            GameObject go = t != null ? t.gameObject : new GameObject(childName);
            go.transform.SetParent(transform, false);
            go.transform.localPosition = localPos;
            go.transform.localRotation = Quaternion.Euler(7.5f, 0f, 0f);

            Light spot = go.GetComponent<Light>();
            if (spot == null)
            {
                spot = go.AddComponent<Light>();
            }
            spot.type = LightType.Spot;
            spot.color = new Color(1.0f, 0.96f, 0.86f, 1f);
            spot.range = 68f;
            spot.spotAngle = 56f;
            spot.innerSpotAngle = 28f;
            spot.intensity = 18f;
            spot.shadows = LightShadows.None;
            spot.enabled = headlightsOn;
            return spot;
        }

        private void UpdateVehicleLights()
        {
            if (headlightsGlowObj != null && headlightsGlowObj.activeSelf != headlightsOn)
            {
                headlightsGlowObj.SetActive(headlightsOn);
            }
            if (headlightsOn && (leftHeadlightBeam == null || rightHeadlightBeam == null))
            {
                EnsureHeadlightBeams();
                lastAppliedDynamicLightsMode = -1;
            }
            if (leftHeadlightBeam != null || rightHeadlightBeam != null)
            {
                ApplyHeadlightBeamTuning();
            }
            if (leftHeadlightBeam != null && leftHeadlightBeam.enabled != headlightsOn)
            {
                leftHeadlightBeam.enabled = headlightsOn;
            }
            if (rightHeadlightBeam != null && rightHeadlightBeam.enabled != headlightsOn)
            {
                rightHeadlightBeam.enabled = headlightsOn;
            }

            if (rb == null) return;
            float forwardSpeed = Vector3.Dot(rb.linearVelocity, transform.forward);
            bool braking = isHandbrakeActive ||
                           (forwardSpeed > 0.5f && currentThrottle < -0.05f) ||
                           (Mathf.Abs(forwardSpeed) <= 0.5f && currentThrottle < -0.05f);
            bool reversing = forwardSpeed < -0.4f && currentThrottle < -0.05f;
            bool showBrake = braking && !reversing;

            if (brakelightsGlowObj != null)
            {
                if (brakelightsGlowObj.activeSelf != showBrake) brakelightsGlowObj.SetActive(showBrake);
            }
            if (reverselightsGlowObj != null)
            {
                if (reverselightsGlowObj.activeSelf != reversing) reverselightsGlowObj.SetActive(reversing);
            }

            bool enhancedPlayerLights = MM2.UI.MM2GameSession.DynamicVehicleLightsMode >= 1;
            if (enhancedPlayerLights)
            {
                bool wantRearGlow = showBrake || reversing;
                if (wantRearGlow)
                {
                    Light rearLt = GetOrCreateRearBrakeLight();
                    if (showBrake)
                    {
                        rearLt.color = new Color(1.0f, 0.10f, 0.08f, 1f);
                        rearLt.range = 9.5f;
                        rearLt.intensity = 4.2f;
                    }
                    else
                    {
                        rearLt.color = new Color(0.92f, 0.96f, 1.0f, 1f);
                        rearLt.range = 8.0f;
                        rearLt.intensity = 3.2f;
                    }
                    if (!rearLt.enabled) rearLt.enabled = true;
                }
                else if (rearBrakeGlowLight != null && rearBrakeGlowLight.enabled)
                {
                    rearBrakeGlowLight.enabled = false;
                }
            }
            else if (rearBrakeGlowLight != null && rearBrakeGlowLight.enabled)
            {
                rearBrakeGlowLight.enabled = false;
            }

            if (sirensOn && HasSirens)
            {
                bool phase0 = (Mathf.FloorToInt(Time.time * 4.2f) & 1) == 0;
                if (siren0GlowObj != null && siren0GlowObj.activeSelf != phase0)
                {
                    siren0GlowObj.SetActive(phase0);
                }
                if (siren1GlowObj != null && siren1GlowObj.activeSelf == phase0)
                {
                    siren1GlowObj.SetActive(!phase0);
                }

                if (enhancedPlayerLights)
                {
                    Light sirenLt = GetOrCreatePlayerSirenLight();
                    sirenLt.color = phase0
                        ? new Color(1.0f, 0.10f, 0.10f, 1f)
                        : new Color(0.12f, 0.44f, 1.0f, 1f);
                    if (!sirenLt.enabled) sirenLt.enabled = true;
                }
                else if (playerSirenLight != null && playerSirenLight.enabled)
                {
                    playerSirenLight.enabled = false;
                }
            }
            else
            {
                if (siren0GlowObj != null && siren0GlowObj.activeSelf) siren0GlowObj.SetActive(false);
                if (siren1GlowObj != null && siren1GlowObj.activeSelf) siren1GlowObj.SetActive(false);
                if (playerSirenLight != null && playerSirenLight.enabled) playerSirenLight.enabled = false;
            }
        }

        private void UpdateWheelMeshes()
        {
            if (VehicleDamage != null && VehicleDamage.IsTotaled)
            {
                return;
            }
            if (physicsEngine != null)
            {
                physicsEngine.SyncWheelVisuals(frontLeftMesh, frontRightMesh, rearLeftMesh, rearRightMesh);
            }
        }

        private void EnsureTireSmokeEmitters()
        {
            Vector3 flPos = ComputeWheelParticleLocalOffset(0, frontLeftCollider);
            Vector3 frPos = ComputeWheelParticleLocalOffset(1, frontRightCollider);
            Vector3 rlPos = ComputeWheelParticleLocalOffset(2, rearLeftCollider);
            Vector3 rrPos = ComputeWheelParticleLocalOffset(3, rearRightCollider);

            if (tireSmokeFL == null) tireSmokeFL = CreateTireSmokeEmitter("MM2_WheelPtx_FL", flPos);
            else tireSmokeFL.transform.localPosition = flPos;

            if (tireSmokeFR == null) tireSmokeFR = CreateTireSmokeEmitter("MM2_WheelPtx_FR", frPos);
            else tireSmokeFR.transform.localPosition = frPos;

            if (tireSmokeRL == null) tireSmokeRL = CreateTireSmokeEmitter("MM2_TireSmoke_RL", rlPos);
            else tireSmokeRL.transform.localPosition = rlPos;

            if (tireSmokeRR == null) tireSmokeRR = CreateTireSmokeEmitter("MM2_TireSmoke_RR", rrPos);
            else tireSmokeRR.transform.localPosition = rrPos;
        }

        private Vector3 ComputeWheelParticleLocalOffset(int wheelIndex, WheelCollider wc)
        {
            if (wc != null)
            {
                return wc.transform.localPosition + new Vector3(0f, -wc.radius * 0.82f, -0.15f);
            }
            if (physicsContext != null && physicsContext.WheelMounts != null && wheelIndex < physicsContext.WheelMounts.Length)
            {
                VehicleWheelMount mount = physicsContext.WheelMounts[wheelIndex];
                float r = mount.Radius > 0.05f ? mount.Radius : 0.34f;
                return mount.LocalPosition + new Vector3(0f, -r * 0.82f, -0.15f);
            }
            return new Vector3((wheelIndex & 1) == 0 ? -0.8f : 0.8f, 0.1f, wheelIndex < 2 ? 1.2f : -1.2f);
        }

        private ParticleSystem CreateTireSmokeEmitter(string emitterName, Vector3 localOffset)
        {
            Transform existing = transform.Find(emitterName);
            GameObject go = existing != null ? existing.gameObject : new GameObject(emitterName);
            go.transform.SetParent(transform, false);
            go.transform.localPosition = localOffset;
            go.transform.localRotation = Quaternion.identity;

            ParticleSystem ps = go.GetComponent<ParticleSystem>();
            if (ps == null) ps = go.AddComponent<ParticleSystem>();

            var main = ps.main;
            main.loop = true;
            main.playOnAwake = true;
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.55f, 1.05f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(0.6f, 1.8f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.48f, 0.92f);
            main.startRotation = new ParticleSystem.MinMaxCurve(0f, Mathf.PI * 2f);
            main.gravityModifier = -0.08f;
            main.maxParticles = 240;

            var emission = ps.emission;
            emission.enabled = false;
            emission.rateOverTime = 0f;

            var shape = ps.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle = 24f;
            shape.radius = 0.18f;
            shape.rotation = new Vector3(-25f, 180f, 0f);

            var texSheet = ps.textureSheetAnimation;
            texSheet.enabled = true;
            texSheet.mode = ParticleSystemAnimationMode.Grid;
            texSheet.numTilesX = 2;
            texSheet.numTilesY = 2;
            texSheet.animation = ParticleSystemAnimationType.WholeSheet;
            texSheet.timeMode = ParticleSystemAnimationTimeMode.Lifetime;
            texSheet.frameOverTime = new ParticleSystem.MinMaxCurve(0f, new AnimationCurve(
                new Keyframe(0f, 0f),
                new Keyframe(1f, 0f)
            ));
            texSheet.startFrame = new ParticleSystem.MinMaxCurve(0f, 1f);
            texSheet.cycleCount = 1;

            var sizeOverLifetime = ps.sizeOverLifetime;
            sizeOverLifetime.enabled = true;
            sizeOverLifetime.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                new Keyframe(0f, 0.45f),
                new Keyframe(0.35f, 1.05f),
                new Keyframe(1f, 2.25f)
            ));

            var colorOverLifetime = ps.colorOverLifetime;
            colorOverLifetime.enabled = true;
            Gradient grad = new Gradient();
            grad.SetKeys(
                new[]
                {
                    new GradientColorKey(Color.white, 0f),
                    new GradientColorKey(new Color(0.92f, 0.92f, 0.92f), 0.55f),
                    new GradientColorKey(new Color(0.82f, 0.82f, 0.82f), 1f)
                },
                new[]
                {
                    new GradientAlphaKey(0f, 0f),
                    new GradientAlphaKey(0.62f, 0.12f),
                    new GradientAlphaKey(0.35f, 0.55f),
                    new GradientAlphaKey(0f, 1f)
                }
            );
            colorOverLifetime.color = new ParticleSystem.MinMaxGradient(grad);

            var psRenderer = go.GetComponent<ParticleSystemRenderer>();
            if (psRenderer != null)
            {
                psRenderer.renderMode = ParticleSystemRenderMode.Billboard;
                psRenderer.sortMode = ParticleSystemSortMode.Distance;
                psRenderer.sharedMaterial = MM2VehicleDamage.GetOrCreateSmokeMaterial();
                psRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                psRenderer.receiveShadows = false;
            }

            if (!ps.isPlaying) ps.Play();
            return ps;
        }

        private void UpdateTireSmoke()
        {
            EnsureTireSmokeEmitters();
            if (tireSmokeRL == null || tireSmokeRR == null || rb == null || physicsEngine == null) return;

            if (cachedVehicleAudio == null)
            {
                cachedVehicleAudio = GetComponent<VehicleAudio>();
            }

            VehiclePhysicsTelemetry t = physicsEngine.Telemetry;
            for (int w = 0; w < 4; w++)
            {
                if (!physicsEngine.TryGetWheelContact(w, out wheelParticleContacts[w]))
                {
                    wheelParticleContacts[w] = default;
                }
            }

            VehicleAudio.RoadSurfaceKind surface = cachedVehicleAudio != null
                ? cachedVehicleAudio.CurrentRoadSurface
                : ((MM2EnvironmentManager.CurrentWeatherIndex == 3 || MM2EnvironmentManager.WeatherFriction < 0.88f)
                    ? VehicleAudio.RoadSurfaceKind.WetAsphalt
                    : VehicleAudio.RoadSurfaceKind.Asphalt);

            bool isRaining = MM2EnvironmentManager.CurrentWeatherIndex == 3;
            float speedMph = t.SpeedMph;
            float smokeSlip = t.TireSmokeIntensity;

            ParticleSystem[] emitters = { tireSmokeFL, tireSmokeFR, tireSmokeRL, tireSmokeRR };
            for (int i = 0; i < 4; i++)
            {
                ParticleSystem ps = emitters[i];
                if (ps == null) continue;

                bool isRear = i >= 2;
                bool grounded = wheelParticleContacts[i].Grounded || (isRear && (i == 2 ? t.RearLeftGrounded : t.RearRightGrounded));
                if (!grounded)
                {
                    SetWheelParticleState(ps, false, Color.white, 0f, 0.5f, -0.08f, 0.8f, 1.4f, 0.7f);
                    continue;
                }

                float wheelSlip = Mathf.Max(wheelParticleContacts[i].SlipIntensity, isRear ? smokeSlip : smokeSlip * 0.45f);
                bool emit = false;
                Color col = Color.white;
                float rate = 0f;
                float size = 0.6f;
                float gravity = -0.08f;
                float minSpd = 0.6f;
                float maxSpd = 1.8f;
                float life = 0.8f;

                switch (surface)
                {
                    case VehicleAudio.RoadSurfaceKind.ShallowWater:
                    {
                        float spd01 = Mathf.Clamp01((speedMph - 3.5f) / 42f);
                        float intensity = Mathf.Clamp01(Mathf.Max(spd01, wheelSlip * 0.85f));
                        emit = intensity > 0.06f && speedMph > 3.5f;
                        rate = Mathf.Lerp(20f, 82f, intensity);
                        size = Mathf.Lerp(0.42f, 1.05f, intensity);
                        gravity = 1.35f;
                        minSpd = Mathf.Lerp(1.6f, 4.2f, intensity);
                        maxSpd = Mathf.Lerp(3.2f, 6.8f, intensity);
                        life = Mathf.Lerp(0.32f, 0.58f, intensity);
                        col = new Color(0.84f, 0.94f, 0.99f, Mathf.Lerp(0.45f, 0.78f, intensity));
                        break;
                    }
                    case VehicleAudio.RoadSurfaceKind.WetAsphalt:
                    {
                        // In rain/wet pavement, replace dry smoke with wet tire spray & high-speed roostertails
                        float sprayFromSpeed = isRaining
                            ? Mathf.Clamp01((speedMph - 16f) / 68f) * (isRear ? 0.85f : 0.48f)
                            : Mathf.Clamp01((speedMph - 24f) / 72f) * (isRear ? 0.55f : 0.25f);
                        float intensity = Mathf.Clamp01(Mathf.Max(sprayFromSpeed, wheelSlip * 0.95f));
                        emit = intensity > 0.10f && speedMph > 6f;
                        rate = Mathf.Lerp(14f, 64f, intensity);
                        size = Mathf.Lerp(0.42f, 0.96f, intensity);
                        gravity = 0.45f;
                        minSpd = Mathf.Lerp(0.9f, 2.5f, intensity);
                        maxSpd = Mathf.Lerp(1.8f, 4.4f, intensity);
                        life = Mathf.Lerp(0.35f, 0.62f, intensity);
                        col = new Color(0.82f, 0.88f, 0.92f, Mathf.Lerp(0.24f, 0.52f, intensity));
                        break;
                    }
                    case VehicleAudio.RoadSurfaceKind.Grass:
                    {
                        float spd01 = Mathf.Clamp01((speedMph - 12f) / 55f) * (isRear ? 0.75f : 0.35f);
                        float intensity = Mathf.Clamp01(Mathf.Max(spd01, wheelSlip));
                        emit = intensity > 0.10f && (speedMph > 6f || wheelSlip > 0.20f);
                        rate = Mathf.Lerp(14f, 58f, intensity);
                        size = Mathf.Lerp(0.38f, 0.85f, intensity);
                        gravity = 0.58f;
                        minSpd = Mathf.Lerp(1.0f, 2.8f, intensity);
                        maxSpd = Mathf.Lerp(2.0f, 4.6f, intensity);
                        life = Mathf.Lerp(0.38f, 0.68f, intensity);
                        col = new Color(0.46f, 0.54f, 0.30f, Mathf.Lerp(0.36f, 0.68f, intensity));
                        break;
                    }
                    case VehicleAudio.RoadSurfaceKind.DirtOrSand:
                    {
                        float spd01 = Mathf.Clamp01((speedMph - 8f) / 48f) * (isRear ? 0.85f : 0.45f);
                        float intensity = Mathf.Clamp01(Mathf.Max(spd01, wheelSlip));
                        emit = intensity > 0.08f && (speedMph > 5f || wheelSlip > 0.18f);
                        rate = Mathf.Lerp(18f, 66f, intensity);
                        size = Mathf.Lerp(0.55f, 1.25f, intensity);
                        gravity = -0.02f;
                        minSpd = Mathf.Lerp(0.7f, 2.0f, intensity);
                        maxSpd = Mathf.Lerp(1.4f, 3.4f, intensity);
                        life = Mathf.Lerp(0.58f, 1.05f, intensity);
                        col = new Color(0.76f, 0.67f, 0.52f, Mathf.Lerp(0.34f, 0.65f, intensity));
                        break;
                    }
                    case VehicleAudio.RoadSurfaceKind.Snow:
                    {
                        float spd01 = Mathf.Clamp01((speedMph - 10f) / 50f) * (isRear ? 0.80f : 0.40f);
                        float intensity = Mathf.Clamp01(Mathf.Max(spd01, wheelSlip));
                        emit = intensity > 0.10f && (speedMph > 5f || wheelSlip > 0.18f);
                        rate = Mathf.Lerp(16f, 64f, intensity);
                        size = Mathf.Lerp(0.44f, 0.98f, intensity);
                        gravity = 0.42f;
                        minSpd = Mathf.Lerp(1.0f, 2.6f, intensity);
                        maxSpd = Mathf.Lerp(1.9f, 4.2f, intensity);
                        life = Mathf.Lerp(0.42f, 0.72f, intensity);
                        col = new Color(0.94f, 0.97f, 1.0f, Mathf.Lerp(0.40f, 0.72f, intensity));
                        break;
                    }
                    default:
                    {
                        // Dry asphalt / cobble: classic tire smoke on rear wheels or heavily slipping front wheels
                        float intensity = isRear ? Mathf.Max(smokeSlip, wheelSlip) : (wheelSlip > 0.45f ? wheelSlip : 0f);
                        emit = intensity > 0.12f;
                        rate = Mathf.Lerp(18f, 68f, intensity);
                        size = Mathf.Lerp(0.55f, 1.15f, intensity);
                        gravity = -0.08f;
                        minSpd = 0.6f;
                        maxSpd = 1.8f;
                        life = Mathf.Lerp(0.55f, 1.05f, intensity);
                        col = new Color(0.95f, 0.95f, 0.95f, Mathf.Lerp(0.38f, 0.68f, intensity));
                        break;
                    }
                }

                SetWheelParticleState(ps, emit, col, rate, size, gravity, minSpd, maxSpd, life);
            }
        }

        private static void SetWheelParticleState(
            ParticleSystem ps,
            bool active,
            Color color,
            float rate,
            float size,
            float gravityModifier,
            float minSpeed,
            float maxSpeed,
            float lifetime)
        {
            if (ps == null) return;
            var emission = ps.emission;
            if (!active)
            {
                if (emission.enabled) emission.enabled = false;
                return;
            }

            if (!emission.enabled) emission.enabled = true;
            emission.rateOverTime = rate;

            var main = ps.main;
            main.startColor = color;
            main.startSize = new ParticleSystem.MinMaxCurve(size * 0.75f, size * 1.25f);
            main.gravityModifier = gravityModifier;
            main.startSpeed = new ParticleSystem.MinMaxCurve(minSpeed, maxSpeed);
            main.startLifetime = new ParticleSystem.MinMaxCurve(lifetime * 0.78f, lifetime * 1.18f);
        }
    }
}
