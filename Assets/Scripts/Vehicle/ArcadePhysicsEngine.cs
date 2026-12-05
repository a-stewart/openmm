using UnityEngine;

namespace MM2.Vehicle
{
    /// <summary>
    /// Open Madness hybrid WheelCollider + arcade-assisted vehicle physics engine.
    /// Preserves the original Open Madness handling model behind <see cref="IVehiclePhysicsEngine"/>.
    /// </summary>
    public sealed class ArcadePhysicsEngine : IVehiclePhysicsEngine
    {
        public VehiclePhysicsEngineType EngineType => VehiclePhysicsEngineType.Arcade;
        public string DisplayName => "Open Madness Arcade";
        public VehiclePhysicsTelemetry Telemetry => telemetry;

        public MM2Engine SimEngine => simEngine;
        public MM2Transmission SimTransmission => simTrans;

        private VehiclePhysicsContext ctx;
        private VehiclePhysicsTelemetry telemetry;

        private readonly MM2Engine simEngine = new MM2Engine();
        private readonly MM2Transmission simTrans = new MM2Transmission();
        private readonly MM2Drivetrain poweredDrivetrain = new MM2Drivetrain();
        private readonly MM2Drivetrain freeDrivetrain = new MM2Drivetrain();
        private readonly MM2Wheel[] simWheels =
        {
            new MM2Wheel(),
            new MM2Wheel(),
            new MM2Wheel(),
            new MM2Wheel()
        };

        private float discreteSteerState;
        private float currentSteer;
        private float fullLockDriftFactor;
        private float sustainedTurnDrift;
        private float handbrakeEntryMoveSign;
        private float handbrakeSpinSign;
        private Vector3 handbrakeEntryForward;
        private float cachedWeatherFriction = 1f;
        private readonly VehicleWheelContact[] wheelContacts = new VehicleWheelContact[4];
        private readonly float[] prevWheelLocalY = new float[4];
        private readonly bool[] prevWheelGrounded = new bool[4];

        private WheelCollider FL => ctx != null ? ctx.WheelColliders[0] : null;
        private WheelCollider FR => ctx != null ? ctx.WheelColliders[1] : null;
        private WheelCollider RL => ctx != null ? ctx.WheelColliders[2] : null;
        private WheelCollider RR => ctx != null ? ctx.WheelColliders[3] : null;

        public void Initialize(VehiclePhysicsContext context)
        {
            ctx = context;
            if (ctx == null || ctx.Rigidbody == null || ctx.Config == null) return;

            MM2CarSimConfig cfg = ctx.Config;
            cfg.EnsureValidDefaults();
            cfg.Mass = ctx.VehicleMassKg;

            Rigidbody rb = ctx.Rigidbody;
            rb.mass = ctx.VehicleMassKg;
            rb.centerOfMass = ctx.ArcadeCenterOfMassOffset;
            rb.ResetInertiaTensor();
            rb.angularDamping = 2.5f;

            // Enable WheelColliders for Arcade mode and position them with the 1G resting offset
            Vector3 suspMountOffset = new Vector3(0f, 0.04f, 0f);
            for (int i = 0; i < 4; i++)
            {
                WheelCollider col = ctx.WheelColliders[i];
                if (col == null) continue;
                col.enabled = true;
                if (ctx.WheelMounts[i].Radius > 0.05f)
                {
                    col.transform.localPosition = ctx.WheelMounts[i].LocalPosition + suspMountOffset;
                    col.radius = ctx.WheelMounts[i].Radius;
                }
            }

            Vector3 flPos = FL != null ? FL.transform.localPosition : ctx.WheelMounts[0].LocalPosition;
            Vector3 frPos = FR != null ? FR.transform.localPosition : ctx.WheelMounts[1].LocalPosition;
            Vector3 rlPos = RL != null ? RL.transform.localPosition : ctx.WheelMounts[2].LocalPosition;
            Vector3 rrPos = RR != null ? RR.transform.localPosition : ctx.WheelMounts[3].LocalPosition;
            float fRad = FL != null ? FL.radius : Mathf.Max(0.25f, ctx.WheelMounts[0].Radius);
            float rRad = RL != null ? RL.radius : Mathf.Max(0.25f, ctx.WheelMounts[2].Radius);

            ConfigureForgivingChassisCollider(Mathf.Max(fRad, rRad));

            simWheels[0].Initialize(cfg.WheelFront, flPos, fRad, ctx.VehicleMassKg, cfg.CenterOfGravity, true);
            simWheels[1].Initialize(cfg.WheelFront, frPos, fRad, ctx.VehicleMassKg, cfg.CenterOfGravity, true);
            simWheels[2].Initialize(cfg.WheelBack, rlPos, rRad, ctx.VehicleMassKg, cfg.CenterOfGravity, false);
            simWheels[3].Initialize(cfg.WheelBack, rrPos, rRad, ctx.VehicleMassKg, cfg.CenterOfGravity, false);

            simEngine.ApplyConfig(cfg);
            float driveWheelRadius = (cfg.DrivetrainType == 1) ? fRad : rRad;
            simTrans.ApplyConfig(cfg, driveWheelRadius, simEngine);

            if (cfg.DrivetrainType == 1)
            {
                poweredDrivetrain.Configure(cfg.DrivetrainAngInertia, cfg.DrivetrainBrakeDynamicCoef, cfg.DrivetrainBrakeStaticCoef, true, simWheels[0], simWheels[1]);
                freeDrivetrain.Configure(cfg.FreetrainAngInertia, cfg.FreetrainBrakeDynamicCoef, cfg.FreetrainBrakeStaticCoef, false, simWheels[2], simWheels[3]);
            }
            else if (cfg.DrivetrainType == 2)
            {
                poweredDrivetrain.Configure(cfg.DrivetrainAngInertia, cfg.DrivetrainBrakeDynamicCoef, cfg.DrivetrainBrakeStaticCoef, true, simWheels[0], simWheels[1], simWheels[2], simWheels[3]);
                freeDrivetrain.Configure(cfg.FreetrainAngInertia, cfg.FreetrainBrakeDynamicCoef, cfg.FreetrainBrakeStaticCoef, false);
            }
            else
            {
                poweredDrivetrain.Configure(cfg.DrivetrainAngInertia, cfg.DrivetrainBrakeDynamicCoef, cfg.DrivetrainBrakeStaticCoef, true, simWheels[2], simWheels[3]);
                freeDrivetrain.Configure(cfg.FreetrainAngInertia, cfg.FreetrainBrakeDynamicCoef, cfg.FreetrainBrakeStaticCoef, false, simWheels[0], simWheels[1]);
            }

            cachedWeatherFriction = MM2.Archive.MM2EnvironmentManager.GetEffectiveTireFrictionMultiplier(cfg.CarFrictionHandling);
            RefreshWeatherGrip(cachedWeatherFriction);
            ResetState();
        }

