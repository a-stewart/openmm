using System;
using UnityEngine;

namespace MM2.Vehicle
{
    /// <summary>
    /// Selectable vehicle physics backend for Open Madness.
    /// </summary>
    public enum VehiclePhysicsEngineType
    {
        /// <summary>
        /// Open Madness hybrid WheelCollider + arcade cornering/curb-assist physics.
        /// </summary>
        Arcade = 0,

        /// <summary>
        /// Authentic Midtown Madness 2 / Angel Game Engine brush-tire, raycast suspension,
        /// coupled drivetrain, and implicit contact-solver physics (ported from mmclone_v2).
        /// </summary>
        AuthenticMM2 = 1
    }

    /// <summary>
    /// Per-wheel geometry mount in vehicle local space (+Z forward, +X right, +Y up).
    /// </summary>
    [Serializable]
    public struct VehicleWheelMount
    {
        public Vector3 LocalPosition;
        public float Radius;
        public float Width;

        public VehicleWheelMount(Vector3 localPosition, float radius, float width)
        {
            LocalPosition = localPosition;
            Radius = radius;
            Width = width;
        }
    }

    /// <summary>
    /// Shared per-step driver and environment inputs passed into an <see cref="IVehiclePhysicsEngine"/>.
    /// </summary>
    public struct VehiclePhysicsInput
    {
        public float RawSteer;          // [-1, +1], +1 = right
        public bool IsAnalogWheel;      // True when driven by a racing wheel (bypasses keyboard discrete ramp)
        public float Throttle;          // [-1, +1], +1 = forward, -1 = brake/reverse (0 when locked)
        public float RawThrottle;       // Unclamped player throttle even during countdown hold (for neutral revving)
        public bool Handbrake;
        public bool IsInputLocked;
        public bool IsCountdownHold;
        public bool IsTotaled;
        public bool IsWaterSinking;
        public bool ManualTransmission;
        public bool ManualShiftUp;
        public bool ManualShiftDown;
        public float Damage01;
        public float WeatherFriction;
    }

    /// <summary>
    /// Per-wheel ground contact snapshot for skidmarks, wheel particles, and surface/suspension audio.
    /// </summary>
    public struct VehicleWheelContact
    {
        public bool Grounded;
        public Vector3 WorldPoint;
        public Vector3 WorldNormal;
        public float Width;
        public float SlipIntensity;     // [0..1] combined longitudinal/lateral slip
        public float CompressionRate;   // Positive upward suspension compression speed (m/s)
        public Collider HitCollider;
    }

    /// <summary>
    /// Read-only telemetry produced each physics step for HUD, audio, camera, and tire smoke.
    /// </summary>
    public struct VehiclePhysicsTelemetry
    {
        public float SpeedMph;
        public float ForwardSpeedMs;
        public float EngineRpm;
        public float EngineMaxRpm;
        public int CurrentGear;         // 0 = Reverse, 1 = Neutral, 2..N = Forward
        public float FilteredSteer;
        public bool IsReversing;
        public int GroundedWheels;
        public bool RearLeftGrounded;
        public bool RearRightGrounded;
        public float TireSmokeIntensity;
    }

    /// <summary>
    /// Shared vehicle configuration and Unity component references supplied to an <see cref="IVehiclePhysicsEngine"/>.
    /// </summary>
    public sealed class VehiclePhysicsContext
    {
        public Transform Transform;
        public Rigidbody Rigidbody;
        public MM2CarSimConfig Config;
        public readonly VehicleWheelMount[] WheelMounts = new VehicleWheelMount[4];
        public readonly WheelCollider[] WheelColliders = new WheelCollider[4];

        // Arcade-mode tuning parameters (kept in sync with ArcadeVehicleController inspector fields)
        public float VehicleMassKg;
        public float MotorTorque;
        public float BrakeTorque;
        public float BrakeDecelAssist;
        public float CoastBrakeTorque;
        public float CoastDeceleration;
        public float CoastLinearDrag;
        public float MaxSpeedMph;
        public float MaxSteerAngle;
        public float HighSpeedSteerReduction;
        public float ForwardGripStiffness;
        public float FrontSidewaysGripStiffness;
        public float RearSidewaysGripStiffness;
        public float LateralGripAssist;
        public float SteerYawAssist;
        public float HandbrakeDriftStiffness;
        public float HandbrakeDecelAssist;
        public float Downforce;
        public float AntiRollForce;
        public Vector3 ArcadeCenterOfMassOffset;
    }

    /// <summary>
    /// Strategy interface for pluggable vehicle physics implementations.
    /// </summary>
    public interface IVehiclePhysicsEngine
    {
        VehiclePhysicsEngineType EngineType { get; }
        string DisplayName { get; }
        VehiclePhysicsTelemetry Telemetry { get; }

        void Initialize(VehiclePhysicsContext context);
        void Shutdown();
        void ResetState();
        void RefreshWeatherGrip(float weatherFriction);
        void StepFixed(in VehiclePhysicsInput input, float dt);
        void SyncWheelVisuals(Transform fl, Transform fr, Transform rl, Transform rr);
        bool TryGetWheelContact(int wheelIndex, out VehicleWheelContact contact);
        void OnVehicleCollision(Collision collision);
    }
}
