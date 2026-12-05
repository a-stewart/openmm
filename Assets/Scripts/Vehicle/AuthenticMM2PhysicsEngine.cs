using System;
using UnityEngine;

namespace MM2.Vehicle
{
    /// <summary>
    /// Authentic Midtown Madness 2 / Angel Game Engine vehicle physics backend implementing
    /// <see cref="IVehiclePhysicsEngine"/>.
    ///
    /// Adapted for Unity 6 / Open Madness from the MIT-licensed mmclone_v2 vehicle physics port
    /// (Copyright (c) 2026 Dummiesman):
    ///   Repository: https://github.com/Dummiesman/mmclone_v2/tree/658143e4f16cd47caff80c9e5f1094458cfec04b
    ///   Upstream files (revision 658143e4f16cd47caff80c9e5f1094458cfec04b):
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehCarSim.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehWheel.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehDrivetrain.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehEngine.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehTransmission.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehAero.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehAxle.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehGyro.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehStuck.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/PhInertialCS.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Math/Mat3x3.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Input/InputFilters.cs
    ///     - https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Game/MMGamePlayer.cs
    ///
    /// Runs at AGE's native 2G gravity (-19.6 m/s^2) per-vehicle so world bangers/traffic at -9.81 m/s^2 are unaffected.
    /// See THIRD_PARTY_NOTICES.md for the full MIT license text.
    /// </summary>
    public sealed class AuthenticMM2PhysicsEngine : IVehiclePhysicsEngine
    {
        private const float AuthenticGravityY = -19.6f;
        private const float MetricFactor = 2.23693629f; // m/s -> mph
        private const float InputDeadzone = 0.01f;
        private const float AutoReverseSpeedMph = 4.0f;
        private const float AutoReverseThreshold = 0.10f;

        public VehiclePhysicsEngineType EngineType => VehiclePhysicsEngineType.AuthenticMM2;
        public string DisplayName => "Authentic MM2 (AGE)";
        public VehiclePhysicsTelemetry Telemetry => telemetry;

        private VehiclePhysicsContext ctx;
        private VehiclePhysicsTelemetry telemetry;

        private AuthenticInertialCS inertialCS;
        private readonly AuthenticWheel[] wheels =
        {
            new AuthenticWheel(),
            new AuthenticWheel(),
            new AuthenticWheel(),
            new AuthenticWheel()
        };
        private readonly AuthenticEngine engine = new AuthenticEngine();
        private readonly AuthenticTransmission transmission = new AuthenticTransmission();
        private readonly AuthenticDrivetrain primaryDrivetrain = new AuthenticDrivetrain();
        private readonly AuthenticDrivetrain freetrainLeft = new AuthenticDrivetrain();
        private readonly AuthenticDrivetrain freetrainRight = new AuthenticDrivetrain();
        private readonly AuthenticAero aero = new AuthenticAero();
        private readonly AuthenticAxle axleFront = new AuthenticAxle();
        private readonly AuthenticAxle axleRear = new AuthenticAxle();
        private readonly AuthenticGyro gyro = new AuthenticGyro();
        private readonly AuthenticStuck stuck = new AuthenticStuck();
        private readonly AuthenticDiscreteSteerFilter steerFilter = new AuthenticDiscreteSteerFilter();

        private float speedMs;
        private float speedMph;
        private float steeringInput;
        private float brakeInput;
        private float handBrakeInput;
        private bool isAutoReversing;
        private bool waitForReverseRelease;
        private float weatherFriction = 1f;
        private int drivetrainType;
        private float sssThreshold;
        private float sssValue = 1f;
        private float carFrictionHandling = 1f;
        private float carMass = 1500f;
        private Vector3 rawCenterOfGravity;
        private float savedMaxAngularVelocity = 50f;
        private float savedAngularDamping = 2.5f;

        public void Initialize(VehiclePhysicsContext context)
        {
            ctx = context;
            if (ctx == null || ctx.Rigidbody == null || ctx.Config == null) return;

            MM2CarSimConfig cfg = ctx.Config;
            cfg.EnsureValidDefaults();

            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;

            // Disable PhysX WheelColliders so they never fight the custom AGE raycast wheels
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

            float authoredMass = cfg.RawMass > 100f ? cfg.RawMass : (cfg.Mass > 100f ? cfg.Mass : ctx.VehicleMassKg);
            carMass = Mathf.Max(200f, authoredMass);
            rawCenterOfGravity = cfg.RawCenterOfGravity;
            drivetrainType = cfg.DrivetrainType;
            sssThreshold = cfg.SSSThreshold;
            sssValue = cfg.SSSValue;
            carFrictionHandling = cfg.CarFrictionHandling;

            savedMaxAngularVelocity = rb.maxAngularVelocity;
            savedAngularDamping = rb.angularDamping;

            rb.mass = carMass;
            rb.centerOfMass = -rawCenterOfGravity;
            rb.inertiaTensor = BoxInertia(carMass, cfg.InertiaBox);
            rb.inertiaTensorRotation = Quaternion.identity;
            rb.linearDamping = 0f;
            rb.angularDamping = 0f;
            rb.maxAngularVelocity = 7f;

            ConfigureChassisCollider(cfg);

            inertialCS = new AuthenticInertialCS(rb);

            // Configure wheels from MM2CarSimConfig & .mtx wheel mounts
            for (int i = 0; i < 4; i++)
            {
                bool isFront = i < 2;
                MM2WheelConfig wCfg = isFront ? cfg.WheelFront : cfg.WheelBack;
                VehicleWheelMount mount = ctx.WheelMounts[i];
                AuthenticWheel w = wheels[i];
                w.ICS = inertialCS;
                w.CarTransform = tf;
                w.Owner = this;
                w.Center = mount.LocalPosition;
                w.Radius = Mathf.Max(0.20f, mount.Radius > 0.05f ? mount.Radius : 0.35f);
                w.Width = Mathf.Max(0.16f, mount.Width > 0.05f ? mount.Width : (isFront ? cfg.WheelWidthFront : cfg.WheelWidthBack));
                w.ApplyConfig(wCfg);
            }

            // Configure engine
            engine.Owner = this;
            engine.Transmission = transmission;
            engine.PrimaryDrivetrain = primaryDrivetrain;
            engine.ApplyConfig(cfg);

            // Configure drivetrains
            primaryDrivetrain.Owner = this;
            freetrainLeft.Owner = this;
            freetrainRight.Owner = this;
            primaryDrivetrain.ApplyConfig(cfg.DrivetrainAngInertia, cfg.DrivetrainBrakeDynamicCoef, cfg.DrivetrainBrakeStaticCoef);
            freetrainLeft.ApplyConfig(cfg.FreetrainAngInertia, cfg.FreetrainBrakeDynamicCoef, cfg.FreetrainBrakeStaticCoef);
            freetrainRight.ApplyConfig(cfg.FreetrainAngInertia, cfg.FreetrainBrakeDynamicCoef, cfg.FreetrainBrakeStaticCoef);
            ConfigureDrivetrains();
            primaryDrivetrain.Attach(this, engine, transmission);

            // Configure transmission (must come after drivetrains so primary wheel radius is known)
            transmission.Init(this, engine, primaryDrivetrain);
            transmission.ApplyConfig(cfg);

            // Configure aero, axles, gyro, stuck, and discrete steering filter
            aero.Owner = this;
            aero.ApplyConfig(cfg);

            axleFront.ApplyConfig(cfg.AxleFrontTorqueCoef, cfg.AxleFrontDampCoef);
            axleRear.ApplyConfig(cfg.AxleBackTorqueCoef, cfg.AxleBackDampCoef);
            axleFront.Init(this, wheels[0], wheels[1]);
            axleRear.Init(this, wheels[2], wheels[3]);

            gyro.Init(this, cfg);
            stuck.Init(this, cfg);
            steerFilter.ApplyConfig(cfg);

            ComputeAllConstants();

            weatherFriction = MM2.Archive.MM2EnvironmentManager.GetEffectiveTireFrictionMultiplier(1.0f);
            ResetState();
        }

        public void Shutdown()
        {
            if (ctx != null && ctx.Rigidbody != null)
            {
                ctx.Rigidbody.maxAngularVelocity = savedMaxAngularVelocity;
                ctx.Rigidbody.angularDamping = savedAngularDamping;
                ctx.Rigidbody.ResetInertiaTensor();
            }
        }

        public void ResetState()
        {
            if (inertialCS != null)
            {
                inertialCS.NetPush = Vector3.zero;
                inertialCS.LastTotalAppliedPush = Vector3.zero;
                inertialCS.ClearContact();
            }

            engine.Reset();
            transmission.Reset();
            primaryDrivetrain.Reset();
            freetrainLeft.Reset();
            freetrainRight.Reset();
            axleFront.Reset();
            axleRear.Reset();
            gyro.Reset();
            stuck.Reset();
            steerFilter.Reset();

            for (int i = 0; i < 4; i++)
            {
                wheels[i].ResetLiveState();
            }

            steeringInput = 0f;
            brakeInput = 0f;
            handBrakeInput = 0f;
            speedMs = 0f;
            speedMph = 0f;
            isAutoReversing = false;
            waitForReverseRelease = false;
        }

        public void RefreshWeatherGrip(float newWeatherFriction)
        {
            // Authentic wheel model applies CarFrictionHandling per-wheel internally, so keep base weather scalar here.
            weatherFriction = Mathf.Clamp(newWeatherFriction, 0.25f, 1.25f);
        }

        public void OnVehicleCollision(Collision collision)
        {
            if (ctx == null || ctx.Rigidbody == null) return;
            stuck.Impact();
        }

        public void StepFixed(in VehiclePhysicsInput input, float dt)
        {
            if (ctx == null || ctx.Rigidbody == null || inertialCS == null) return;

            Rigidbody rb = ctx.Rigidbody;
            Transform tf = ctx.Transform;

            // Update weather friction from environment directly so CarFrictionHandling is applied once (authentically)
            weatherFriction = MM2.Archive.MM2EnvironmentManager.GetEffectiveTireFrictionMultiplier(1.0f);

            // Apply extra downward acceleration to reach MM2's native -19.6 m/s^2 gravity on this vehicle only
            if (rb.useGravity && !input.IsWaterSinking)
            {
                float extraGravityY = AuthenticGravityY - Physics.gravity.y;
                if (Mathf.Abs(extraGravityY) > 0.01f)
                {
                    rb.AddForce(new Vector3(0f, extraGravityY, 0f), ForceMode.Acceleration);
                }
            }

            Vector3 lastVel = rb.linearVelocity;
            Vector3 lastAngVel = rb.angularVelocity;

            float signedForwardSpeed = Vector3.Dot(tf.forward, lastVel);
            speedMs = Mathf.Abs(signedForwardSpeed);
            speedMph = speedMs * MetricFactor;

            // Transmission mode & manual shifting
            transmission.Mode = input.ManualTransmission
                ? AuthenticTransmission.TransmissionMode.Manual
                : AuthenticTransmission.TransmissionMode.Automatic;

            if (!input.IsInputLocked && !input.IsTotaled)
            {
                if (input.ManualShiftUp) transmission.Upshift();
                if (input.ManualShiftDown) transmission.Downshift();
            }

            // Filter steering with .asNode speed-blended discrete filter (bypassed for 1:1 racing wheel steering)
            float activeRawSteer = input.IsInputLocked || input.IsTotaled ? 0f : input.RawSteer;
            if (input.IsAnalogWheel)
            {
                steeringInput = Mathf.Clamp(activeRawSteer, -1f, 1f);
            }
            else
            {
                steerFilter.Update(speedMs, activeRawSteer, dt);
                steeringInput = steerFilter.Value;
            }

            // Map combined Throttle [-1, +1] to separate Throttle / Brake / Auto-Reverse
            MapDriverPedals(input, signedForwardSpeed, out float throttleOut, out float brakeOut, out float handbrakeOut);

            // Damage engine power reduction above 70% damage (matches Open Madness damage system)
            if (input.Damage01 > 0.70f)
            {
                float dmgLoss = Mathf.InverseLerp(0.70f, 1.0f, input.Damage01);
                engine.PowerScale = Mathf.Lerp(1.0f, 0.78f, dmgLoss);
            }
            else
            {
                engine.PowerScale = 1.0f;
            }
            engine.ComputeConstants();

            // Apply inputs
            engine.ThrottleInput = Mathf.Clamp01(throttleOut);
            brakeInput = Mathf.Clamp01(brakeOut);
            handBrakeInput = Mathf.Clamp(handbrakeOut, -1f, 1f);

            // Low-speed hill-hold (matches MMGamePlayer.cs lines 275-279)
            if (!input.IsInputLocked && !input.IsTotaled && !input.IsWaterSinking &&
                speedMph < 4.0f && engine.ThrottleInput < 0.01f && brakeInput < 0.01f && !input.Handbrake)
            {
                handBrakeInput = 1.0f;
            }

            // Stuck recovery updates before wheel forces (may override throttle/brake when righting)
            if (!input.IsInputLocked && !input.IsTotaled && !input.IsWaterSinking)
            {
                stuck.Update(dt);
            }

            // Distribute inputs to wheels
            DistributeWheelInputs();

            // AGE node update order: Transmission -> Engine -> Aero -> Drivetrains+Wheels -> Body Forces -> Axles -> Gyro -> ContactSolve + NetPush
            transmission.Update(dt);
            engine.Update(dt);
            aero.Update(dt);

            bool wheelsDisabled = input.IsTotaled;
            UpdateDrivetrain(primaryDrivetrain, lastVel, lastAngVel, dt, wheelsDisabled);
            if (drivetrainType != 2)
            {
                UpdateDrivetrain(freetrainLeft, lastVel, lastAngVel, dt, wheelsDisabled);
                UpdateDrivetrain(freetrainRight, lastVel, lastAngVel, dt, wheelsDisabled);
            }

            Vector3 totalForce = Vector3.zero;
            Vector3 totalTorque = Vector3.zero;
            for (int i = 0; i < 4; i++)
            {
                totalForce += wheels[i].AccumulatedForce;
                totalTorque += wheels[i].AccumulatedTorque;
            }

            // Cancel PhysX Coriolis coupling (w x Iw) which AGE does not apply
            Quaternion toPrincipal = rb.rotation * rb.inertiaTensorRotation;
            Vector3 wLocal = Quaternion.Inverse(toPrincipal) * rb.angularVelocity;
            Vector3 I = rb.inertiaTensor;
            Vector3 Iw = new Vector3(wLocal.x * I.x, wLocal.y * I.y, wLocal.z * I.z);
            Vector3 coriolis = toPrincipal * Vector3.Cross(wLocal, Iw);
            totalTorque -= coriolis;

            rb.AddForce(totalForce, ForceMode.Force);
            rb.AddTorque(totalTorque, ForceMode.Force);

            axleFront.Update();
            axleRear.Update();

            // Update gyro flags & apply gyro assists
            if (Mathf.Abs(handBrakeInput) <= InputDeadzone) gyro.Flags &= ~AuthenticGyro.FlagHandBrake;
            else gyro.Flags |= AuthenticGyro.FlagHandBrake;

            if (Mathf.Abs(brakeInput) <= InputDeadzone) gyro.Flags &= ~AuthenticGyro.FlagBrake;
            else gyro.Flags |= AuthenticGyro.FlagBrake;

            gyro.Update();

            // Implicit contact stiffness solve + NetPush positional correction
            inertialCS.ApplyContactSolve(dt);
            inertialCS.ApplyNetPush();

            // Build shared telemetry
            int groundedCount = OnGround();
            bool rlGrounded = wheels[2].LastGroundedStatus;
            bool rrGrounded = wheels[3].LastGroundedStatus;
            float rearSlip = Mathf.Max(
                rlGrounded ? wheels[2].LastSlippage : 0f,
                rrGrounded ? wheels[3].LastSlippage : 0f);
            float smokeIntensity = Mathf.Clamp01((rearSlip - 0.35f) / 0.65f);

            bool isReversing = transmission.CurrentGear == 0 && (signedForwardSpeed < -0.35f || input.Throttle < -0.05f);

            telemetry = new VehiclePhysicsTelemetry
            {
                SpeedMph = speedMph,
                ForwardSpeedMs = signedForwardSpeed,
                EngineRpm = engine.CurrentRPM,
                EngineMaxRpm = engine.MaxRPM,
                CurrentGear = transmission.CurrentGear,
                FilteredSteer = steeringInput,
                IsReversing = isReversing,
                GroundedWheels = groundedCount,
                RearLeftGrounded = rlGrounded,
                RearRightGrounded = rrGrounded,
                TireSmokeIntensity = smokeIntensity
            };
        }