        public void Shutdown()
        {
            if (ctx == null) return;
            for (int i = 0; i < 4; i++)
            {
                WheelCollider col = ctx.WheelColliders[i];
                if (col != null)
                {
                    col.motorTorque = 0f;
                    col.brakeTorque = 0f;
                    col.steerAngle = 0f;
                    col.enabled = false;
                }
            }
        }

        public void ResetState()
        {
            discreteSteerState = 0f;
            currentSteer = 0f;
            fullLockDriftFactor = 0f;
            sustainedTurnDrift = 0f;
            handbrakeEntryMoveSign = 0f;
            handbrakeSpinSign = 0f;
            handbrakeEntryForward = Vector3.zero;
            simEngine.Reset();
            simTrans.Reset();
            poweredDrivetrain.Reset();
            freeDrivetrain.Reset();
            for (int i = 0; i < 4; i++) simWheels[i].Reset();
        }

        public void RefreshWeatherGrip(float weatherFriction)
        {
            cachedWeatherFriction = Mathf.Max(0.25f, weatherFriction);
            if (ctx == null) return;
            ConfigureWheelColliderFromMM2(FL, simWheels[0], ctx.ForwardGripStiffness, ctx.FrontSidewaysGripStiffness);
            ConfigureWheelColliderFromMM2(FR, simWheels[1], ctx.ForwardGripStiffness, ctx.FrontSidewaysGripStiffness);
            ConfigureWheelColliderFromMM2(RL, simWheels[2], ctx.ForwardGripStiffness, ctx.RearSidewaysGripStiffness);
            ConfigureWheelColliderFromMM2(RR, simWheels[3], ctx.ForwardGripStiffness, ctx.RearSidewaysGripStiffness);
        }

        public void StepFixed(in VehiclePhysicsInput input, float dt)
        {
            if (ctx == null || ctx.Rigidbody == null || ctx.Config == null) return;

            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;
            cachedWeatherFriction = input.WeatherFriction > 0.05f ? input.WeatherFriction : cachedWeatherFriction;

            float speedMph = rb.linearVelocity.magnitude * 2.23694f;
            float forwardSpeed = Vector3.Dot(rb.linearVelocity, tf.forward);

            if (input.IsAnalogWheel)
            {
                currentSteer = Mathf.Clamp(input.RawSteer, -1f, 1f);
                discreteSteerState = currentSteer;
            }
            else
            {
                StepDiscreteSteeringFilter(input.RawSteer, input.Handbrake, dt);
            }
            StepMM2Physics(input, forwardSpeed, speedMph, dt);
            ApplySteering(input.RawSteer, input.Handbrake, speedMph, dt);
            ApplyDriveAndBrakes(input, speedMph, dt);
            StepCurbClimbAssist(input.Throttle);
            ApplyCorneringGripAssist(input.RawSteer, input.Handbrake, dt);
            ApplyAntiRollBars();
            ApplyDownforce(input.IsWaterSinking);

            int grounded = CountGroundedWheels();
            bool rlGrounded = RL != null && RL.isGrounded;
            bool rrGrounded = RR != null && RR.isGrounded;

            float latSpeed = Mathf.Abs(Vector3.Dot(rb.linearVelocity, tf.right));
            float launchIntensity = 0f;
            if (input.Throttle > 0.80f && speedMph > 1.5f && speedMph < 23f)
            {
                launchIntensity = Mathf.Clamp01(1.0f - (speedMph - 4f) / 19f) * 0.85f;
            }
            float driftIntensity = 0f;
            if (speedMph > 10f)
            {
                float latFactor = Mathf.InverseLerp(2.0f, 8.5f, latSpeed);
                float hbFactor = input.Handbrake ? 1.0f : 0f;
                driftIntensity = Mathf.Max(latFactor, hbFactor);
            }

            bool isReversing = !(input.Throttle > 0.05f || forwardSpeed > 0.25f) &&
                               (forwardSpeed < -0.45f || (forwardSpeed <= 0.25f && input.Throttle < -0.05f));

            float smokeIntensity = Mathf.Clamp01(Mathf.Max(launchIntensity, driftIntensity));
            bool hardBraking = forwardSpeed > 4.5f && input.Throttle < -0.45f;
            float invDt = 1f / Mathf.Max(dt, 0.005f);
            for (int i = 0; i < 4; i++)
            {
                WheelCollider col = ctx.WheelColliders[i];
                if (col != null && col.enabled && col.GetGroundHit(out WheelHit hit))
                {
                    col.GetWorldPose(out Vector3 wheelWorldPos, out _);
                    float localY = tf.InverseTransformPoint(wheelWorldPos).y;
                    float compRate = prevWheelGrounded[i]
                        ? Mathf.Max(0f, (localY - prevWheelLocalY[i]) * invDt)
                        : Mathf.Max(0f, -Vector3.Dot(rb.linearVelocity, hit.normal));
                    prevWheelLocalY[i] = localY;
                    prevWheelGrounded[i] = true;

                    float colSlip = Mathf.Max(Mathf.Abs(hit.sidewaysSlip) * 0.85f, Mathf.Abs(hit.forwardSlip) * 0.65f);
                    float wheelSlip = i >= 2
                        ? Mathf.Max(smokeIntensity, colSlip)
                        : Mathf.Max(driftIntensity * 0.65f, colSlip);
                    if (hardBraking)
                    {
                        wheelSlip = Mathf.Max(wheelSlip, Mathf.Clamp01((speedMph - 10f) / 30f) * 0.72f);
                    }

                    float wWidth = ctx.WheelMounts[i].Width > 0.05f ? ctx.WheelMounts[i].Width : 0.26f;
                    wheelContacts[i] = new VehicleWheelContact
                    {
                        Grounded = true,
                        WorldPoint = hit.point,
                        WorldNormal = hit.normal.sqrMagnitude > 0.01f ? hit.normal.normalized : Vector3.up,
                        Width = Mathf.Clamp(wWidth, 0.16f, 0.55f),
                        SlipIntensity = Mathf.Clamp01(wheelSlip),
                        CompressionRate = compRate,
                        HitCollider = hit.collider
                    };
                }
                else
                {
                    prevWheelGrounded[i] = false;
                    wheelContacts[i] = default;
                }
            }

            telemetry = new VehiclePhysicsTelemetry
            {
                SpeedMph = speedMph,
                ForwardSpeedMs = forwardSpeed,
                EngineRpm = simEngine.CurrentRPM,
                EngineMaxRpm = simEngine.MaxRPM,
                CurrentGear = simTrans.CurrentGear,
                FilteredSteer = currentSteer,
                IsReversing = isReversing,
                GroundedWheels = grounded,
                RearLeftGrounded = rlGrounded,
                RearRightGrounded = rrGrounded,
                TireSmokeIntensity = smokeIntensity
            };
        }