        public void SyncWheelVisuals(Transform fl, Transform fr, Transform rl, Transform rr)
        {
            SyncSingleWheelVisual(wheels[0], fl);
            SyncSingleWheelVisual(wheels[1], fr);
            SyncSingleWheelVisual(wheels[2], rl);
            SyncSingleWheelVisual(wheels[3], rr);
        }

        public bool TryGetWheelContact(int wheelIndex, out VehicleWheelContact contact)
        {
            if (wheelIndex < 0 || wheelIndex >= 4 || wheels[wheelIndex] == null)
            {
                contact = default;
                return false;
            }

            AuthenticWheel w = wheels[wheelIndex];
            if (!w.LastGroundedStatus)
            {
                contact = default;
                return false;
            }

            float slip = w.MajorlySlipping
                ? Mathf.Clamp01(Mathf.Max(0.60f, w.LastSlippage))
                : Mathf.Clamp01((w.LastSlippage - 0.16f) / 0.72f);

            contact = new VehicleWheelContact
            {
                Grounded = true,
                WorldPoint = w.ContactPoint,
                WorldNormal = w.LastSurfaceNormal.sqrMagnitude > 0.01f ? w.LastSurfaceNormal.normalized : Vector3.up,
                Width = Mathf.Clamp(w.Width, 0.16f, 0.55f),
                SlipIntensity = slip,
                CompressionRate = Mathf.Max(0f, w.SuspensionCompressionRate),
                HitCollider = w.LastHitCollider
            };
            return true;
        }

        private void SyncSingleWheelVisual(AuthenticWheel wheel, Transform mesh)
        {
            if (mesh == null || ctx == null || ctx.Transform == null) return;

            Transform parent = mesh.parent;
            bool parentAlignedWithCar =
                parent == ctx.Transform ||
                (parent != null && parent.parent == ctx.Transform &&
                 parent.localPosition.sqrMagnitude < 1e-6f &&
                 Quaternion.Angle(parent.localRotation, Quaternion.identity) < 0.01f);

            if (parentAlignedWithCar)
            {
                mesh.localPosition = wheel.LocalPosition;
                mesh.localRotation = wheel.LocalRotation;
            }
            else
            {
                mesh.position = ctx.Transform.TransformPoint(wheel.LocalPosition);
                mesh.rotation = ctx.Transform.rotation * wheel.LocalRotation;
            }
        }

        private void MapDriverPedals(
            in VehiclePhysicsInput input,
            float signedForwardSpeed,
            out float throttleOut,
            out float brakeOut,
            out float handbrakeOut)
        {
            if (input.IsInputLocked || input.IsTotaled)
            {
                if (input.IsCountdownHold && !input.IsTotaled && !input.IsWaterSinking)
                {
                    // Authentic MM2 HoldBrakes countdown mode: Neutral gear, brakes held, throttle revs engine freely
                    transmission.SetNeutralInstant();
                    engine.WaitingOnGCL = false;
                    throttleOut = Mathf.Max(0f, input.RawThrottle);
                    brakeOut = 1f;
                    handbrakeOut = 1f;
                    return;
                }

                throttleOut = 0f;
                brakeOut = 1f;
                handbrakeOut = input.IsWaterSinking ? 0f : 1f;
                if (input.IsInputLocked && !input.IsTotaled && !input.IsWaterSinking)
                {
                    transmission.SetNeutralInstant();
                }
                return;
            }

            handbrakeOut = input.Handbrake ? 1f : 0f;

            float rawAccel = Mathf.Max(0f, input.Throttle);
            float rawBrake = Mathf.Max(0f, -input.Throttle);

            if (transmission.Mode == AuthenticTransmission.TransmissionMode.Manual)
            {
                isAutoReversing = false;
                waitForReverseRelease = false;
                throttleOut = rawAccel;
                brakeOut = rawBrake;
                return;
            }

            // Automatic transmission with authentic auto-reverse (MMGamePlayer.UpdateAutomaticReverse)
            bool brakePressed = rawBrake > AutoReverseThreshold;
            bool accelPressed = rawAccel > AutoReverseThreshold;

            if (!brakePressed)
            {
                waitForReverseRelease = false;
            }

            if (transmission.CurrentGear == 1)
            {
                // Leave neutral immediately on launch without triggering a GCL throttle-cut stall
                transmission.SetForwardInstant();
                engine.WaitingOnGCL = false;
                if (engine.CurrentSpeed >= engine.IdleSpeed && primaryDrivetrain.AttachedEngine == null)
                {
                    primaryDrivetrain.Attach(this, engine, transmission);
                }
            }

            if (brakePressed && !accelPressed)
            {
                if (!isAutoReversing && !waitForReverseRelease && signedForwardSpeed < (AutoReverseSpeedMph / MetricFactor) && speedMph < AutoReverseSpeedMph)
                {
                    isAutoReversing = true;
                    transmission.SetReverse();
                }
            }
            else if (accelPressed && isAutoReversing)
            {
                if (signedForwardSpeed > -(AutoReverseSpeedMph / MetricFactor))
                {
                    isAutoReversing = false;
                    transmission.SetForward();
                }
            }
            else if (!brakePressed && !accelPressed && isAutoReversing && signedForwardSpeed > -0.5f)
            {
                isAutoReversing = false;
                transmission.SetForward();
            }

            if (isAutoReversing)
            {
                // Pedals invert in automatic reverse: Down accelerates backward, Up brakes
                throttleOut = rawBrake;
                brakeOut = rawAccel;
            }
            else
            {
                throttleOut = rawAccel;
                brakeOut = rawBrake;
            }
        }

        private void ConfigureChassisCollider(MM2CarSimConfig cfg)
        {
            BoxCollider boxCol = ctx.Transform.GetComponent<BoxCollider>();
            if (boxCol == null) return;

            boxCol.enabled = true;
            boxCol.isTrigger = false;

            float maxWheelRadius = Mathf.Max(wheels[0].Radius, wheels[2].Radius);
            float minBottomY = Mathf.Max(0.40f, maxWheelRadius * 1.15f);
            float topY = Mathf.Max(minBottomY + 0.80f, boxCol.center.y + boxCol.size.y * 0.5f);
            float newSizeY = topY - minBottomY;
            float newCenterY = minBottomY + newSizeY * 0.5f;

            float newSizeX = Mathf.Clamp(boxCol.size.x, 1.65f, 1.82f);
            float newSizeZ = Mathf.Clamp(boxCol.size.z, 4.10f, 4.55f);

            boxCol.size = new Vector3(newSizeX, newSizeY, newSizeZ);
            boxCol.center = new Vector3(boxCol.center.x, newCenterY, boxCol.center.z);

            var boundMat = new PhysicsMaterial("MM2_AuthenticBound")
            {
                dynamicFriction = Mathf.Clamp(cfg.BoundFriction, 0.05f, 0.6f),
                staticFriction = Mathf.Clamp(cfg.BoundFriction, 0.05f, 0.6f),
                bounciness = Mathf.Clamp(cfg.BoundElasticity, 0f, 0.5f),
                frictionCombine = PhysicsMaterialCombine.Minimum,
                bounceCombine = PhysicsMaterialCombine.Average
            };
            boxCol.sharedMaterial = boundMat;
        }

        private void ConfigureDrivetrains()
        {
            primaryDrivetrain.WheelCount = 0;
            freetrainLeft.WheelCount = 0;
            freetrainRight.WheelCount = 0;

            if (drivetrainType == 1) // FWD
            {
                freetrainLeft.AddWheel(wheels[2]);
                freetrainRight.AddWheel(wheels[3]);
                primaryDrivetrain.AddWheel(wheels[0]);
                primaryDrivetrain.AddWheel(wheels[1]);
            }
            else if (drivetrainType == 2) // AWD
            {
                for (int i = 0; i < 4; i++)
                    primaryDrivetrain.AddWheel(wheels[i]);
            }
            else // RWD
            {
                freetrainLeft.AddWheel(wheels[0]);
                freetrainRight.AddWheel(wheels[1]);
                primaryDrivetrain.AddWheel(wheels[2]);
                primaryDrivetrain.AddWheel(wheels[3]);
            }
        }

        private void ComputeAllConstants()
        {
            engine.ComputeConstants();
            transmission.ComputeConstants();
            axleFront.ComputeConstants();
            axleRear.ComputeConstants();
            for (int i = 0; i < 4; i++)
                wheels[i].ComputeConstants();
        }

        private void DistributeWheelInputs()
        {
            float steer = GetSSSFactor(speedMs) * steeringInput;

            float frontHandBrake = handBrakeInput < 0f ? -handBrakeInput : 0f;
            float rearHandBrake = handBrakeInput > 0f ? handBrakeInput : 0f;

            wheels[0].SetInputs(steer, brakeInput, frontHandBrake);
            wheels[1].SetInputs(steer, brakeInput, frontHandBrake);

            // Standing line-lock burnout
            float rearBrake = brakeInput;
            if (brakeInput > 0.95f && engine.ThrottleInput > 0.95f && speedMs < 1f)
                rearBrake = 0f;

            // Differential rear handbrake taper
            float leftFactor = steeringInput > 0f ? 1f - steeringInput : 1f;
            float rightFactor = steeringInput < 0f ? steeringInput + 1f : 1f;

            wheels[2].SetInputs(-steer, rearBrake, leftFactor * rearHandBrake);
            wheels[3].SetInputs(-steer, rearBrake, rightFactor * rearHandBrake);
        }

        private void UpdateDrivetrain(AuthenticDrivetrain dtObj, Vector3 lastVel, Vector3 lastAngVel, float dt, bool wheelsDisabled)
        {
            dtObj.Update(dt, wheelsDisabled);
            for (int i = 0; i < dtObj.WheelCount; i++)
            {
                dtObj.Wheels[i].Update(lastVel, lastAngVel, dt, wheelsDisabled);
            }
        }

        internal float GetSSSFactor(float speed)
        {
            if (sssThreshold <= 0.001f) return 1f;
            if (speed < sssThreshold)
                return (sssValue - 1f) * (speed / sssThreshold) + 1f;
            return sssValue;
        }

        internal int OnGround()
        {
            int count = 0;
            for (int i = 0; i < 4; i++)
                if (wheels[i].LastGroundedStatus) count++;
            return count;
        }

        internal Rigidbody Body => ctx != null ? ctx.Rigidbody : null;
        internal Transform Transform => ctx != null ? ctx.Transform : null;
        internal float CarMass => carMass;
        internal Vector3 RawCenterOfGravity => rawCenterOfGravity;
        internal float CarFrictionHandling => carFrictionHandling;
        internal float WeatherFriction => weatherFriction;
        internal int DrivetrainType => drivetrainType;
        internal float Speed => speedMs;
        internal float SteeringInput => steeringInput;
        internal float BrakeInput { get => brakeInput; set => brakeInput = value; }
        internal AuthenticEngine Engine => engine;
        internal AuthenticTransmission Transmission => transmission;
        internal AuthenticDrivetrain PrimaryDrivetrain => primaryDrivetrain;

        private static Vector3 BoxInertia(float mass, Vector3 size)
        {
            float k = mass / 12f;
            float x = size.x * size.x;
            float y = size.y * size.y;
            float z = size.z * size.z;
            return new Vector3(
                Mathf.Max(50f, k * (y + z)),
                Mathf.Max(50f, k * (x + z)),
                Mathf.Max(50f, k * (x + y)));
        }

        // =========================================================================
        // 3x3 Matrix Helpers
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Math/Mat3x3.cs
        // =========================================================================
        private static class AuthenticMat3
        {
            public static Matrix4x4 Zero()
            {
                Matrix4x4 m = new Matrix4x4();
                m.m33 = 1f;
                return m;
            }

            public static Matrix4x4 Identity()
            {
                Matrix4x4 m = Zero();
                m.m00 = 1f; m.m11 = 1f; m.m22 = 1f;
                return m;
            }

            public static Matrix4x4 Add3x3(Matrix4x4 a, Matrix4x4 b)
            {
                Matrix4x4 r = a;
                r.m00 = a.m00 + b.m00; r.m01 = a.m01 + b.m01; r.m02 = a.m02 + b.m02;
                r.m10 = a.m10 + b.m10; r.m11 = a.m11 + b.m11; r.m12 = a.m12 + b.m12;
                r.m20 = a.m20 + b.m20; r.m21 = a.m21 + b.m21; r.m22 = a.m22 + b.m22;
                return r;
            }

            public static Matrix4x4 Mul3x3(Matrix4x4 a, Matrix4x4 b)
            {
                Matrix4x4 r = Zero();
                r.m00 = a.m00 * b.m00 + a.m01 * b.m10 + a.m02 * b.m20;
                r.m01 = a.m00 * b.m01 + a.m01 * b.m11 + a.m02 * b.m21;
                r.m02 = a.m00 * b.m02 + a.m01 * b.m12 + a.m02 * b.m22;
                r.m10 = a.m10 * b.m00 + a.m11 * b.m10 + a.m12 * b.m20;
                r.m11 = a.m10 * b.m01 + a.m11 * b.m11 + a.m12 * b.m21;
                r.m12 = a.m10 * b.m02 + a.m11 * b.m12 + a.m12 * b.m22;
                r.m20 = a.m20 * b.m00 + a.m21 * b.m10 + a.m22 * b.m20;
                r.m21 = a.m20 * b.m01 + a.m21 * b.m11 + a.m22 * b.m21;
                r.m22 = a.m20 * b.m02 + a.m21 * b.m12 + a.m22 * b.m22;
                return r;
            }

            public static Matrix4x4 Transpose3x3(Matrix4x4 a)
            {
                Matrix4x4 r = Zero();
                r.m00 = a.m00; r.m01 = a.m10; r.m02 = a.m20;
                r.m10 = a.m01; r.m11 = a.m11; r.m12 = a.m21;
                r.m20 = a.m02; r.m21 = a.m12; r.m22 = a.m22;
                return r;
            }

            public static Matrix4x4 Scale3x3(Matrix4x4 a, float s)
            {
                Matrix4x4 r = Zero();
                r.m00 = a.m00 * s; r.m01 = a.m01 * s; r.m02 = a.m02 * s;
                r.m10 = a.m10 * s; r.m11 = a.m11 * s; r.m12 = a.m12 * s;
                r.m20 = a.m20 * s; r.m21 = a.m21 * s; r.m22 = a.m22 * s;
                return r;
            }

            public static Matrix4x4 Skew(Vector3 r)
            {
                Matrix4x4 m = Zero();
                m.m00 = 0f;   m.m01 = -r.z; m.m02 = r.y;
                m.m10 = r.z;  m.m11 = 0f;   m.m12 = -r.x;
                m.m20 = -r.y; m.m21 = r.x;  m.m22 = 0f;
                return m;
            }

            public static Matrix4x4 Outer(Vector3 n, float s)
            {
                Matrix4x4 m = Zero();
                m.m00 = n.x * n.x * s; m.m01 = n.x * n.y * s; m.m02 = n.x * n.z * s;
                m.m10 = n.y * n.x * s; m.m11 = n.y * n.y * s; m.m12 = n.y * n.z * s;
                m.m20 = n.z * n.x * s; m.m21 = n.z * n.y * s; m.m22 = n.z * n.z * s;
                return m;
            }

            public static Vector3 Mul(Matrix4x4 a, Vector3 v)
            {
                return new Vector3(
                    a.m00 * v.x + a.m01 * v.y + a.m02 * v.z,
                    a.m10 * v.x + a.m11 * v.y + a.m12 * v.z,
                    a.m20 * v.x + a.m21 * v.y + a.m22 * v.z);
            }

            public static Vector3 MulT(Matrix4x4 a, Vector3 v)
            {
                return new Vector3(
                    a.m00 * v.x + a.m10 * v.y + a.m20 * v.z,
                    a.m01 * v.x + a.m11 * v.y + a.m21 * v.z,
                    a.m02 * v.x + a.m12 * v.y + a.m22 * v.z);
            }

            public static bool Inverse3x3(Matrix4x4 a, out Matrix4x4 inv)
            {
                float c00 = a.m11 * a.m22 - a.m12 * a.m21;
                float c01 = -(a.m10 * a.m22 - a.m12 * a.m20);
                float c02 = a.m10 * a.m21 - a.m11 * a.m20;

                float det = a.m00 * c00 + a.m01 * c01 + a.m02 * c02;
                if (Mathf.Abs(det) < 1e-12f) { inv = Matrix4x4.identity; return false; }

                float d = 1f / det;
                inv = Zero();
                inv.m00 = c00 * d;
                inv.m01 = -(a.m01 * a.m22 - a.m02 * a.m21) * d;
                inv.m02 = (a.m01 * a.m12 - a.m02 * a.m11) * d;
                inv.m10 = c01 * d;
                inv.m11 = (a.m00 * a.m22 - a.m02 * a.m20) * d;
                inv.m12 = -(a.m00 * a.m12 - a.m02 * a.m10) * d;
                inv.m20 = c02 * d;
                inv.m21 = -(a.m00 * a.m21 - a.m01 * a.m20) * d;
                inv.m22 = (a.m00 * a.m11 - a.m01 * a.m10) * d;
                return true;
            }

            public static Vector3 SolveSymmetric(Matrix4x4 M, Vector3 b)
            {
                if (Inverse3x3(M, out Matrix4x4 inv))
                    return Mul(inv, b);

                float tol = 1e-6f * Mathf.Max(Mathf.Abs(M.m00), Mathf.Max(Mathf.Abs(M.m11), Mathf.Abs(M.m22)));
                return new Vector3(
                    Mathf.Abs(M.m00) > tol ? b.x / M.m00 : 0f,
                    Mathf.Abs(M.m11) > tol ? b.y / M.m11 : 0f,
                    Mathf.Abs(M.m22) > tol ? b.z / M.m22 : 0f);
            }
        }

        // =========================================================================
        // PhInertialCS
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/PhInertialCS.cs
        // =========================================================================
        internal sealed class AuthenticInertialCS
        {
            public readonly Rigidbody Body;
            public Vector3 NetPush;
            public Vector3 LastTotalAppliedPush;

            private bool hasContactStiffness;
            private Matrix4x4 stiffnessSum = AuthenticMat3.Zero();
            private Matrix4x4 stiffnessMoment = AuthenticMat3.Zero();
            private Matrix4x4 stiffnessInertia = AuthenticMat3.Zero();
            private Vector3 contactForce;
            private Vector3 contactTorque;

            public AuthenticInertialCS(Rigidbody body)
            {
                Body = body;
            }

            private Matrix4x4 WorldInertia()
            {
                Quaternion q = Body.rotation * Body.inertiaTensorRotation;
                Matrix4x4 R = Matrix4x4.Rotate(q);
                Vector3 t = Body.inertiaTensor;

                Matrix4x4 D = AuthenticMat3.Zero();
                D.m00 = t.x; D.m11 = t.y; D.m22 = t.z;

                return AuthenticMat3.Mul3x3(AuthenticMat3.Mul3x3(R, D), AuthenticMat3.Transpose3x3(R));
            }

            public Vector3 GetLocalVelocity(Vector3 point)
            {
                Vector3 r = point - Body.worldCenterOfMass;
                return Body.linearVelocity + Vector3.Cross(Body.angularVelocity, r);
            }

            public Vector3 GetLocalFilteredVelocity2(Vector3 point, float dt)
            {
                Vector3 v = GetLocalVelocity(point);
                Vector3 push = LastTotalAppliedPush;
                float pushSq = push.sqrMagnitude;
                if (pushSq <= 0.0001f)
                    return v;

                float invDt = 1f / dt;
                float dot = Vector3.Dot(push, v) * invDt;
                float pushVelSq = invDt * invDt * pushSq;
                float scale = invDt;

                if (-dot <= pushVelSq)
                {
                    scale = invDt * -(dot / pushVelSq);
                }

                return v + push * scale;
            }

            public void ClearContact()
            {
                hasContactStiffness = false;
                stiffnessSum = AuthenticMat3.Zero();
                stiffnessMoment = AuthenticMat3.Zero();
                stiffnessInertia = AuthenticMat3.Zero();
                contactForce = Vector3.zero;
                contactTorque = Vector3.zero;
            }

            public void CalcNetPush(Vector3 force)
            {
                float lenSq = force.sqrMagnitude;
                if (lenSq <= 0f) return;

                float d = Vector3.Dot(NetPush, force);
                if (d < 0f) { NetPush += force; return; }

                float len = Mathf.Sqrt(lenSq);
                float existing = d / len;
                if (len > existing)
                    NetPush += force / len * (len - existing);
            }

            public void AccumulateContact(Vector3 force, Vector3 point, float stiffness, Vector3 normal)
            {
                Vector3 r = point - Body.worldCenterOfMass;

                hasContactStiffness = true;
                contactForce += force;
                contactTorque += Vector3.Cross(r, force);

                Matrix4x4 K = AuthenticMat3.Outer(normal, stiffness);
                Matrix4x4 rTilde = AuthenticMat3.Skew(r);
                Matrix4x4 rK = AuthenticMat3.Mul3x3(rTilde, K);

                stiffnessSum = AuthenticMat3.Add3x3(stiffnessSum, K);
                stiffnessMoment = AuthenticMat3.Add3x3(stiffnessMoment, rK);
                stiffnessInertia = AuthenticMat3.Add3x3(stiffnessInertia, AuthenticMat3.Mul3x3(rK, AuthenticMat3.Transpose3x3(rTilde)));
            }

            public void ApplyNetPush()
            {
                LastTotalAppliedPush = NetPush;
                if (NetPush.sqrMagnitude > 0f)
                    Body.MovePosition(Body.position + NetPush);
                NetPush = Vector3.zero;
            }

            public void ApplyContactSolve(float h)
            {
                if (!hasContactStiffness) { ClearContact(); return; }

                float invMass = 1f / Mathf.Max(1f, Body.mass);
                Matrix4x4 A = AuthenticMat3.Add3x3(AuthenticMat3.Identity(), AuthenticMat3.Scale3x3(stiffnessSum, h * invMass));
                if (!AuthenticMat3.Inverse3x3(A, out Matrix4x4 Ainv)) { ClearContact(); return; }

                Matrix4x4 B = stiffnessMoment;
                Matrix4x4 BAB = AuthenticMat3.Mul3x3(AuthenticMat3.Mul3x3(B, Ainv), AuthenticMat3.Transpose3x3(B));
                Matrix4x4 M = AuthenticMat3.Scale3x3(BAB, -(h * h * invMass));
                M = AuthenticMat3.Add3x3(M, AuthenticMat3.Scale3x3(stiffnessInertia, h));
                M = AuthenticMat3.Add3x3(M, WorldInertia());

                Vector3 p = contactForce * h;
                Vector3 b = contactTorque * h + AuthenticMat3.MulT(B, AuthenticMat3.Mul(Ainv, p)) * -(h * invMass);

                Vector3 dOmega = AuthenticMat3.SolveSymmetric(M, b);
                Vector3 dV = AuthenticMat3.Mul(Ainv, (AuthenticMat3.MulT(B, dOmega) * h + p)) * invMass;

                Body.linearVelocity += dV;
                Body.angularVelocity += dOmega;
                ClearContact();
            }
        }

        // =========================================================================
        // VehEngine
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehEngine.cs
        // =========================================================================
        internal sealed class AuthenticEngine
        {
            public const float RadPerSecToRpm = 9.5492964f;
            public const float RpmToRadPerSec = 0.10471976f;
            private const float WattsPerHp = 746f;
            private static readonly float Phi = (Mathf.Sqrt(5f) + 1f) * 0.5f;
            private static readonly float PhiMinusOne = (Mathf.Sqrt(5f) - 1f) * 0.5f;

            public AuthenticMM2PhysicsEngine Owner;
            public AuthenticTransmission Transmission;
            public AuthenticDrivetrain PrimaryDrivetrain;

            public float MaxHorsePower = 200f;
            public float IdleRPM = 750f;
            public float OptRPM = 5000f;
            public float MaxRPM = 8000f;
            public float GCL = 0.25f;
            public float PowerScale = 1f;
            public float AngInertia = 1f;

            public float IdleSpeed;
            public float OptSpeed;
            public float MaxSpeed;
            private float torqueGap;
            private float powerConstant;