        public bool TryGetWheelContact(int wheelIndex, out VehicleWheelContact contact)
        {
            if (wheelIndex < 0 || wheelIndex >= 4)
            {
                contact = default;
                return false;
            }
            contact = wheelContacts[wheelIndex];
            return contact.Grounded;
        }

        public void SyncWheelVisuals(Transform fl, Transform fr, Transform rl, Transform rr)
        {
            SyncWheelPose(FL, fl);
            SyncWheelPose(FR, fr);
            SyncWheelPose(RL, rl);
            SyncWheelPose(RR, rr);
        }

        public void OnVehicleCollision(Collision collision)
        {
            // Handled externally by MM2VehicleDamage in Arcade mode.
        }

        private void ConfigureForgivingChassisCollider(float maxWheelRadius)
        {
            BoxCollider boxCol = ctx.Transform.GetComponent<BoxCollider>();
            if (boxCol == null) return;

            boxCol.enabled = true;
            boxCol.isTrigger = false;

            float minBottomY = Mathf.Max(0.42f, maxWheelRadius * 1.25f);
            float topY = Mathf.Max(minBottomY + 0.80f, boxCol.center.y + boxCol.size.y * 0.5f);
            float newSizeY = topY - minBottomY;
            float newCenterY = minBottomY + newSizeY * 0.5f;

            float newSizeX = Mathf.Clamp(boxCol.size.x, 1.65f, 1.82f);
            float newSizeZ = Mathf.Clamp(boxCol.size.z, 4.10f, 4.55f);

            boxCol.size = new Vector3(newSizeX, newSizeY, newSizeZ);
            boxCol.center = new Vector3(boxCol.center.x, newCenterY, boxCol.center.z);

            if (boxCol.sharedMaterial == null || boxCol.sharedMaterial.dynamicFriction > 0.01f)
            {
                var slipMat = new PhysicsMaterial("MM2_ChassisSlip")
                {
                    dynamicFriction = 0f,
                    staticFriction = 0f,
                    bounciness = 0.05f,
                    frictionCombine = PhysicsMaterialCombine.Minimum,
                    bounceCombine = PhysicsMaterialCombine.Minimum
                };
                boxCol.sharedMaterial = slipMat;
            }
        }

        private void ConfigureWheelColliderFromMM2(
            WheelCollider col,
            MM2Wheel simWheel,
            float forwardStiffness,
            float sidewaysStiffness)
        {
            if (col == null || simWheel == null) return;

            col.wheelDampingRate = 0.4f;

            if (col.suspensionDistance < 0.24f || col.suspensionDistance > 0.30f)
            {
                col.suspensionDistance = 0.26f;
            }
            JointSpring spring = col.suspensionSpring;
            spring.spring = Mathf.Clamp(spring.spring, 34000f, 45000f);
            spring.damper = Mathf.Clamp(spring.damper, 4200f, 6500f);
            spring.targetPosition = 0.5f;
            col.suspensionSpring = spring;

            float optSlip = Mathf.Clamp(simWheel.Config.OptimumSlipPercent, 0.10f, 0.25f);
            float slidingRatio = Mathf.Clamp(simWheel.Config.SlidingFric / Mathf.Max(0.5f, simWheel.Config.StaticFric), 0.75f, 1.0f);

            WheelFrictionCurve fFric = col.forwardFriction;
            fFric.extremumSlip = optSlip * 2.0f;
            fFric.extremumValue = 1.20f;
            fFric.asymptoteSlip = optSlip * 4.5f;
            fFric.asymptoteValue = 1.20f * slidingRatio;
            fFric.stiffness = forwardStiffness * cachedWeatherFriction;
            col.forwardFriction = fFric;

            WheelFrictionCurve sFric = col.sidewaysFriction;
            sFric.extremumSlip = optSlip * 1.35f;
            sFric.extremumValue = 1.25f;
            sFric.asymptoteSlip = optSlip * 3.5f;
            sFric.asymptoteValue = 1.25f * slidingRatio;
            sFric.stiffness = sidewaysStiffness * cachedWeatherFriction;
            col.sidewaysFriction = sFric;
        }

        private void StepDiscreteSteeringFilter(float rawSteerInput, bool isHandbrakeActive, float dt)
        {
            MM2CarSimConfig cfg = ctx.Config;
            float speedMs = ctx.Rigidbody.linearVelocity.magnitude;
            float speedRange = Mathf.Max(1f, cfg.SpeedBaseHi - cfg.SpeedBaseLow);
            float tSpeed = Mathf.Clamp01((speedMs - cfg.SpeedBaseLow) / speedRange);

            float deltaOut = Mathf.Lerp(3.1f, 2.0f, tSpeed);
            if (isHandbrakeActive) deltaOut *= 1.75f;
            float deltaIn = Mathf.Max(5.5f, Mathf.Lerp(cfg.DiscreteSteeringDeltaInLo, cfg.DiscreteSteeringDeltaInHi, tSpeed));
            const float filterExp = 1.05f;

            bool sameDirection = (rawSteerInput * discreteSteerState) > 0f || Mathf.Abs(discreteSteerState) < 0.001f;
            bool isTurningOutward = sameDirection && Mathf.Abs(rawSteerInput) >= Mathf.Abs(discreteSteerState) && Mathf.Abs(rawSteerInput) > 0.01f;

            if (isTurningOutward && Mathf.Abs(discreteSteerState) < 0.10f)
            {
                discreteSteerState = Mathf.Sign(rawSteerInput) * 0.10f;
            }

            float rate = isTurningOutward ? deltaOut : deltaIn;
            discreteSteerState = Mathf.MoveTowards(discreteSteerState, rawSteerInput, rate * dt);

            float absS = Mathf.Abs(discreteSteerState);
            currentSteer = (absS > 1e-4f)
                ? (Mathf.Sign(discreteSteerState) * Mathf.Pow(absS, filterExp))
                : 0f;
        }

        private float CalcSSSFactor(float speedMs)
        {
            MM2CarSimConfig cfg = ctx.Config;
            if (cfg.SSSThreshold <= 0.001f)
                return 1.0f;

            if (speedMs < cfg.SSSThreshold)
            {
                return 1.0f + (cfg.SSSValue - 1.0f) * (speedMs / cfg.SSSThreshold);
            }
            return cfg.SSSValue;
        }