            public float CurrentSpeed; // rad/s (named CurrentTorque in AGE)
            public float CurrentRPM;
            public float ThrottleTorque;
            public float ThrottleInput;
            public float AIThrottle = 1f;
            public float GearChangedAtRPM;
            public float GCLTimer;
            public bool WaitingOnGCL;

            public void ApplyConfig(MM2CarSimConfig cfg)
            {
                AngInertia = Mathf.Max(0.02f, cfg.EngineAngInertia);
                MaxHorsePower = Mathf.Max(50f, cfg.EngineMaxHorsePower);
                IdleRPM = Mathf.Max(300f, cfg.EngineIdleRPM);
                OptRPM = Mathf.Max(IdleRPM + 400f, cfg.EngineOptRPM);
                MaxRPM = Mathf.Max(OptRPM + 200f, cfg.EngineMaxRPM);
                GCL = Mathf.Max(0.02f, cfg.EngineGCL);
                ComputeConstants();
            }

            public void ComputeConstants()
            {
                MaxSpeed = MaxRPM * RpmToRadPerSec;
                OptSpeed = OptRPM * RpmToRadPerSec;
                IdleSpeed = IdleRPM * RpmToRadPerSec;

                float span = Mathf.Max(1f, MaxSpeed - OptSpeed);
                torqueGap = 1f / (span * span);
                powerConstant = PowerScale * MaxHorsePower * WattsPerHp / Mathf.Max(1f, OptSpeed * OptSpeed * OptSpeed);
            }

            public void Reset()
            {
                CurrentRPM = IdleRPM;
                GearChangedAtRPM = IdleRPM;
                CurrentSpeed = IdleSpeed;
                ThrottleTorque = 0f;
                ThrottleInput = 0f;
                WaitingOnGCL = false;
                GCLTimer = GCL;
                PowerScale = 1f;
                AIThrottle = 1f;
            }

            public float CalcTorqueAtFullThrottle(float omega)
            {
                float parabola = (PhiMinusOne * OptSpeed + omega) * (Phi * OptSpeed - omega) * powerConstant;
                if (omega <= OptSpeed) return parabola;
                if (omega > MaxSpeed) return 0f;
                return (omega + MaxSpeed - (OptSpeed + OptSpeed)) * parabola * (MaxSpeed - omega) * torqueGap;
            }

            public float CalcTorqueAtZeroThrottle()
            {
                float denom = Mathf.Max(1f, OptSpeed - IdleSpeed);
                return PowerScale * MaxHorsePower * WattsPerHp / Mathf.Max(1f, OptSpeed)
                     * (IdleSpeed - CurrentSpeed) * 0.75f / denom;
            }

            public float CalcTorque(float throttle)
            {
                float full = CalcTorqueAtFullThrottle(CurrentSpeed);
                return CalcTorqueAtZeroThrottle() * (1f - throttle) + full * throttle;
            }

            public float CalcHPAtFullThrottle(float omega) => CalcTorqueAtFullThrottle(omega) * omega;

            public void Update(float dt)
            {
                if (Transmission.GearChanged && !WaitingOnGCL)
                {
                    GearChangedAtRPM = CurrentRPM;
                    GCLTimer = GCL;
                    WaitingOnGCL = true;
                }

                ThrottleTorque = CalcTorque(ThrottleInput);
                float gearRatio = Transmission.GetCurrentGearRatio();

                // Clutch hysteresis
                if (gearRatio == 0f || CurrentSpeed < IdleSpeed)
                {
                    if (PrimaryDrivetrain.AttachedEngine != null)
                        PrimaryDrivetrain.Detach();
                }
                else if (IdleSpeed + IdleSpeed < CurrentSpeed)
                {
                    if (PrimaryDrivetrain.AttachedEngine == null)
                        PrimaryDrivetrain.Attach(Owner, this, Transmission);
                }

                if (PrimaryDrivetrain.AttachedEngine == null)
                {
                    CurrentSpeed += ThrottleTorque / AngInertia * dt;
                    CurrentSpeed = CurrentSpeed < 0f ? 0f : Mathf.Min(CurrentSpeed, MaxSpeed);
                }

                CurrentRPM = CurrentSpeed * RadPerSecToRpm;

                if (WaitingOnGCL)
                {
                    if (GCLTimer <= 0f)
                    {
                        WaitingOnGCL = false;
                        Transmission.GearChanged = false;
                        CurrentSpeed = CurrentRPM * RpmToRadPerSec;
                    }
                    else
                    {
                        float elapsed = GCL - GCLTimer;
                        ThrottleTorque = 0f;
                        CurrentRPM = (elapsed * CurrentRPM + GearChangedAtRPM * GCLTimer) / Mathf.Max(0.01f, GCL);
                        GCLTimer -= dt;
                    }
                }

                // Neutral engine rocking torque
                if (Transmission.CurrentGear == 1 && Owner != null && Owner.Body != null)
                {
                    float peakTorque = CalcTorqueAtFullThrottle(OptSpeed);
                    float loadFactor = peakTorque != 0f ? ThrottleTorque / peakTorque * AngInertia : 0f;
                    Vector3 axis = (Owner.DrivetrainType == 1)
                        ? new Vector3(loadFactor * AngInertia, 0f, 0f)
                        : new Vector3(0f, 0f, -(loadFactor * AngInertia));
                    Vector3 inertia = Owner.Body.inertiaTensor;
                    Vector3 scaled = new Vector3(axis.x * inertia.x, axis.y * inertia.y, axis.z * inertia.z);
                    Owner.Body.AddTorque(Owner.Body.rotation * scaled, ForceMode.Force);
                }
            }
        }

        // =========================================================================
        // VehTransmission
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehTransmission.cs
        // =========================================================================
        internal sealed class AuthenticTransmission
        {
            public enum TransmissionMode { Automatic, Manual }
            public const int MaxGears = 8;

            private AuthenticMM2PhysicsEngine owner;
            private AuthenticEngine engine;
            private AuthenticDrivetrain primaryDrivetrain;

            public int ManualNumGears = 7;
            public int AutoNumGears = 6;
            public float ReverseSpeed = 20f;
            public float LowSpeed = 20f;
            public float HighSpeed = 75f;
            public float GearBias = 0.5f;
            public float UpshiftBias = 0.05f;
            public float DownshiftBiasMin = 0.05f;
            public float DownshiftBiasMax = 0.30f;
            public float GearChangeTime = 0.8f;

            public TransmissionMode Mode = TransmissionMode.Automatic;
            public int CurrentGear = 2;
            public bool GearChanged;
            private float gearChangeTimer;

            public readonly float[] AutoGearRatios = new float[MaxGears];
            public readonly float[] ManualGearRatios = new float[MaxGears];
            private readonly float[] upshiftRpms = new float[MaxGears];
            private readonly float[] downshiftMinRpms = new float[MaxGears];
            private readonly float[] downshiftMaxRpms = new float[MaxGears];

            public bool IsAutomatic => Mode == TransmissionMode.Automatic;

            public void Init(AuthenticMM2PhysicsEngine ownerEngine, AuthenticEngine eng, AuthenticDrivetrain drv)
            {
                owner = ownerEngine;
                engine = eng;
                primaryDrivetrain = drv;
            }

            public void ApplyConfig(MM2CarSimConfig cfg)
            {
                ManualNumGears = Mathf.Clamp(cfg.TransManualNumGears, 3, MaxGears);
                AutoNumGears = Mathf.Clamp(cfg.TransAutoNumGears, 3, MaxGears);
                ReverseSpeed = Mathf.Max(10f, cfg.TransReverse);
                LowSpeed = Mathf.Max(8f, cfg.TransLow);
                HighSpeed = Mathf.Max(LowSpeed + 15f, cfg.TransHigh);
                GearBias = cfg.TransGearBias;
                UpshiftBias = cfg.TransUpshiftBias;
                DownshiftBiasMin = cfg.TransDownshiftBiasMin;
                DownshiftBiasMax = cfg.TransDownshiftBiasMax;
                GearChangeTime = Mathf.Max(0.05f, cfg.TransGearChangeTime);
            }

            private float GearRatioFromMPH(float mph)
            {
                float wheelRad = primaryDrivetrain.WheelCount > 0 ? primaryDrivetrain.Wheels[0].Radius : 0.35f;
                return engine.OptRPM / Mathf.Max(1f, (26.822235479112f * mph) / (wheelRad * 6.2831855f));
            }

            public void ComputeConstants()
            {
                AutoGearRatios[0] = -10f; ManualGearRatios[0] = -10f;
                AutoGearRatios[1] = 0f;   ManualGearRatios[1] = 0f;
                upshiftRpms[0] = 0f;      upshiftRpms[1] = 0f;
                downshiftMinRpms[0] = 0f; downshiftMinRpms[1] = 0f;
                downshiftMaxRpms[0] = 0f; downshiftMaxRpms[1] = 0f;

                for (int i = 2; i < MaxGears; i++)
                {
                    AutoGearRatios[i] = 30f / i;
                    ManualGearRatios[i] = 30f / i;
                    upshiftRpms[i] = 6000f;
                    downshiftMinRpms[i] = 2000f;
                    downshiftMaxRpms[i] = 2000f;
                }

                float revRatio = GearRatioFromMPH(ReverseSpeed);
                float firstRatio = GearRatioFromMPH(LowSpeed);
                float lastRatio = GearRatioFromMPH(HighSpeed);

                BuildRatios(AutoGearRatios, AutoNumGears, revRatio, firstRatio, lastRatio);
                BuildRatios(ManualGearRatios, ManualNumGears, revRatio, firstRatio, lastRatio);

                upshiftRpms[AutoNumGears - 1] = engine.MaxRPM;

                for (int i = 2; i < AutoNumGears - 1; i++)
                {
                    float maxRpm = engine.MaxRPM;
                    float optRpm = engine.OptRPM;
                    float step = AutoGearRatios[i + 1] / Mathf.Max(0.001f, AutoGearRatios[i]);
                    if (step * optRpm < maxRpm && step > 0.001f)
                        maxRpm = Mathf.Min(maxRpm, optRpm / step);

                    int guard = 0;
                    while ((maxRpm - optRpm) > 1f && guard++ < 64)
                    {
                        float midpoint = (maxRpm + optRpm) * 0.5f;
                        float midOmega = midpoint * AuthenticEngine.RpmToRadPerSec;
                        float midHP = engine.CalcHPAtFullThrottle(midOmega);
                        if (engine.CalcHPAtFullThrottle(midOmega * step) <= midHP)
                            optRpm = midpoint;
                        else
                            maxRpm = midpoint;
                    }

                    float crossRpm = (maxRpm + optRpm) * 0.5f;
                    upshiftRpms[i] = (UpshiftBias + 1f) * crossRpm;
                    downshiftMinRpms[i + 1] = (1f - DownshiftBiasMin) * crossRpm * step;
                    downshiftMaxRpms[i + 1] = (1f - DownshiftBiasMax) * crossRpm * step;
                }

                downshiftMinRpms[2] = 0f;
                downshiftMaxRpms[2] = 0f;
            }

            private void BuildRatios(float[] ratios, int numGears, float reverseRatio, float firstRatio, float lastRatio)
            {
                ratios[0] = -reverseRatio;
                ratios[1] = 0f;
                ratios[2] = firstRatio;
                ratios[numGears - 1] = lastRatio;

                int numForward = numGears - 2;
                if (numForward > 2)
                {
                    int numFiller = numGears - 3;
                    float spread = Mathf.Pow(lastRatio / Mathf.Max(0.001f, firstRatio), 1f / numFiller);
                    for (int i = 1; i < numFiller; i++)
                    {
                        float exponent = i - (i - numForward + 1) * i * GearBias / numFiller;
                        ratios[i + 2] = Mathf.Pow(spread, exponent) * firstRatio;
                    }
                }
            }

            public void SetReverse() => SetCurrentGear(0);
            public void SetNeutral() => SetCurrentGear(1);
            public void SetForward() { if (CurrentGear <= 1) SetCurrentGear(2); }

            public void SetNeutralInstant()
            {
                CurrentGear = 1;
                GearChanged = false;
                gearChangeTimer = 0f;
            }

            public void SetForwardInstant()
            {
                if (CurrentGear <= 1)
                {
                    CurrentGear = 2;
                    GearChanged = false;
                    gearChangeTimer = 0f;
                }
            }

            public void Upshift()
            {
                if (Mode == TransmissionMode.Automatic)
                {
                    if (CurrentGear < 2) SetCurrentGear(CurrentGear + 1);
                }
                else
                {
                    if (CurrentGear < ManualNumGears - 1) SetCurrentGear(CurrentGear + 1);
                }
            }

            public void Downshift()
            {
                if (Mode == TransmissionMode.Automatic)
                {
                    if (CurrentGear == 0) return;
                    SetCurrentGear(CurrentGear >= 2 ? 1 : 0);
                }
                else
                {
                    if (CurrentGear > 0) SetCurrentGear(CurrentGear - 1);
                }
            }

            public void SetCurrentGear(int gear)
            {
                if (gear == CurrentGear) return;
                int limit = IsAutomatic ? AutoNumGears : ManualNumGears;
                if (gear < 0 || gear >= limit) return;

                gearChangeTimer = 0f;
                GearChanged = true;
                CurrentGear = gear;
            }

            public float GetCurrentGearRatio()
            {
                int g = Mathf.Clamp(CurrentGear, 0, MaxGears - 1);
                return IsAutomatic ? AutoGearRatios[g] : ManualGearRatios[g];
            }

            public void Update(float dt)
            {
                if (owner.OnGround() == 0) return;

                if (Mode == TransmissionMode.Automatic &&
                    CurrentGear > 1 &&
                    gearChangeTimer > GearChangeTime &&
                    !GearChanged)
                {
                    if (CurrentGear >= AutoNumGears - 1 || engine.CurrentRPM <= upshiftRpms[CurrentGear])
                    {
                        float threshold = (1f - engine.ThrottleInput) * downshiftMaxRpms[CurrentGear]
                                        + engine.ThrottleInput * downshiftMinRpms[CurrentGear];
                        if (CurrentGear > 2 && threshold > engine.CurrentRPM)
                            SetCurrentGear(CurrentGear - 1);
                    }
                    else
                    {
                        SetCurrentGear(CurrentGear + 1);
                    }
                }

                gearChangeTimer += dt;
            }

            public void Reset()
            {
                CurrentGear = 2;
                gearChangeTimer = 0f;
                GearChanged = false;
            }
        }

        // =========================================================================
        // VehDrivetrain
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehDrivetrain.cs
        // =========================================================================
        internal sealed class AuthenticDrivetrain
        {
            private const float DiffRatioMax = 1.25f;
            private const float DiffRatioMaxHighSpeed = 1.03f;
            private const float DiffRatioHighSpeedLevel = 50f;
            private const float InvDiffHighSpeedLevel = 1f / DiffRatioHighSpeedLevel;

            public AuthenticMM2PhysicsEngine Owner;
            public AuthenticEngine AttachedEngine;
            public AuthenticTransmission AttachedTransmission;

            public readonly AuthenticWheel[] Wheels = new AuthenticWheel[4];
            public int WheelCount;

            public float AngInertia = 5000f;
            public float BrakeDynamicCoef = 1f;
            public float BrakeStaticCoef = 1.2f;

            public float Rate; // negative when driving forward
            public float DiffRatio = 1f;

            public void ApplyConfig(float angInertia, float dynBrake, float statBrake)
            {
                AngInertia = Mathf.Max(10f, angInertia);
                BrakeDynamicCoef = Mathf.Max(0.1f, dynBrake);
                BrakeStaticCoef = Mathf.Max(0.1f, statBrake);
            }

            public void Reset()
            {
                Rate = 0f;
                DiffRatio = 1f;
            }

            public void AddWheel(AuthenticWheel wheel)
            {
                if (WheelCount < 4) Wheels[WheelCount++] = wheel;
            }

            public void Attach(AuthenticMM2PhysicsEngine owner, AuthenticEngine eng, AuthenticTransmission trans)
            {
                Owner = owner;
                AttachedEngine = eng;
                AttachedTransmission = trans;
            }

            public void Detach()
            {
                AttachedEngine = null;
                AttachedTransmission = null;
            }

            public void Update(float dt, bool wheelsDisabled)
            {
                float invDt = 1f / dt;

                float brakeTorque = 50f;
                float brakeCoef = Rate == 0f ? BrakeStaticCoef : BrakeDynamicCoef;
                for (int i = 0; i < WheelCount; i++)
                    brakeTorque += Wheels[i].InputBrakeAmount * brakeCoef;

                float shaftTorque = 0f;
                if (AttachedEngine != null && AttachedTransmission != null)
                {
                    float gearRatio = AttachedTransmission.GetCurrentGearRatio();
                    float throttleTerm = gearRatio * AttachedEngine.ThrottleTorque;
                    float inertiaTerm = (gearRatio * Rate + AttachedEngine.CurrentSpeed)
                                      * AttachedEngine.AngInertia * invDt * gearRatio;
                    shaftTorque = inertiaTerm + throttleTerm;
                }

                for (int i = 0; i < WheelCount; i++)
                    shaftTorque -= Wheels[i].LongForceRadScaled;

                float netTorque;
                bool brakeMayLock = false;

                if (Rate == 0f)
                {
                    if (shaftTorque < 0f)
                    {
                        float t = brakeTorque + shaftTorque;
                        netTorque = t > 0f ? 0f : t;
                    }
                    else
                    {
                        float t = shaftTorque - brakeTorque;
                        netTorque = t < 0f ? 0f : t;
                    }
                }
                else
                {
                    float signedBrake = brakeTorque * Mathf.Sign(Rate);
                    if (Mathf.Abs(shaftTorque) <= Mathf.Abs(signedBrake))
                        brakeMayLock = true;
                    netTorque = shaftTorque + signedBrake;
                }

                float reflectedInertia;
                if (AttachedEngine != null && AttachedTransmission != null)
                {
                    float gearRatio = AttachedTransmission.GetCurrentGearRatio();
                    reflectedInertia = gearRatio * AttachedEngine.AngInertia * gearRatio + 0.02f;
                }
                else
                {
                    reflectedInertia = Owner.CarMass * 0.005f;
                }

                for (int i = 0; i < WheelCount; i++)
                    Wheels[i].ComputeDwtdw(dt, wheelsDisabled);

                float driveTorque = -netTorque;

                if (DiffRatioMax > 1f)
                {
                    float absRate = Mathf.Abs(Rate);
                    float maxRatio = absRate < DiffRatioHighSpeedLevel
                        ? ((DiffRatioHighSpeedLevel - absRate) * DiffRatioMax + DiffRatioMaxHighSpeed * absRate) * InvDiffHighSpeedLevel
                        : DiffRatioMaxHighSpeed;
                    float minRatio = 1f / maxRatio;

                    if (WheelCount <= 1 || (Rate < 0.001f && Rate > -0.001f))
                    {
                        DiffRatio = 1f;
                    }
                    else
                    {
                        float imbalance = 0f;
                        for (int i = 0; i + 1 < WheelCount; i += 2)
                            imbalance += Wheels[i].LongForceRadScaled - Wheels[i + 1].LongForceRadScaled;

                        float target = imbalance / (AngInertia * Rate) + DiffRatio;
                        target = Mathf.Clamp(target, minRatio, maxRatio);
                        DiffRatio = (DiffRatio * 9f + target) * 0.1f;
                    }
                }

                // Calibrate dt * AngInertia to mmclone_v2's 60 Hz reference step so 50 Hz FixedUpdate
                // does not add +20% extra drivetrain rotational inertia.
                const float referenceDrivetrainDt = 1f / 60f;
                float resolvedRate = driveTorque / (referenceDrivetrainDt * AngInertia + reflectedInertia) * dt + Rate;

                if (brakeMayLock)
                {
                    if ((resolvedRate < 0f && Rate > 0f) || (Rate < 0f && resolvedRate > 0f))
                        resolvedRate = 0f;
                }

                if (AttachedEngine != null && AttachedTransmission != null)
                {
                    float gearRatio = AttachedTransmission.GetCurrentGearRatio();
                    float absGear = Mathf.Abs(gearRatio);
                    if (absGear > 0.001f)
                    {
                        float sign = Mathf.Sign(resolvedRate);
                        float maxShaftSpeed = AttachedEngine.MaxSpeed / absGear;
                        resolvedRate = Mathf.Min(Mathf.Abs(resolvedRate), maxShaftSpeed) * sign;
                    }
                }

                Rate = resolvedRate;

                if (AttachedEngine != null && AttachedTransmission != null)
                {
                    float gearRatio = AttachedTransmission.GetCurrentGearRatio();
                    float engineSpeed = -(gearRatio * Rate);

                    if (engineSpeed >= 0f)
                    {
                        if (engineSpeed > AttachedEngine.MaxSpeed && Mathf.Abs(gearRatio) > 0.001f)
                        {
                            engineSpeed = AttachedEngine.MaxSpeed;
                            Rate = -(engineSpeed / gearRatio);
                        }
                        AttachedEngine.CurrentSpeed = engineSpeed;
                    }
                    else
                    {
                        Rate = 0f;
                    }
                }

                float invDiffRatio = 1f / DiffRatio;
                for (int i = 0; i + 1 < WheelCount; i += 2)
                {
                    Wheels[i].RotationRate = DiffRatio * Rate;
                    Wheels[i + 1].RotationRate = invDiffRatio * Rate;
                }
                if ((WheelCount & 1) != 0)
                    Wheels[WheelCount - 1].RotationRate = Rate;
            }
        }

        // =========================================================================
        // VehWheel (with self-ignoring and trigger-ignoring non-alloc raycast)
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehWheel.cs
        // =========================================================================
        internal sealed class AuthenticWheel
        {
            private const float LRelaxCoef = 0.1f;
            private static readonly RaycastHit[] RayHits = new RaycastHit[12];

            public AuthenticInertialCS ICS;
            public Transform CarTransform;
            public AuthenticMM2PhysicsEngine Owner;

            public Vector3 Center;
            public float Radius = 0.35f;
            public float Width = 0.26f;

            public float SteeringLimit;
            public float SteeringOffset;
            public float SteerAmount;
            public float CamberLimit;
            public float WobbleAmount = 0f;

            public float SuspensionExtent = 0.13f;
            public float SuspensionLimit = 0.11f;
            public float SuspensionFactor = 1.0f;
            public float SuspensionDampCoef = 0.10f;

            public float SuspensionMaxForce;
            public float SuspensionDampForce;
            public float SuspensionRestingPosition;
            public float NormalLoad = 5000f;

            public float StaticFric = 3.0f;
            public float SlidingFric = 2.8f;
            public float OptimumSlipPercent = 0.14f;
            public float InvSquaredOptimumSlipPercent;

            public float TireDispLimitLong = 0.125f;
            public float TireDispLimitLat = 0.125f;
            public float TireDampCoefLong = 0.25f;
            public float TireDampCoefLat = 0.25f;
            public float TireDragCoefLong = 0.02f;
            public float TireDragCoefLat = 0.05f;

            public float DispLimitLatLoaded;
            public float DispLimitLongLoaded;
            public float DampCoefLatLoaded;
            public float DampCoefLongLoaded;

            public float BrakeCoef = 0.6f;
            public float HandbrakeCoef = 2.0f;
            public float BrakeCoefLoaded;
            public float HandbrakeCoefLoaded;
            public float InputBrakeAmount;

            // Live state
            public Vector3 LocalPosition;
            public Quaternion LocalRotation = Quaternion.identity;

            public bool IsGrounded;
            public bool LastGroundedStatus;
            public bool BottomedOut;
            public bool MajorlySlipping;

            public Vector3 LastSurfaceNormal;
            public Vector3 ContactPoint;
            public Collider LastHitCollider;
            public Vector3 RearwardsDirection;
            public Vector3 SidewaysDirection;
            public Vector3 WheelSpaceVelocity;

            public float RotationRate;
            public float AccumulatedRotation;
            public float CamberAmount;

            public float TargetSuspensionTravel;
            public float SuspensionCompressionRate;
            public float CurrentSuspensionForce;
            public float SuspensionForceCopy;
            public float DampingCoefficient;

            public float MaterialFriction = 1f;
            public float CurrentTireDispLat;
            public float CurrentTireDispLong;
            public float LatSlipPercent;
            public float LongSlipPercent;
            public float MotorAdjustedForwardVelocity;
            public float LatForce;
            public float LongForce;
            public float LongForceRadScaled;
            public float LastSlippage;

            public Vector3 AccumulatedForce;
            public Vector3 AccumulatedTorque;

            public void ApplyConfig(MM2WheelConfig cfg)
            {
                SuspensionExtent = Mathf.Max(0.05f, cfg.SuspensionExtent);
                SuspensionLimit = Mathf.Max(0.05f, cfg.SuspensionLimit);
                SuspensionFactor = Mathf.Max(0.75f, cfg.SuspensionFactor);
                SuspensionDampCoef = Mathf.Max(0.02f, cfg.SuspensionDampCoef);
                SteeringLimit = cfg.SteeringLimit;
                SteeringOffset = cfg.SteeringOffset;
                BrakeCoef = Mathf.Max(0.05f, cfg.BrakeCoef);
                HandbrakeCoef = Mathf.Max(0.05f, cfg.HandbrakeCoef);
                CamberLimit = cfg.CamberLimit;
                TireDispLimitLong = Mathf.Max(0.01f, cfg.TireDispLimitLong);
                TireDampCoefLong = Mathf.Max(0.02f, cfg.TireDampCoefLong);
                TireDragCoefLong = Mathf.Max(0.001f, cfg.TireDragCoefLong);
                TireDispLimitLat = Mathf.Max(0.01f, cfg.TireDispLimitLat);
                TireDampCoefLat = Mathf.Max(0.02f, cfg.TireDampCoefLat);
                TireDragCoefLat = Mathf.Max(0.001f, cfg.TireDragCoefLat);
                OptimumSlipPercent = Mathf.Max(0.02f, cfg.OptimumSlipPercent);
                StaticFric = Mathf.Max(0.3f, cfg.StaticFric);
                SlidingFric = Mathf.Max(0.3f, cfg.SlidingFric);
            }

            public void ResetLiveState()
            {
                SteerAmount = 0f;
                InputBrakeAmount = 0f;
                IsGrounded = false;
                LastGroundedStatus = false;
                BottomedOut = false;
                MajorlySlipping = false;
                RotationRate = 0f;
                TargetSuspensionTravel = 0f;
                SuspensionCompressionRate = 0f;
                CurrentSuspensionForce = 0f;
                SuspensionForceCopy = 0f;
                DampingCoefficient = 0f;
                CurrentTireDispLat = 0f;
                CurrentTireDispLong = 0f;
                LatSlipPercent = 0f;
                LongSlipPercent = 0f;
                LatForce = 0f;
                LongForce = 0f;
                LongForceRadScaled = 0f;
                LastSlippage = 0f;
                LastHitCollider = null;
                AccumulatedForce = Vector3.zero;
                AccumulatedTorque = Vector3.zero;
                LocalPosition = Center;
                LocalRotation = Quaternion.identity;
            }