        private void StepMM2Physics(in VehiclePhysicsInput input, float forwardSpeed, float speedMph, float dt)
        {
            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;
            MM2CarSimConfig cfg = ctx.Config;

            Vector3 vel = rb.linearVelocity;
            float absForwardSpeed = Mathf.Abs(forwardSpeed);

            float sssFactor = CalcSSSFactor(absForwardSpeed);
            float steeredInput = currentSteer * sssFactor;

            bool wantsReverse = (forwardSpeed < -0.6f && input.Throttle < -0.05f) ||
                                (Mathf.Abs(forwardSpeed) <= 0.6f && input.Throttle < -0.05f);
            bool wantsBrake = (forwardSpeed > 0.6f && input.Throttle < -0.05f) ||
                              (forwardSpeed < -0.6f && input.Throttle > 0.05f);

            float engineThrottle = 0f;
            float pedalBrake = 0f;
            if (wantsBrake)
            {
                pedalBrake = Mathf.Abs(input.Throttle);
            }
            else if (wantsReverse)
            {
                simTrans.SetCurrentGear(0);
                engineThrottle = Mathf.Abs(input.Throttle);
            }
            else
            {
                if (simTrans.CurrentGear <= 1 && (forwardSpeed >= -0.25f || input.Throttle > 0.05f))
                {
                    simTrans.SetCurrentGear(2);
                }
                engineThrottle = Mathf.Max(0f, input.Throttle);
            }

            float rawHandbrake = input.Handbrake ? 1.0f : 0f;
            float frontHandbrake = rawHandbrake < 0f ? -rawHandbrake : 0f;
            float rearHandbrake = Mathf.Max(0f, rawHandbrake);

            float rearBrake = pedalBrake;
            if (pedalBrake > 0.95f && engineThrottle > 0.95f && absForwardSpeed < 1.0f)
            {
                rearBrake = 0f;
            }

            float rlHandbrakeScale = (currentSteer <= 0f) ? (1.0f - currentSteer) : 1.0f;
            float rrHandbrakeScale = (currentSteer > 0f) ? (1.0f + currentSteer) : 1.0f;

            simWheels[0].SetInputs(steeredInput, pedalBrake, frontHandbrake);
            simWheels[1].SetInputs(steeredInput, pedalBrake, frontHandbrake);
            simWheels[2].SetInputs(-steeredInput, rearBrake, rearHandbrake * rlHandbrakeScale);
            simWheels[3].SetInputs(-steeredInput, rearBrake, rearHandbrake * rrHandbrakeScale);

            int groundedCount = 0;
            for (int i = 0; i < 4; i++)
            {
                WheelCollider col = ctx.WheelColliders[i];
                MM2Wheel sw = simWheels[i];
                if (col == null)
                {
                    sw.IsGrounded = false;
                    continue;
                }

                if (col.GetGroundHit(out WheelHit hit))
                {
                    sw.IsGrounded = true;
                    groundedCount++;

                    float liveForce = Mathf.Clamp(hit.force * (MM2Wheel.GravityMagnitude / 9.81f), 0f, sw.RestNormalLoad * 2.5f);
                    float normalLoad = Mathf.Lerp(sw.RestNormalLoad, liveForce, 0.35f);

                    Vector3 hubWorldPos = col.transform.position;
                    Vector3 hubVel = rb.GetPointVelocity(hubWorldPos);
                    Quaternion steerRot = Quaternion.AngleAxis(sw.SteerAngleRad * Mathf.Rad2Deg, tf.up);
                    Vector3 wheelRightWorld = steerRot * tf.right;

                    sw.ComputeTireForce(hubVel, hit.normal, wheelRightWorld, normalLoad, cfg.CarFrictionHandling, dt);
                }
                else
                {
                    sw.IsGrounded = false;
                    sw.ComputeTireForce(Vector3.zero, Vector3.up, tf.right, 0f, 1f, dt);
                }
            }

            float driveRadius = Mathf.Max(0.2f, (cfg.DrivetrainType == 1) ? simWheels[0].Radius : simWheels[2].Radius);
            float roadWheelAngVel = forwardSpeed / driveRadius;
            if (groundedCount > 0)
            {
                poweredDrivetrain.AxleAngVel = roadWheelAngVel;
                freeDrivetrain.AxleAngVel = roadWheelAngVel;
            }

            simTrans.Update(speedMph, engineThrottle, groundedCount, dt);
            poweredDrivetrain.Update(simEngine, simTrans, engineThrottle, dt);
            freeDrivetrain.Update(null, null, 0f, dt);

            if (groundedCount > 0)
            {
                float gearRatio = Mathf.Abs(simTrans.GetCurrentGearRatio());
                if (gearRatio > 0.001f)
                {
                    float roadRps = Mathf.Abs(roadWheelAngVel) * gearRatio;
                    simEngine.CurrentRPM = Mathf.Clamp(roadRps * 9.549296f, simEngine.IdleRPM, simEngine.MaxRPM);
                    simEngine.CurrentRPS = simEngine.CurrentRPM * 0.104719758f;
                }
            }

            MM2Aero.ComputeAeroForcesAndTorques(
                cfg,
                tf,
                vel,
                rb.angularVelocity,
                out Vector3 aeroForce,
                out Vector3 aeroAngularAccel);

            if (aeroForce.sqrMagnitude > 0.01f)
            {
                rb.AddForce(aeroForce, ForceMode.Force);
            }
            if (aeroAngularAccel.sqrMagnitude > 0.001f)
            {
                rb.AddTorque(aeroAngularAccel * 0.25f, ForceMode.Acceleration);
            }

            Vector3 gyroAngularAccel = MM2Gyro.ComputeGyroTorque(
                cfg,
                tf,
                steeredInput,
                currentSteer,
                pedalBrake,
                input.Handbrake,
                roadWheelAngVel,
                groundedCount);

            if (gyroAngularAccel.sqrMagnitude > 0.001f)
            {
                rb.AddTorque(gyroAngularAccel, ForceMode.Acceleration);
            }
        }