            public void ComputeConstants()
            {
                InvSquaredOptimumSlipPercent = 1.0f / (OptimumSlipPercent * OptimumSlipPercent);
                float z = Center.z;
                float absZ = Mathf.Max(0.25f, Mathf.Abs(z));
                float cgZ = Owner != null ? Owner.RawCenterOfGravity.z : 0f;
                float mass = Owner != null ? Owner.CarMass : 1500f;

                float weightFrac = Mathf.Clamp(Mathf.Abs(z - cgZ) / (absZ + absZ), 0.15f, 0.85f);
                float normalLoad = weightFrac * (-AuthenticGravityY * mass) * 0.5f;
                SetNormalLoad(normalLoad);
            }

            private void SetNormalLoad(float normalLoad)
            {
                NormalLoad = Mathf.Max(100f, normalLoad);
                float suspFactor = Mathf.Max(0.75f, SuspensionFactor);

                float inv = 1f / ((SuspensionLimit + SuspensionExtent) * SuspensionExtent);
                SuspensionMaxForce = (suspFactor * SuspensionExtent + SuspensionLimit) * inv * NormalLoad;
                SuspensionRestingPosition = (suspFactor - 1f) * inv * NormalLoad / Mathf.Max(1f, SuspensionMaxForce);

                float sSqrt = Mathf.Sqrt(SuspensionMaxForce * NormalLoad);
                SuspensionDampForce = 2f * sSqrt * SuspensionDampCoef;

                float effectiveMass = NormalLoad / -AuthenticGravityY;
                float twice = NormalLoad + NormalLoad;

                DispLimitLongLoaded = twice / TireDispLimitLong;
                DampCoefLongLoaded = 2f * Mathf.Sqrt(DispLimitLongLoaded * effectiveMass) * TireDampCoefLong;

                DispLimitLatLoaded = twice / TireDispLimitLat;
                DampCoefLatLoaded = 2f * Mathf.Sqrt(DispLimitLatLoaded * effectiveMass) * TireDampCoefLat;

                float maxTorque = StaticFric * Radius * NormalLoad;
                BrakeCoefLoaded = maxTorque * BrakeCoef;
                HandbrakeCoefLoaded = maxTorque * HandbrakeCoef;
            }

            public void SetInputs(float steer, float brake, float handBrake)
            {
                float angle = steer * SteeringLimit;
                float sideSign = Center.x < 0f ? -1f : (Center.x > 0f ? 1f : 0f);
                SteerAmount = (1f + angle * SteeringOffset * sideSign) * angle;
                InputBrakeAmount = brake * BrakeCoefLoaded + handBrake * HandbrakeCoefLoaded;
            }

            public void ComputeDwtdw(float dt, bool wheelsDisabled)
            {
                if (wheelsDisabled)
                {
                    IsGrounded = false;
                    CalcSuspensionForce(-SuspensionExtent, false, 0f, dt);
                    SuspensionForceCopy = 0f;
                    return;
                }

                Quaternion steer = SteeringLimit == 0f
                    ? Quaternion.identity
                    : Quaternion.AngleAxis(SteerAmount * Mathf.Rad2Deg, Vector3.up);

                Vector3 localCenter = Center;
                if (SteeringLimit != 0f && Center.x != 0f)
                {
                    float offset = Mathf.Sign(Center.x) * Width * 0.5f;
                    localCenter.x -= offset;
                    localCenter += steer * (Vector3.right * offset);
                }

                Vector3 origin = CarTransform.TransformPoint(localCenter);
                Quaternion worldRot = CarTransform.rotation * steer;
                Vector3 wheelUp = worldRot * Vector3.up;
                Vector3 wheelRight = worldRot * Vector3.right;

                float above = SuspensionLimit + 0.30f;
                float below = SuspensionExtent + Radius;
                float rayLength = above + below;
                Vector3 rayStart = origin + wheelUp * above;

                // Self-ignoring, trigger-ignoring non-alloc raycast
                IsGrounded = TryRaycastGround(rayStart, -wheelUp, rayLength, out RaycastHit hit);
                bool upsideDownOrVertical = false;
                float normalDotWheelUp = 0f;

                if (IsGrounded)
                {
                    normalDotWheelUp = Vector3.Dot(hit.normal, wheelUp);
                    if (normalDotWheelUp < 0.02f)
                    {
                        IsGrounded = false;
                    }
                    else
                    {
                        LastSurfaceNormal = hit.normal;
                        ContactPoint = hit.point;
                        LastHitCollider = hit.collider;
                        RearwardsDirection = Vector3.Cross(LastSurfaceNormal, wheelRight);
                        if (RearwardsDirection.sqrMagnitude < 0.02f)
                        {
                            IsGrounded = false;
                        }
                        else
                        {
                            RearwardsDirection.Normalize();
                            SidewaysDirection = Vector3.Cross(RearwardsDirection, LastSurfaceNormal);
                            upsideDownOrVertical = Mathf.Abs(LastSurfaceNormal.y) < 0.001f;
                        }
                    }
                }

                if (!IsGrounded)
                {
                    LastHitCollider = null;
                    CalcSuspensionForce(-SuspensionExtent, false, 0f, dt);
                    SuspensionForceCopy = CurrentSuspensionForce;
                    return;
                }

                Vector3 pointVelocity = ICS.GetLocalFilteredVelocity2(ContactPoint, dt);
                WheelSpaceVelocity = new Vector3(
                    Vector3.Dot(pointVelocity, SidewaysDirection),
                    Vector3.Dot(pointVelocity, -RearwardsDirection),
                    Vector3.Dot(pointVelocity, LastSurfaceNormal));

                MotorAdjustedForwardVelocity = RotationRate * Radius + WheelSpaceVelocity.y;

                MaterialFriction = upsideDownOrVertical ? 0f : Owner.WeatherFriction;
                if (MaterialFriction < 1f && MaterialFriction > 0f)
                {
                    float h = Owner.CarFrictionHandling;
                    MaterialFriction = h >= 1f
                        ? MaterialFriction / h
                        : (1f - MaterialFriction) * (1f - h) + MaterialFriction;
                }

                float compression = above + Radius - hit.distance;
                CalcSuspensionForce(compression, true, normalDotWheelUp, dt);
                SuspensionForceCopy = CurrentSuspensionForce;
            }

            private bool TryRaycastGround(Vector3 origin, Vector3 dir, float maxDist, out RaycastHit bestHit)
            {
                int count = Physics.RaycastNonAlloc(origin, dir, RayHits, maxDist, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
                float bestDist = float.PositiveInfinity;
                bestHit = default;
                bool found = false;
                Transform ownRoot = CarTransform.root;

                for (int i = 0; i < count; i++)
                {
                    Collider c = RayHits[i].collider;
                    if (c == null || c.transform.root == ownRoot) continue;
                    if (RayHits[i].distance < bestDist)
                    {
                        bestDist = RayHits[i].distance;
                        bestHit = RayHits[i];
                        found = true;
                    }
                }
                return found;
            }

            private void CalcSuspensionForce(float compression, bool grounded, float normalDotWheelUp, float dt)
            {
                float invDt = 1f / dt;
                float lastTravel = TargetSuspensionTravel;
                BottomedOut = false;

                float droopLimit = -SuspensionExtent;
                bool atDroopLimit;

                if (grounded)
                {
                    TargetSuspensionTravel = compression;
                    if (compression >= droopLimit)
                    {
                        atDroopLimit = false;
                    }
                    else
                    {
                        TargetSuspensionTravel = droopLimit;
                        atDroopLimit = true;
                    }
                }
                else
                {
                    TargetSuspensionTravel = droopLimit;
                    atDroopLimit = true;
                }

                float rate = Mathf.Clamp((TargetSuspensionTravel - lastTravel) * invDt, -10f, 10f);
                SuspensionCompressionRate = rate;

                float progression = SuspensionRestingPosition * TargetSuspensionTravel + 1f;
                float force = (TargetSuspensionTravel * SuspensionMaxForce + rate * SuspensionDampForce) * progression + NormalLoad;
                CurrentSuspensionForce = force;

                if (force < 0f)
                {
                    CurrentSuspensionForce = 0f;
                    float k = dt * SuspensionMaxForce;
                    float relaxed = (lastTravel * SuspensionDampForce - k * SuspensionExtent) / (k + SuspensionDampForce);
                    TargetSuspensionTravel = relaxed;
                    SuspensionCompressionRate = (relaxed - lastTravel) * invDt;
                    DampingCoefficient = 0f;
                    return;
                }

                bool didBottomOut = false;
                float bottomOutForce = 0f;
                float bottomOutJacobian = 0f;

                if (TargetSuspensionTravel > SuspensionLimit)
                {
                    float impulse = CalcCollisionNoFriction(LastSurfaceNormal, WheelSpaceVelocity.z, ContactPoint);
                    didBottomOut = true;
                    bottomOutForce = invDt * impulse * 0.25f;
                    bottomOutJacobian = Mathf.Abs(WheelSpaceVelocity.z) > 1e-6f
                        ? -(bottomOutForce / WheelSpaceVelocity.z)
                        : 0f;

                    const float slop = 0.005f;
                    const float beta = 0.15f;
                    float overlap = (TargetSuspensionTravel - SuspensionLimit) * normalDotWheelUp;
                    float residual = Mathf.Max(0f, overlap - slop);
                    if (residual > 0f)
                        ICS.CalcNetPush(LastSurfaceNormal * (residual * beta));

                    BottomedOut = true;
                    TargetSuspensionTravel = SuspensionLimit;
                    RecomputeForceAfterClamp(lastTravel, invDt);
                }
                else if (droopLimit > TargetSuspensionTravel)
                {
                    TargetSuspensionTravel = droopLimit;
                    RecomputeForceAfterClamp(lastTravel, invDt);
                }
                else if (!atDroopLimit)
                {
                    DampingCoefficient = Mathf.Abs(normalDotWheelUp) > 1e-6f
                        ? dt * SuspensionMaxForce / normalDotWheelUp + progression * SuspensionDampForce
                        : 0f;
                    return;
                }

                DampingCoefficient = 0f;
                if (didBottomOut)
                {
                    CurrentSuspensionForce += bottomOutForce;
                    DampingCoefficient = bottomOutJacobian;
                }
            }

            private void RecomputeForceAfterClamp(float lastTravel, float invDt)
            {
                float progression = SuspensionRestingPosition * TargetSuspensionTravel + 1f;
                float rate = Mathf.Clamp((TargetSuspensionTravel - lastTravel) * invDt, -10f, 10f);
                SuspensionCompressionRate = rate;
                CurrentSuspensionForce = (TargetSuspensionTravel * SuspensionMaxForce + rate * SuspensionDampForce) * progression + NormalLoad;
            }

            public float ComputeFriction(float slip, out float visual)
            {
                float s = Mathf.Abs(slip);
                float muStatic = StaticFric * MaterialFriction;
                float muSliding = SlidingFric * MaterialFriction;

                float mu = (OptimumSlipPercent + OptimumSlipPercent - s) * InvSquaredOptimumSlipPercent * muStatic * s;

                if (s <= OptimumSlipPercent)
                {
                    visual = s * 0.5f / OptimumSlipPercent;
                }
                else if (muSliding >= mu)
                {
                    mu = muSliding;
                    visual = 1f;
                }
                else
                {
                    float denom = Mathf.Max(0.001f, muStatic - muSliding);
                    visual = ((mu - muSliding) * 0.5f + muStatic - mu) / denom;
                }

                return Mathf.Max(mu, 0f);
            }

            public float GetVisualDispVert()
            {
                float max = Radius * 0.30f;
                float sag = Radius * 0.05f * CurrentSuspensionForce / Mathf.Max(1f, NormalLoad);
                if (sag < 0f) return 0f;
                return sag <= max ? sag : max;
            }

            public void Update(Vector3 lastBodyVelocity, Vector3 lastBodyAngularVelocity, float dt, bool wheelsDisabled)
            {
                float invDt = 1f / dt;
                AccumulatedForce = Vector3.zero;
                AccumulatedTorque = Vector3.zero;

                if (!IsGrounded || wheelsDisabled)
                {
                    LastGroundedStatus = false;
                    LastSlippage = 0f;
                    MajorlySlipping = false;
                    CurrentTireDispLat = 0f;
                    CurrentTireDispLong = 0f;
                    LongForceRadScaled = 0f;
                    LatForce = 0f;
                    LongForce = 0f;
                    UpdateVisualTransform(dt);
                    return;
                }

                LastGroundedStatus = true;

                if (DampingCoefficient > 0f)
                {
                    Vector3 predicted = TargetSuspensionTravel >= SuspensionLimit
                        ? Vector3.zero
                        : LastSurfaceNormal * (SuspensionMaxForce * SuspensionCompressionRate * dt);
                    ICS.AccumulateContact(predicted, ContactPoint, DampingCoefficient, LastSurfaceNormal);
                }

                float wheelSurfaceSpeed = RotationRate * Radius;

                if (WheelSpaceVelocity.x == 0f)
                {
                    LatSlipPercent = 0f;
                }
                else
                {
                    float absLong = Mathf.Abs(WheelSpaceVelocity.y);
                    LatSlipPercent = Mathf.Abs(WheelSpaceVelocity.x) > absLong
                        ? Mathf.Sign(WheelSpaceVelocity.x)
                        : WheelSpaceVelocity.x / absLong;
                }

                MotorAdjustedForwardVelocity = wheelSurfaceSpeed + WheelSpaceVelocity.y;

                if (MotorAdjustedForwardVelocity == 0f)
                {
                    LongSlipPercent = 0f;
                }
                else
                {
                    float absLong = Mathf.Abs(WheelSpaceVelocity.y);
                    LongSlipPercent = absLong < Mathf.Abs(MotorAdjustedForwardVelocity)
                        ? Mathf.Sign(MotorAdjustedForwardVelocity)
                        : MotorAdjustedForwardVelocity / absLong;
                }

                float longDisp = Mathf.Sign(MotorAdjustedForwardVelocity) * SuspensionForceCopy / DispLimitLongLoaded;
                float latDisp = Mathf.Sign(WheelSpaceVelocity.x) * SuspensionForceCopy / DispLimitLatLoaded;

                float posDeltaX = dt * WheelSpaceVelocity.x;
                float posDeltaY = dt * MotorAdjustedForwardVelocity;
                float muStatic = StaticFric * MaterialFriction;

                float longFriction = muStatic;
                float longFrictionDisp = muStatic * longDisp;
                float longVisual = 0f;
                bool longSkipped = false;

                if (Mathf.Abs(LongSlipPercent) > OptimumSlipPercent)
                {
                    if (posDeltaY <= 0f)
                    {
                        if (CurrentTireDispLong > longFrictionDisp && longFrictionDisp - CurrentTireDispLong <= posDeltaY)
                            longSkipped = true;
                    }
                    else
                    {
                        if (CurrentTireDispLong < longFrictionDisp && longFrictionDisp - CurrentTireDispLong >= posDeltaY)
                            longSkipped = true;
                    }
                }
                if (!longSkipped)
                {
                    longFriction = ComputeFriction(LongSlipPercent, out longVisual);
                    longFrictionDisp = longFriction * longDisp;
                }

                float latFriction = muStatic;
                float latFrictionDisp = muStatic * latDisp;
                float latVisual = 0f;
                bool latSkipped = false;

                if (Mathf.Abs(LatSlipPercent) > OptimumSlipPercent)
                {
                    if (posDeltaX <= 0f)
                    {
                        if (CurrentTireDispLat > latFrictionDisp && latFrictionDisp - CurrentTireDispLat <= posDeltaX)
                            latSkipped = true;
                    }
                    else
                    {
                        if (CurrentTireDispLat < latFrictionDisp && latFrictionDisp - CurrentTireDispLat >= posDeltaX)
                            latSkipped = true;
                    }
                }
                if (!latSkipped)
                {
                    latFriction = ComputeFriction(LatSlipPercent, out latVisual);
                    latFrictionDisp = latFriction * latDisp;
                }

                float absLongSlip = Mathf.Abs(LongSlipPercent);
                float absLatSlip = Mathf.Abs(LatSlipPercent);
                bool longDominates = absLongSlip >= absLatSlip;
                float dominantSlip = longDominates ? absLongSlip : absLatSlip;

                float effectiveMu;
                if (dominantSlip < OptimumSlipPercent)
                {
                    effectiveMu = muStatic;
                }
                else if (longDominates)
                {
                    effectiveMu = longFriction;
                    if (latFriction > longFriction)
                        latFrictionDisp = longFriction * latDisp;
                }
                else
                {
                    effectiveMu = latFriction;
                    if (longFriction > latFriction)
                        longFrictionDisp = latFriction * longDisp;
                }

                float relax = Mathf.Abs(wheelSurfaceSpeed) * dt * LRelaxCoef;

                float longRateForDamper;
                bool longStuck;
                float longNext = posDeltaY + CurrentTireDispLong;
                if (posDeltaY >= 0f)
                {
                    if (longFrictionDisp >= longNext)
                    {
                        CurrentTireDispLong = longNext;
                        longRateForDamper = posDeltaY;
                        longStuck = true;
                    }
                    else
                    {
                        float relaxed = CurrentTireDispLong - relax;
                        if (longFrictionDisp > relaxed) relaxed = longFrictionDisp;
                        CurrentTireDispLong = relaxed;
                        longRateForDamper = 0f;
                        longStuck = false;
                    }
                }
                else
                {
                    if (longFrictionDisp <= longNext)
                    {
                        CurrentTireDispLong = longNext;
                        longRateForDamper = posDeltaY;
                        longStuck = true;
                    }
                    else
                    {
                        float relaxed = relax + CurrentTireDispLong;
                        if (longFrictionDisp < relaxed) relaxed = longFrictionDisp;
                        CurrentTireDispLong = relaxed;
                        longRateForDamper = 0f;
                        longStuck = false;
                    }
                }

                float latRateForDamper;
                bool latStuck;
                float latNext = posDeltaX + CurrentTireDispLat;
                if (posDeltaX < 0f)
                {
                    if (latFrictionDisp <= latNext)
                    {
                        CurrentTireDispLat = latNext;
                        latRateForDamper = posDeltaX;
                        latStuck = true;
                    }
                    else
                    {
                        float relaxed = relax + CurrentTireDispLat;
                        if (latFrictionDisp < relaxed) relaxed = latFrictionDisp;
                        CurrentTireDispLat = relaxed;
                        latRateForDamper = 0f;
                        latStuck = false;
                    }
                }
                else
                {
                    if (latFrictionDisp < latNext)
                    {
                        float relaxed = CurrentTireDispLat - relax;
                        if (latFrictionDisp > relaxed) relaxed = latFrictionDisp;
                        CurrentTireDispLat = relaxed;
                        latRateForDamper = 0f;
                        latStuck = false;
                    }
                    else
                    {
                        CurrentTireDispLat = latNext;
                        latRateForDamper = posDeltaX;
                        latStuck = true;
                    }
                }

                LatForce = -(CurrentTireDispLat * DispLimitLatLoaded) - latRateForDamper * invDt * DampCoefLatLoaded;
                LongForce = -(DispLimitLongLoaded * CurrentTireDispLong) - longRateForDamper * invDt * DampCoefLongLoaded;

                float forceSq = LatForce * LatForce + LongForce * LongForce;
                float maxForce = effectiveMu * SuspensionForceCopy;
                float maxForceSq = maxForce * maxForce;

                if (forceSq > maxForceSq && forceSq > 1e-12f)
                {
                    bool longClean = longStuck || absLongSlip <= OptimumSlipPercent;
                    bool latClean = latStuck || absLatSlip <= OptimumSlipPercent;

                    if (longClean && latClean)
                    {
                        float scale = Mathf.Sqrt(maxForceSq / forceSq);
                        LatForce *= scale;
                        LongForce *= scale;
                    }
                    else
                    {
                        float slipSq = MotorAdjustedForwardVelocity * MotorAdjustedForwardVelocity
                                     + WheelSpaceVelocity.x * WheelSpaceVelocity.x;
                        if (slipSq > 1e-12f)
                        {
                            float scale = Mathf.Sqrt(maxForceSq / slipSq);
                            LatForce = -scale * WheelSpaceVelocity.x;
                            LongForce = -scale * MotorAdjustedForwardVelocity;
                        }
                    }
                }

                if (longStuck)
                    LastSlippage = latStuck ? 0f : latVisual;
                else if (latStuck)
                    LastSlippage = longVisual;
                else
                    LastSlippage = Mathf.Max(longVisual, latVisual);

                MajorlySlipping = LastSlippage > 0.5f;
                LongForceRadScaled = LongForce * Radius;

                // Default road asphalt has MaterialDrag = 0 in AGE / mmclone_v2 (LevelMaterialManager.Init),
                // so tire drag only activates on off-road surfaces (sand/grass/snow) when surface materials are wired.
                const float materialDrag = 0f;
                float latDrag = -(Mathf.Abs(WheelSpaceVelocity.x) * TireDragCoefLat * SuspensionForceCopy * WheelSpaceVelocity.x * materialDrag);
                float longDrag = Mathf.Abs(WheelSpaceVelocity.y) * TireDragCoefLong * SuspensionForceCopy * WheelSpaceVelocity.y * materialDrag;

                Vector3 force = LastSurfaceNormal * CurrentSuspensionForce;
                force += SidewaysDirection * (LatForce + latDrag);
                force += RearwardsDirection * (-LongForce + longDrag);

                Vector3 r = ContactPoint - ICS.Body.worldCenterOfMass;
                AccumulatedForce += force;
                AccumulatedTorque += Vector3.Cross(r, force);

                UpdateVisualTransform(dt);
            }

            private void UpdateVisualTransform(float dt)
            {
                if (CamberLimit > 0f && Center.x != 0f)
                    CamberAmount = Mathf.Sign(Center.x) * TargetSuspensionTravel * CamberLimit;
                else
                    CamberAmount = 0f;

                AccumulatedRotation = Mathf.Repeat(AccumulatedRotation + dt * RotationRate, 2f * Mathf.PI);

                Quaternion steer = SteeringLimit == 0f
                    ? Quaternion.identity
                    : Quaternion.AngleAxis(SteerAmount * Mathf.Rad2Deg, Vector3.up);

                Vector3 localHub = Center;
                if (SteeringLimit != 0f && Center.x != 0f)
                {
                    float offset = Mathf.Sign(Center.x) * Width * 0.5f;
                    localHub.x -= offset;
                    localHub += steer * (Vector3.right * offset);
                }

                float visualTravel = TargetSuspensionTravel - GetVisualDispVert();
                LocalPosition = localHub + (steer * Vector3.up) * visualTravel;

                Quaternion rot = steer;
                if (CamberLimit > 0f && CamberAmount != 0f)
                    rot *= Quaternion.AngleAxis(CamberAmount * Mathf.Rad2Deg, Vector3.forward);
                rot *= Quaternion.AngleAxis(-AccumulatedRotation * Mathf.Rad2Deg, Vector3.right);
                if (WobbleAmount != 0f)
                    rot *= Quaternion.AngleAxis(WobbleAmount * Mathf.Rad2Deg, Vector3.forward);

                LocalRotation = rot;
            }

            private float InverseEffectiveMass(Vector3 normal, Vector3 point)
            {
                Rigidbody body = ICS.Body;
                Vector3 r = point - body.worldCenterOfMass;
                Vector3 rCrossN = Vector3.Cross(r, normal);

                Quaternion toPrincipal = body.rotation * body.inertiaTensorRotation;
                Vector3 local = Quaternion.Inverse(toPrincipal) * rCrossN;
                Vector3 t = body.inertiaTensor;
                local = new Vector3(
                    t.x > 1e-6f ? local.x / t.x : 0f,
                    t.y > 1e-6f ? local.y / t.y : 0f,
                    t.z > 1e-6f ? local.z / t.z : 0f);

                return 1f / Mathf.Max(1f, body.mass) + Vector3.Dot(Vector3.Cross(toPrincipal * local, r), normal);
            }

            private float CalcCollisionNoFriction(Vector3 normal, float normalVelocity, Vector3 point)
            {
                if (normalVelocity >= 0f) return 0f;
                float invEff = InverseEffectiveMass(normal, point);
                return invEff <= 1e-9f ? 0f : -normalVelocity / invEff;
            }
        }

        // =========================================================================
        // VehAero
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehAero.cs
        // =========================================================================
        private sealed class AuthenticAero
        {
            public AuthenticMM2PhysicsEngine Owner;
            public Vector3 AngCDamp;
            public Vector3 AngVelDamp;
            public Vector3 AngVel2Damp;
            public float Drag;
            public float Down;

            public void ApplyConfig(MM2CarSimConfig cfg)
            {
                bool hasAuthoredCarSim = cfg.RawMass > 100f;
                AngCDamp = cfg.HasAuthoredAeroAngCDamp
                    ? cfg.RawAeroAngCDamp
                    : (hasAuthoredCarSim ? Vector3.zero : cfg.AeroAngCDamp);
                AngVelDamp = cfg.AeroAngVelDamp;
                AngVel2Damp = cfg.HasAuthoredAeroAngVel2Damp
                    ? cfg.RawAeroAngVel2Damp
                    : (hasAuthoredCarSim ? Vector3.zero : cfg.AeroAngVel2Damp);
                Drag = cfg.AeroDrag;
                Down = cfg.AeroDown;
            }

            public void Update(float dt)
            {
                Rigidbody body = Owner.Body;
                Transform tf = Owner.Transform;
                if (body == null || tf == null) return;

                float invDt = 1f / dt;
                Vector3 w = body.angularVelocity;
                Vector3 local = new Vector3(
                    Vector3.Dot(tf.right, w),
                    Vector3.Dot(tf.up, w),
                    Vector3.Dot(tf.forward, w));

                Vector3 damp = new Vector3(
                    local.x == 0f ? 0f : -(Mathf.Sign(local.x) * AngCDamp.x),
                    local.y == 0f ? 0f : -(Mathf.Sign(local.y) * AngCDamp.y),
                    local.z == 0f ? 0f : -(Mathf.Sign(local.z) * AngCDamp.z));

                damp.x -= local.x * AngVelDamp.x + Mathf.Abs(local.x) * local.x * AngVel2Damp.x;
                damp.y -= local.y * AngVelDamp.y + Mathf.Abs(local.y) * local.y * AngVel2Damp.y;
                damp.z -= local.z * AngVelDamp.z + Mathf.Abs(local.z) * local.z * AngVel2Damp.z;

                if (Mathf.Abs(local.x) < Mathf.Abs(damp.x) * dt) damp.x = -(invDt * local.x);
                if (Mathf.Abs(local.y) < Mathf.Abs(damp.y) * dt) damp.y = -(invDt * local.y);
                if (Mathf.Abs(local.z) < Mathf.Abs(damp.z) * dt) damp.z = -(invDt * local.z);

                if (Mathf.Abs(w.x) < 1f) damp.x *= Mathf.Abs(w.x);
                if (Mathf.Abs(w.y) < 1f) damp.y *= Mathf.Abs(w.y);
                if (Mathf.Abs(w.z) < 1f) damp.z *= Mathf.Abs(w.z);

                Vector3 inertia = body.inertiaTensor;
                Vector3 scaled = new Vector3(damp.x * inertia.x, damp.y * inertia.y, damp.z * inertia.z);
                Vector3 worldTorque = tf.right * scaled.x + tf.up * scaled.y + tf.forward * scaled.z;
                body.AddTorque(worldTorque, ForceMode.Force);

                float speed = Owner.Speed;
                body.AddForce(body.linearVelocity * -(speed * Drag), ForceMode.Force);
                body.AddForce(tf.up * -(speed * speed * Down), ForceMode.Force);
            }
        }