        private void ApplySteering(float rawSteerInput, bool isHandbrakeActive, float speedMph, float dt)
        {
            if (FL == null || FR == null) return;

            float speedFactor = Mathf.Clamp01((speedMph - 16f) / 28f);
            float steerSlide = Mathf.SmoothStep(0.35f, 0.95f, Mathf.Abs(currentSteer)) * speedFactor;

            if (Mathf.Abs(currentSteer) > 0.72f && speedMph > 16f && (rawSteerInput * currentSteer) > 0f)
            {
                sustainedTurnDrift = Mathf.MoveTowards(sustainedTurnDrift, speedFactor, dt * 1.15f);
            }
            else
            {
                sustainedTurnDrift = Mathf.MoveTowards(sustainedTurnDrift, 0f, dt * 2.8f);
            }

            if (isHandbrakeActive && Mathf.Abs(currentSteer) > 0.20f && speedMph > 10f)
            {
                fullLockDriftFactor = 1.0f;
            }
            else
            {
                fullLockDriftFactor = Mathf.Clamp01(steerSlide * 0.70f + sustainedTurnDrift * 0.30f);
            }

            float speedMs = speedMph * 0.44704f;
            float steerReduction = Mathf.Max(
                ctx.HighSpeedSteerReduction,
                1.0f / (1.0f + 0.036f * Mathf.Max(0f, speedMs - 10.0f)));
            if (isHandbrakeActive)
            {
                steerReduction = Mathf.Max(steerReduction, 0.80f);
            }

            float flAckermannDeg = simWheels[0].SteerAngleRad * Mathf.Rad2Deg * steerReduction;
            float frAckermannDeg = simWheels[1].SteerAngleRad * Mathf.Rad2Deg * steerReduction;

            FL.steerAngle = Mathf.Clamp(flAckermannDeg, -ctx.MaxSteerAngle, ctx.MaxSteerAngle);
            FR.steerAngle = Mathf.Clamp(frAckermannDeg, -ctx.MaxSteerAngle, ctx.MaxSteerAngle);
        }

        private void ApplyDriveAndBrakes(in VehiclePhysicsInput input, float speedMph, float dt)
        {
            if (RL == null || RR == null) return;

            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;
            MM2CarSimConfig cfg = ctx.Config;

            int groundedWheels = CountGroundedWheels();
            bool isGrounded = groundedWheels >= 1;
            Vector3 vel = rb.linearVelocity;
            Vector3 horizVel = new Vector3(vel.x, 0f, vel.z);
            float horizSpeed = horizVel.magnitude;

            if (input.Handbrake)
            {
                SetDriveTorque(0f);

                bool isSteeringHandbrake = Mathf.Abs(input.RawSteer) > 0.10f && horizSpeed > 1.2f;
                bool isReverseSpin = handbrakeEntryMoveSign < 0f || (handbrakeEntryMoveSign == 0f && Vector3.Dot(vel, tf.forward) < -0.8f);
                Vector3 fwdHoriz = new Vector3(tf.forward.x, 0f, tf.forward.z).normalized;
                float spunDeg = handbrakeEntryForward.sqrMagnitude > 0.5f ? Vector3.Angle(handbrakeEntryForward, fwdHoriz) : 0f;

                float rearHbBrake = (isSteeringHandbrake && (isReverseSpin || spunDeg > 60f))
                    ? 0f
                    : Mathf.Max(ctx.BrakeTorque * 1.5f, simWheels[2].CurrentBrakeTorque);
                RL.brakeTorque = rearHbBrake;
                RR.brakeTorque = rearHbBrake;

                float frontHbBrake = isSteeringHandbrake ? 0f : (ctx.BrakeTorque * 0.35f);
                if (FL != null) FL.brakeTorque = frontHbBrake;
                if (FR != null) FR.brakeTorque = frontHbBrake;

                if (isSteeringHandbrake)
                {
                    SetRearWheelStiffness(0.18f);
                    if (isReverseSpin)
                    {
                        SetFrontWheelStiffness(0.20f);
                    }
                    else
                    {
                        float frontSpinStiff = Mathf.Lerp(ctx.FrontSidewaysGripStiffness, 0.20f, Mathf.InverseLerp(25f, 65f, spunDeg));
                        SetFrontWheelStiffness(frontSpinStiff);
                    }
                }
                else
                {
                    SetRearWheelStiffness(ctx.HandbrakeDriftStiffness);
                    SetFrontWheelStiffness(ctx.FrontSidewaysGripStiffness);
                }

                if (isGrounded && horizSpeed > 0.25f)
                {
                    if (!isSteeringHandbrake)
                    {
                        rb.AddForce((-horizVel / horizSpeed) * ctx.HandbrakeDecelAssist, ForceMode.Acceleration);
                    }
                }
                else if (isGrounded && horizSpeed <= 0.25f)
                {
                    rb.linearVelocity = new Vector3(0f, vel.y, 0f);
                }
            }
            else
            {
                float dynamicRearStiff = Mathf.Lerp(ctx.RearSidewaysGripStiffness, ctx.RearSidewaysGripStiffness * 0.50f, fullLockDriftFactor);
                SetRearWheelStiffness(dynamicRearStiff);
                SetFrontWheelStiffness(ctx.FrontSidewaysGripStiffness);

                float forwardSpeed = Vector3.Dot(vel, tf.forward);
                bool hasThrottleInput = Mathf.Abs(input.Throttle) > 0.05f;
                bool isBraking = (forwardSpeed > 0.8f && input.Throttle < -0.05f) ||
                                 (forwardSpeed < -0.8f && input.Throttle > 0.05f);

                if (isBraking)
                {
                    SetDriveTorque(0f);

                    float flBrake = Mathf.Max(ctx.BrakeTorque * 1.1f, simWheels[0].CurrentBrakeTorque);
                    float frBrake = Mathf.Max(ctx.BrakeTorque * 1.1f, simWheels[1].CurrentBrakeTorque);
                    float rlBrake = Mathf.Max(ctx.BrakeTorque * 0.95f, simWheels[2].CurrentBrakeTorque);
                    float rrBrake = Mathf.Max(ctx.BrakeTorque * 0.95f, simWheels[3].CurrentBrakeTorque);

                    if (FL != null) FL.brakeTorque = flBrake;
                    if (FR != null) FR.brakeTorque = frBrake;
                    RL.brakeTorque = rlBrake;
                    RR.brakeTorque = rrBrake;

                    float avgStaticFric = 0.5f * (cfg.WheelFront.StaticFric + cfg.WheelBack.StaticFric);
                    float avgBrakeCoef = 0.5f * (cfg.WheelFront.BrakeCoef + cfg.WheelBack.BrakeCoef);
                    float mm2BrakeDecel = MM2Wheel.GravityMagnitude * avgStaticFric * avgBrakeCoef * cfg.DrivetrainBrakeDynamicCoef * 0.72f;
                    float targetBrakeDecel = Mathf.Max(ctx.BrakeDecelAssist, mm2BrakeDecel) * cachedWeatherFriction;

                    if (isGrounded && horizSpeed > 0.4f)
                    {
                        rb.AddForce((-horizVel / horizSpeed) * targetBrakeDecel, ForceMode.Acceleration);
                    }
                    else if (isGrounded && horizSpeed <= 0.4f)
                    {
                        rb.linearVelocity = new Vector3(0f, vel.y, 0f);
                    }
                }
                else if (!hasThrottleInput)
                {
                    SetDriveTorque(0f);

                    float engineZeroTorque = Mathf.Abs(simEngine.CalcTorqueAtZeroThrottle(simEngine.CurrentRPM));
                    float gearRatio = Mathf.Abs(simTrans.GetCurrentGearRatio());
                    float simEngineBrakeTorque = engineZeroTorque * gearRatio * 0.5f;
                    float appliedCoastTorque = Mathf.Max(ctx.CoastBrakeTorque, simEngineBrakeTorque);

                    if (FL != null) FL.brakeTorque = appliedCoastTorque;
                    if (FR != null) FR.brakeTorque = appliedCoastTorque;
                    RL.brakeTorque = appliedCoastTorque;
                    RR.brakeTorque = appliedCoastTorque;

                    if (isGrounded)
                    {
                        if (horizSpeed > 0.35f)
                        {
                            float engineBrakeDecel = (simEngineBrakeTorque / Mathf.Max(0.2f, simWheels[2].Radius)) / Mathf.Max(500f, ctx.VehicleMassKg);
                            float totalCoastDecel = Mathf.Max(ctx.CoastDeceleration, engineBrakeDecel) + (horizSpeed * ctx.CoastLinearDrag);
                            float maxStepDecel = horizSpeed / dt;
                            float appliedDecel = Mathf.Min(totalCoastDecel, maxStepDecel);
                            rb.AddForce((-horizVel / horizSpeed) * appliedDecel, ForceMode.Acceleration);
                        }
                        else
                        {
                            rb.linearVelocity = new Vector3(0f, vel.y, 0f);
                        }
                    }
                }
                else
                {
                    if (FL != null) FL.brakeTorque = 0f;
                    if (FR != null) FR.brakeTorque = 0f;
                    RL.brakeTorque = 0f;
                    RR.brakeTorque = 0f;

                    float driveRadius = Mathf.Max(0.2f, (cfg.DrivetrainType == 1) ? simWheels[0].Radius : simWheels[2].Radius);
                    float wheelAngSpeed = Mathf.Abs(forwardSpeed) / driveRadius;
                    float dampingCancelTorque = Mathf.Sign(input.Throttle) * Mathf.Max(25f, 0.8f * wheelAngSpeed);
                    SetDriveTorque(dampingCancelTorque);

                    bool canApplyDrive = isGrounded || (vel.y < 1.2f && tf.forward.y < 0.08f && Mathf.Abs(vel.y) < 3.5f);
                    if (canApplyDrive)
                    {
                        float tractionScale = isGrounded ? 1.0f : 0.55f;
                        if (input.Damage01 > 0.70f)
                        {
                            float dmgLoss = Mathf.InverseLerp(0.70f, 1.0f, input.Damage01);
                            tractionScale *= Mathf.Lerp(1.0f, 0.78f, dmgLoss);
                        }

                        float driveAccel = MM2Drivetrain.ComputeStepDriveAcceleration(
                            cfg,
                            simEngine,
                            simTrans,
                            forwardSpeed,
                            Mathf.Abs(input.Throttle),
                            driveRadius) * tractionScale;

                        if (isGrounded && input.Throttle > 0.05f)
                        {
                            float pitchSlope = tf.forward.y;
                            if (pitchSlope < -0.02f) driveAccel += (-pitchSlope) * 3.5f;
                            else if (pitchSlope > 0.015f) driveAccel += pitchSlope * 4.5f;
                        }

                        float maxReverseMph = Mathf.Max(
                            34f,
                            simTrans.ReverseMph * Mathf.Clamp(simEngine.MaxRPM / Mathf.Max(1000f, simEngine.OptRPM), 1.25f, 1.55f));
                        if (input.Throttle > 0f && speedMph >= ctx.MaxSpeedMph)
                        {
                            driveAccel = Mathf.Min(0f, driveAccel);
                        }
                        else if (input.Throttle < 0f && speedMph >= maxReverseMph)
                        {
                            driveAccel = Mathf.Max(0f, driveAccel);
                        }

                        Vector3 driveDir = tf.forward;
                        float maxUpwardDriveY = isGrounded ? 0.22f : 0.0f;
                        driveDir.y = Mathf.Clamp(driveDir.y, -0.35f, maxUpwardDriveY);
                        if (driveDir.sqrMagnitude > 0.001f)
                        {
                            driveDir.Normalize();
                            rb.AddForce(driveDir * driveAccel, ForceMode.Acceleration);
                        }
                    }
                }
            }
        }

        private void StepCurbClimbAssist(float throttle)
        {
            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;

            Vector3 vel = rb.linearVelocity;
            Vector3 horizVel = new Vector3(vel.x, 0f, vel.z);
            float horizSpeed = horizVel.magnitude;
            bool hasThrottle = Mathf.Abs(throttle) > 0.05f;
            if (!hasThrottle && horizSpeed < 0.8f) return;

            Vector3 moveDir;
            if (horizSpeed > 1.2f)
            {
                moveDir = horizVel / horizSpeed;
            }
            else
            {
                moveDir = (throttle >= 0f) ? tf.forward : -tf.forward;
                moveDir.y = 0f;
                if (moveDir.sqrMagnitude < 0.001f) return;
                moveDir.Normalize();
            }

            int curbHits = 0;
            for (int i = 0; i < 4; i++)
            {
                WheelCollider col = ctx.WheelColliders[i];
                if (col == null) continue;

                float radius = Mathf.Max(0.22f, col.radius);
                Vector3 hubPos = col.transform.position;
                Vector3 tireBottom = hubPos - tf.up * radius;

                Vector3 lowOrigin = tireBottom + Vector3.up * 0.09f;
                Vector3 highOrigin = tireBottom + Vector3.up * 0.36f;
                float probeDist = radius + 0.28f;

                if (Physics.Raycast(lowOrigin, moveDir, out RaycastHit lowHit, probeDist, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                {
                    if (lowHit.transform.root == tf.root) continue;

                    bool highBlocked = Physics.Raycast(highOrigin, moveDir, probeDist + 0.08f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                    if (!highBlocked && lowHit.normal.y < 0.45f)
                    {
                        curbHits++;
                        if (vel.y < 2.2f)
                        {
                            rb.AddForceAtPosition(Vector3.up * (ctx.VehicleMassKg * 2.8f), hubPos, ForceMode.Force);
                        }
                    }
                }
            }

            if (curbHits > 0 && hasThrottle && horizSpeed < 12f)
            {
                rb.AddForce(moveDir * 3.2f, ForceMode.Acceleration);
            }
        }

        private void SetDriveTorque(float torque)
        {
            int dtType = ctx.Config.DrivetrainType;
            if (dtType == 1)
            {
                if (FL != null) FL.motorTorque = torque;
                if (FR != null) FR.motorTorque = torque;
                if (RL != null) RL.motorTorque = 0f;
                if (RR != null) RR.motorTorque = 0f;
            }
            else if (dtType == 2)
            {
                float halfTorque = torque * 0.55f;
                if (FL != null) FL.motorTorque = halfTorque;
                if (FR != null) FR.motorTorque = halfTorque;
                if (RL != null) RL.motorTorque = halfTorque;
                if (RR != null) RR.motorTorque = halfTorque;
            }
            else
            {
                if (FL != null) FL.motorTorque = 0f;
                if (FR != null) FR.motorTorque = 0f;
                if (RL != null) RL.motorTorque = torque;
                if (RR != null) RR.motorTorque = torque;
            }
        }

        private void ApplyCorneringGripAssist(float rawSteerInput, bool isHandbrakeActive, float dt)
        {
            if (!isHandbrakeActive)
            {
                handbrakeEntryMoveSign = 0f;
                handbrakeSpinSign = 0f;
                handbrakeEntryForward = Vector3.zero;
            }

            int groundedCount = CountGroundedWheels();
            if (groundedCount < 2) return;

            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;
            MM2CarSimConfig cfg = ctx.Config;

            Vector3 vel = rb.linearVelocity;
            Vector3 horizVel = new Vector3(vel.x, 0f, vel.z);
            float horizSpeed = horizVel.magnitude;
            if (horizSpeed < 0.5f)
            {
                handbrakeEntryMoveSign = 0f;
                handbrakeSpinSign = 0f;
                handbrakeEntryForward = Vector3.zero;
                return;
            }

            Vector3 fwd = tf.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 0.001f) return;
            fwd.Normalize();

            Vector3 right = tf.right;
            right.y = 0f;
            right.Normalize();

            float forwardVel = Vector3.Dot(horizVel, fwd);
            float lateralVel = Vector3.Dot(horizVel, right);

            float fricScale = Mathf.Clamp((cfg.WheelFront.StaticFric + cfg.WheelBack.StaticFric) / 6.0f, 0.85f, 1.25f) *
                              cachedWeatherFriction;

            bool isSteeringHb = isHandbrakeActive && Mathf.Abs(rawSteerInput) > 0.08f && horizSpeed > 1.2f;
            float baseGrip = isHandbrakeActive
                ? (isSteeringHb ? (ctx.LateralGripAssist * 0.03f) : (ctx.LateralGripAssist * 0.15f))
                : Mathf.Lerp(ctx.LateralGripAssist, ctx.LateralGripAssist * 0.18f, fullLockDriftFactor);
            float gripRate = baseGrip * fricScale;
            float maxLatCorrection = Mathf.Abs(lateralVel) / dt;
            float latAccel = Mathf.Clamp(-lateralVel * gripRate, -maxLatCorrection, maxLatCorrection);
            rb.AddForce(right * latAccel, ForceMode.Acceleration);

            float absLatVel = Mathf.Abs(lateralVel);
            if (!isHandbrakeActive && absLatVel > 1.5f && horizSpeed > 4.0f)
            {
                float scrubDecel = Mathf.Clamp((absLatVel - 1.5f) * 0.35f, 0f, 4.5f) * fricScale;
                rb.AddForce((-horizVel / horizSpeed) * scrubDecel, ForceMode.Acceleration);
            }

            float absSteer = Mathf.Abs(currentSteer);
            if (isHandbrakeActive && horizSpeed > 1.2f)
            {
                if (handbrakeEntryMoveSign == 0f)
                {
                    handbrakeEntryMoveSign = (forwardVel < -0.8f) ? -1f : 1f;
                    handbrakeEntryForward = fwd;
                    handbrakeSpinSign = (Mathf.Abs(rawSteerInput) > 0.08f)
                        ? (Mathf.Sign(rawSteerInput) * handbrakeEntryMoveSign)
                        : 0f;
                }

                float spunAngleDeg = (handbrakeEntryForward.sqrMagnitude > 0.5f)
                    ? Vector3.Angle(handbrakeEntryForward, fwd)
                    : 0f;

                if (Mathf.Abs(rawSteerInput) > 0.08f && (handbrakeSpinSign == 0f || spunAngleDeg < 55f))
                {
                    handbrakeSpinSign = Mathf.Sign(rawSteerInput) * handbrakeEntryMoveSign;
                }

                float currentYawRad = Vector3.Dot(rb.angularVelocity, Vector3.up);
                if (Mathf.Abs(rawSteerInput) > 0.08f && handbrakeSpinSign != 0f)
                {
                    bool isReverseJTurn = handbrakeEntryMoveSign < 0f;
                    float speedYawScale = isReverseJTurn
                        ? Mathf.Clamp01((horizSpeed - 1.0f) / 5.0f)
                        : Mathf.Clamp01((horizSpeed - 0.8f) / 4.2f);
                    float maxSpinYawRad = isReverseJTurn
                        ? Mathf.Lerp(2.90f, 3.85f, absSteer)
                        : Mathf.Lerp(2.75f, 3.70f, absSteer);

                    float spinCompletionFactor = 1.0f - Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(152f, 178f, spunAngleDeg));
                    float targetHbYawRad = handbrakeSpinSign * maxSpinYawRad * speedYawScale * spinCompletionFactor;
                    float hbYawGain = isReverseJTurn ? 14.0f : 13.5f;
                    float maxHbYawAccel = isReverseJTurn ? 18.0f : 17.5f;
                    float hbYawAccel = Mathf.Clamp((targetHbYawRad - currentYawRad) * hbYawGain, -maxHbYawAccel, maxHbYawAccel);
                    rb.AddTorque(Vector3.up * hbYawAccel, ForceMode.Acceleration);
                }
                else
                {
                    rb.AddTorque(Vector3.up * (-currentYawRad * 7.5f), ForceMode.Acceleration);
                }

                float slideRatio = Mathf.Clamp01(absLatVel / Mathf.Max(2.0f, horizSpeed));
                if (handbrakeEntryMoveSign < 0f)
                {
                    float revDrag = 2.0f * fricScale;
                    rb.AddForce((-horizVel / horizSpeed) * revDrag, ForceMode.Acceleration);

                    if (spunAngleDeg > 105f)
                    {
                        if (simTrans.CurrentGear <= 1) simTrans.SetCurrentGear(2);
                        if (absLatVel > 0.8f)
                        {
                            rb.AddForce(right * (-lateralVel * 2.5f * fricScale), ForceMode.Acceleration);
                        }
                        float targetExitForwardMs = Mathf.Min(11.5f, horizSpeed * 0.88f);
                        if (forwardVel < targetExitForwardMs)
                        {
                            float forwardRedirect = Mathf.Clamp((targetExitForwardMs - forwardVel) * 3.0f, 0f, absLatVel * 1.1f + 3.5f) * fricScale;
                            rb.AddForce(fwd * forwardRedirect, ForceMode.Acceleration);
                        }
                    }
                }
                else
                {
                    float broadsideDrag = Mathf.Lerp(3.2f, 6.8f, slideRatio) * fricScale;
                    rb.AddForce((-horizVel / horizSpeed) * broadsideDrag, ForceMode.Acceleration);

                    if (spunAngleDeg < 80f)
                    {
                        if (absLatVel > 1.5f)
                        {
                            rb.AddForce(right * (-lateralVel * 0.85f * fricScale), ForceMode.Acceleration);
                        }

                        if (Mathf.Abs(rawSteerInput) > 0.08f && absLatVel > 2.2f && forwardVel > 0f)
                        {
                            float targetExitForwardMs = Mathf.Min(9.8f, horizSpeed * 0.75f);
                            if (forwardVel < targetExitForwardMs)
                            {
                                float forwardRedirect = Mathf.Clamp((targetExitForwardMs - forwardVel) * 1.8f, 0f, absLatVel * 0.75f) * fricScale;
                                rb.AddForce(fwd * forwardRedirect, ForceMode.Acceleration);
                            }
                        }
                    }
                }
            }
            else
            {
                handbrakeEntryMoveSign = 0f;
                handbrakeSpinSign = 0f;
                handbrakeEntryForward = Vector3.zero;

                if (horizSpeed > 2.0f)
                {
                    float moveSign = (forwardVel >= -0.5f) ? 1f : -1f;
                    Vector3 targetDir = fwd * moveSign;
                    float signedSlipDeg = Vector3.SignedAngle(horizVel, targetDir, Vector3.up);

                    if (absSteer > 0.02f)
                    {
                        float speedAtten = 1.0f / (1.0f + 0.025f * Mathf.Max(0f, horizSpeed - 12.0f));
                        float lateTurnOversteer = 1.0f + 0.45f * fullLockDriftFactor;
                        float turnYawAccel = currentSteer * moveSign * ctx.SteerYawAssist * fricScale * speedAtten * lateTurnOversteer;
                        rb.AddTorque(Vector3.up * turnYawAccel, ForceMode.Acceleration);
                    }

                    if (Mathf.Abs(signedSlipDeg) > 32f && moveSign > 0f)
                    {
                        float excessSlipDeg = signedSlipDeg - Mathf.Sign(signedSlipDeg) * 32f;
                        float restoreYawAccel = Mathf.Clamp(-excessSlipDeg * 0.065f, -2.8f, 2.8f);
                        rb.AddTorque(Vector3.up * restoreYawAccel, ForceMode.Acceleration);
                    }
                }
            }
        }

        private int CountGroundedWheels()
        {
            int count = 0;
            if (FL != null && FL.isGrounded) count++;
            if (FR != null && FR.isGrounded) count++;
            if (RL != null && RL.isGrounded) count++;
            if (RR != null && RR.isGrounded) count++;
            return count;
        }

        private void SetFrontWheelStiffness(float stiffness)
        {
            if (FL == null || FR == null) return;
            var curve = FL.sidewaysFriction;
            curve.stiffness = stiffness * cachedWeatherFriction;
            FL.sidewaysFriction = curve;
            FR.sidewaysFriction = curve;
        }

        private void SetRearWheelStiffness(float stiffness)
        {
            if (RL == null || RR == null) return;
            var curve = RL.sidewaysFriction;
            curve.stiffness = stiffness * cachedWeatherFriction;
            RL.sidewaysFriction = curve;
            RR.sidewaysFriction = curve;
        }

        private void ApplyAntiRollBars()
        {
            MM2CarSimConfig cfg = ctx.Config;
            float frontStiff = Mathf.Clamp(ctx.AntiRollForce + cfg.AxleFrontTorqueCoef * 500f, 3500f, 8000f);
            float rearStiff = Mathf.Clamp(ctx.AntiRollForce + cfg.AxleBackTorqueCoef * 500f, 3500f, 8000f);
            ApplyAntiRollForAxle(FL, FR, frontStiff);
            ApplyAntiRollForAxle(RL, RR, rearStiff);
        }

        private void ApplyAntiRollForAxle(WheelCollider wl, WheelCollider wr, float axleAntiRollForce)
        {
            if (wl == null || wr == null) return;

            float travelL = 1.0f;
            float travelR = 1.0f;
            float suspDistL = Mathf.Max(0.08f, wl.suspensionDistance);
            float suspDistR = Mathf.Max(0.08f, wr.suspensionDistance);

            bool groundedL = wl.GetGroundHit(out WheelHit hit);
            if (groundedL)
                travelL = Mathf.Clamp01((-wl.transform.InverseTransformPoint(hit.point).y - wl.radius) / suspDistL);

            bool groundedR = wr.GetGroundHit(out hit);
            if (groundedR)
                travelR = Mathf.Clamp01((-wr.transform.InverseTransformPoint(hit.point).y - wr.radius) / suspDistR);

            float antiRollDelta = (travelL - travelR) * axleAntiRollForce;

            if (groundedL)
                ctx.Rigidbody.AddForceAtPosition(wl.transform.up * -antiRollDelta, wl.transform.position);
            if (groundedR)
                ctx.Rigidbody.AddForceAtPosition(wr.transform.up * antiRollDelta, wr.transform.position);
        }

        private void ApplyDownforce(bool isWaterSinking)
        {
            Rigidbody rb = ctx.Rigidbody;
            Vector3 vel = rb.linearVelocity;
            float speedSqr = Mathf.Min(vel.sqrMagnitude, 6400f);
            rb.AddForce(-ctx.Transform.up * ctx.Downforce * (speedSqr / 100f));

            if (!isWaterSinking && rb.useGravity && CountGroundedWheels() == 0)
            {
                float extraGravity = 4.6f;
                if (vel.y > 2.0f)
                {
                    extraGravity += Mathf.Min((vel.y - 2.0f) * 0.45f, 3.2f);
                }
                rb.AddForce(Vector3.down * extraGravity, ForceMode.Acceleration);
            }
        }

        private static void SyncWheelPose(WheelCollider col, Transform meshTrans)
        {
            if (col == null || meshTrans == null) return;
            col.GetWorldPose(out Vector3 pos, out Quaternion rot);
            meshTrans.position = pos;
            meshTrans.rotation = rot;
        }
    }
}