        // =========================================================================
        // VehAxle
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehAxle.cs
        // =========================================================================
        private sealed class AuthenticAxle
        {
            public float TorqueCoef;
            public float DampCoef;
            private float scaledTorqueCoef;
            private float scaledDampCoef;
            private float invLateralArm = 1f;
            private AuthenticMM2PhysicsEngine owner;
            private AuthenticWheel leftWheel;
            private AuthenticWheel rightWheel;

            public void ApplyConfig(float torqueCoef, float dampCoef)
            {
                TorqueCoef = torqueCoef;
                DampCoef = dampCoef;
            }

            public void Init(AuthenticMM2PhysicsEngine ownerEngine, AuthenticWheel left, AuthenticWheel right)
            {
                owner = ownerEngine;
                bool swap = left.Center.x > right.Center.x;
                leftWheel = swap ? right : left;
                rightWheel = swap ? left : right;

                float halfTrack = (leftWheel.Center.x - rightWheel.Center.x) * 0.5f;
                invLateralArm = Mathf.Abs(halfTrack) > 1e-4f ? 1f / halfTrack : 1f;
                ComputeConstants();
            }

            public void ComputeConstants()
            {
                if (owner == null || owner.Body == null)
                {
                    scaledTorqueCoef = 0f;
                    scaledDampCoef = 0f;
                    return;
                }
                float rollInertia = owner.Body.inertiaTensor.z;
                scaledTorqueCoef = TorqueCoef * rollInertia;
                scaledDampCoef = 2f * Mathf.Sqrt(Mathf.Max(scaledTorqueCoef * rollInertia, 0f)) * DampCoef;
            }

            public void Update()
            {
                if (leftWheel == null || rightWheel == null || owner == null || owner.Body == null) return;

                float leftPos = leftWheel.TargetSuspensionTravel - leftWheel.GetVisualDispVert();
                float rightPos = rightWheel.TargetSuspensionTravel - rightWheel.GetVisualDispVert();
                float travelDiff = leftPos - rightPos;

                if (scaledTorqueCoef != 0f)
                {
                    float rateDiff = leftWheel.SuspensionCompressionRate - rightWheel.SuspensionCompressionRate;
                    float appliedTorque = -(rateDiff * scaledDampCoef + travelDiff * scaledTorqueCoef);
                    owner.Body.AddTorque(owner.Transform.forward * appliedTorque, ForceMode.Force);
                }

                if (leftWheel.CamberLimit < 0f || rightWheel.CamberLimit < 0f)
                {
                    float rollAngle = travelDiff * invLateralArm * 0.5f;
                    leftWheel.CamberAmount = rollAngle;
                    rightWheel.CamberAmount = rollAngle;
                }
            }

            public void Reset() { }
        }

        // =========================================================================
        // VehGyro
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehGyro.cs
        // =========================================================================
        private sealed class AuthenticGyro
        {
            public const int FlagHandBrake = 0x10000;
            public const int FlagDrift = 0x20000;
            public const int FlagBrake = 0x40000;

            public int Flags = FlagDrift;
            public float Drift;
            public float Spin180;
            public float Reverse180;
            public float Pitch;
            public float Roll;

            private AuthenticMM2PhysicsEngine owner;

            public void Init(AuthenticMM2PhysicsEngine ownerEngine, MM2CarSimConfig cfg)
            {
                owner = ownerEngine;
                bool hasAuthoredCarSim = cfg.RawMass > 100f;
                if (cfg.HasAuthoredGyro)
                {
                    Drift = cfg.RawGyroDrift;
                    Spin180 = cfg.RawGyroSpin180;
                    Reverse180 = cfg.RawGyroReverse180;
                    Pitch = cfg.RawGyroPitch;
                    Roll = cfg.RawGyroRoll;
                }
                else if (hasAuthoredCarSim)
                {
                    // Vehicle has a .vehcarsim but no .vehGyro file: AGE / mmclone_v2 defaults all assists to 0.
                    Drift = 0f;
                    Spin180 = 0f;
                    Reverse180 = 0f;
                    Pitch = 0f;
                    Roll = 0f;
                }
                else
                {
                    Drift = cfg.GyroDrift;
                    Spin180 = cfg.GyroSpin180;
                    Reverse180 = cfg.GyroReverse180;
                    Pitch = cfg.GyroPitch;
                    Roll = cfg.GyroRoll;
                }
                Flags = FlagDrift;
            }

            public void Reset()
            {
                Flags &= ~(FlagHandBrake | FlagBrake);
            }

            public void Update()
            {
                Rigidbody body = owner.Body;
                Transform tf = owner.Transform;
                if (body == null || tf == null) return;

                Vector3 inertia = body.inertiaTensor;
                // Integer division: 1 when all 4 wheels are down, 0 otherwise (matches retail AGE vehGyro)
                float ground = owner.OnGround() / 4;
                float shaft = -owner.PrimaryDrivetrain.Rate;

                if ((Flags & FlagDrift) != 0 && Drift > 0f)
                {
                    float steer = owner.GetSSSFactor(owner.Speed) * owner.SteeringInput;
                    float yaw = ground * (Mathf.Abs(steer) * steer) * shaft * (inertia.y * Drift);
                    body.AddTorque(tf.up * yaw, ForceMode.Force);
                }

                if ((Flags & FlagHandBrake) != 0 && (Spin180 > 0f || Reverse180 > 0f))
                {
                    float coef = owner.PrimaryDrivetrain.Rate >= 0f ? Reverse180 : Spin180;
                    float steer = owner.SteeringInput;
                    float yaw = ground * steer * shaft * inertia.y * coef;
                    body.AddTorque(tf.up * yaw, ForceMode.Force);
                }

                if ((Flags & FlagBrake) != 0 && (Pitch > 0f || Roll > 0f))
                {
                    float brake = owner.BrakeInput;
                    float authority = (1f - ground) * (brake * brake);

                    float pitchTorque = inertia.x * Pitch * authority * tf.forward.y;
                    body.AddTorque(tf.right * pitchTorque, ForceMode.Force);

                    float rollTorque = -(authority * (Roll * inertia.z)) * tf.right.y;
                    body.AddTorque(tf.forward * rollTorque, ForceMode.Force);
                }
            }
        }

        // =========================================================================
        // VehStuck
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Vehicle/VehStuck.cs
        // =========================================================================
        private sealed class AuthenticStuck
        {
            private enum StuckState { Idle = 0, Impacted = 1, Pegged = 2, Righting = 3, Snap = 4 }

            private AuthenticMM2PhysicsEngine owner;
            private float posThreshSqr;
            private float moveThreshSqr;
            private float timeThresh = 0.30f;
            private float turn = 1.57f;
            private float rotation = 0.39f;
            private float translation = 0.10f;

            private StuckState state = StuckState.Idle;
            private float stuckTime;
            private Vector3 lastImpactPos;

            public void Init(AuthenticMM2PhysicsEngine ownerEngine, MM2CarSimConfig cfg)
            {
                owner = ownerEngine;
                posThreshSqr = cfg.StuckPosThresh * cfg.StuckPosThresh;
                moveThreshSqr = cfg.StuckMoveThresh * cfg.StuckMoveThresh;
                timeThresh = cfg.StuckTimeThresh;
                turn = cfg.StuckTurn;
                rotation = cfg.StuckRotation;
                translation = cfg.StuckTranslation;
                Reset();
            }

            public void Reset()
            {
                state = StuckState.Idle;
                stuckTime = 0f;
            }

            public void Impact()
            {
                if (state != StuckState.Idle || owner == null || owner.Body == null) return;
                lastImpactPos = owner.Body.position;
                state = StuckState.Impacted;
            }

            private bool IsPegged()
            {
                return owner.Engine.AIThrottle * 0.75f < owner.Engine.ThrottleInput
                    && Mathf.Abs(owner.SteeringInput) > 0.5f;
            }

            public void Update(float dt)
            {
                if (state == StuckState.Idle || owner == null || owner.Body == null) return;

                Rigidbody body = owner.Body;
                Vector3 pos = body.position;
                if ((lastImpactPos - pos).sqrMagnitude > moveThreshSqr)
                {
                    Reset();
                    return;
                }

                switch (state)
                {
                    case StuckState.Impacted:
                        stuckTime += dt;
                        float dx = lastImpactPos.x - pos.x;
                        float dz = lastImpactPos.z - pos.z;
                        bool nearImpact = (dx * dx + dz * dz) <= posThreshSqr;
                        bool timedOut = stuckTime >= timeThresh;

                        if (nearImpact && owner.OnGround() == 0 && timedOut && (translation > 0f || rotation > 0f))
                        {
                            state = rotation <= 0f ? StuckState.Snap : StuckState.Righting;
                            return;
                        }
                        if (nearImpact && timedOut && IsPegged())
                        {
                            state = StuckState.Pegged;
                            return;
                        }
                        if (stuckTime > timeThresh) Reset();
                        break;

                    case StuckState.Pegged:
                        if (!IsPegged()) { Reset(); return; }
                        float steer = owner.SteeringInput;
                        float rate = Mathf.Abs(steer) * turn * steer;
                        if (owner.Transmission.CurrentGear == 0) rate = -rate;
                        body.rotation = Quaternion.AngleAxis(dt * rate * Mathf.Rad2Deg, Vector3.up) * body.rotation;
                        break;

                    case StuckState.Righting:
                        if ((body.rotation * Vector3.up).y > 0.7f) { Reset(); return; }
                        float rSteer = owner.SteeringInput;
                        float mass = body.mass;
                        body.AddForce(Vector3.up * (Mathf.Abs(rSteer) * mass * translation), ForceMode.Impulse);
                        body.AddTorque((body.rotation * Vector3.forward) * (rSteer * mass * rotation), ForceMode.Impulse);
                        owner.Engine.ThrottleInput = 0f;
                        owner.BrakeInput = 1f;
                        break;

                    case StuckState.Snap:
                        Vector3 fwd = body.rotation * Vector3.forward;
                        Vector3 flat = new Vector3(fwd.x, 0f, fwd.z);
                        if (flat.sqrMagnitude < 1e-6f) flat = Vector3.forward;
                        body.rotation = Quaternion.LookRotation(flat.normalized, Vector3.up);
                        body.position = body.position + Vector3.up * translation;
                        Reset();
                        break;
                }
            }
        }

        // =========================================================================
        // MMDiscreteInputFilter
        // Source: https://github.com/Dummiesman/mmclone_v2/blob/658143e4f16cd47caff80c9e5f1094458cfec04b/Assets/Scripts/Input/InputFilters.cs
        // =========================================================================
        private sealed class AuthenticDiscreteSteerFilter
        {
            public float SpeedBaseLow = 5f;
            public float SpeedBaseHi = 44.6f;
            public float DeltaOutLo = 3.5f;
            public float DeltaOutHi = 2.5f;
            public float DeltaInLo = 2.5f;
            public float DeltaInHi = 1.5f;
            public float FilterLo = 2.0f;
            public float FilterHi = 1.0f;

            private float valuePreFilter;
            public float Value { get; private set; }

            public void ApplyConfig(MM2CarSimConfig cfg)
            {
                SpeedBaseLow = cfg.SpeedBaseLow;
                SpeedBaseHi = Mathf.Max(SpeedBaseLow + 1f, cfg.SpeedBaseHi);
                DeltaOutLo = cfg.DiscreteSteeringDeltaOutLo;
                DeltaOutHi = cfg.DiscreteSteeringDeltaOutHi;
                DeltaInLo = cfg.DiscreteSteeringDeltaInLo;
                DeltaInHi = cfg.DiscreteSteeringDeltaInHi;
                FilterLo = cfg.DiscreteSteeringFilterLo;
                FilterHi = cfg.DiscreteSteeringFilterHi;
            }

            public void Reset()
            {
                valuePreFilter = 0f;
                Value = 0f;
            }

            public void Update(float speed, float steerInput, float dt)
            {
                steerInput = Mathf.Clamp(steerInput, -1f, 1f);
                float t = Mathf.Clamp01((speed - SpeedBaseLow) / Mathf.Max(1f, SpeedBaseHi - SpeedBaseLow));
                float filter = Mathf.Lerp(FilterLo, FilterHi, t);

                bool returning = Mathf.Abs(steerInput) < Mathf.Abs(valuePreFilter) ||
                                 (steerInput != 0f && valuePreFilter != 0f && Mathf.Sign(steerInput) != Mathf.Sign(valuePreFilter));
                float delta = returning ? Mathf.Lerp(DeltaInLo, DeltaInHi, t) : Mathf.Lerp(DeltaOutLo, DeltaOutHi, t);

                if (valuePreFilter < steerInput)
                {
                    valuePreFilter = Mathf.Min(steerInput, valuePreFilter + dt * delta);
                }
                else
                {
                    valuePreFilter = Mathf.Max(steerInput, valuePreFilter - dt * delta);
                }

                float absV = Mathf.Abs(valuePreFilter);
                Value = absV > 1e-5f ? Mathf.Pow(absV, filter) * Mathf.Sign(valuePreFilter) : 0f;
            }
        }
    }
}
