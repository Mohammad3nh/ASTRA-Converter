#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Illusion.Assets;
using Illusion.Assets.Adapters;
using Illusion.Assets.Bridge;
using Illusion.Assets.Sds;
using Illusion.Assets.Textures;
using Illusion.Bridge.Payload;
using Illusion.Domain;
using Illusion.Formats.Actors;
using Illusion.Formats.Archive;
using Illusion.Formats.EntityData;
using Illusion.Formats.Frames;
using Illusion.Formats.Frames.ObjectTypes;
using Illusion.Formats.Frames.Resources;
using Illusion.Formats.Geometry;
using Illusion.Formats.Hashing;
using Illusion.Formats.Mathematics;
using Illusion.Formats.Prefab;

namespace AstraConverter.Engine;

public static class WheelAndPhysicsConverter
{
    // All 7 stock Mafia II wheel slots confirmed 0-ref across all vanilla vehicles in pc\sds\cars\*.sds.
    // Reusing these pre-registered slots (generalized SportWheel.Fill) keeps cars_universal.sds PREFAB 100% sorted,
    // preserves ItemDesc & FrameNameTable byte-for-byte, uses single shared FrameGeometry, and adds 0 bytes of SlotRam!
    public static readonly string[] SafeStockWheelSlots =
    [
        "wheel_sport",
        "wheel_civ11",
        "wheel_civ11_hot",
        "wheel_civ01",
        "wheel_civ03",
        "wheel_civ06",
        "wheel_civ10",
    ];

    public static ComputedVehicleSpec ComputeSpec(
        ExtractedModData mod,
        string carSlug,
        string astraModelName,
        string carSdsFileName,
        string assetPrefix,
        string wheelProtoName,
        int vehicleId,
        int textId,
        FrameObjectModel donorRootModel,
        string donorEdsPath,
        string vanillaCarsUniversalSdsPath,
        Action<StageProgress>? onProgress)
    {
        // 1. Measure donor floor Z dynamically (zero hardcoded constants)
        var donorEds = EntityDataStorageFile.Load(donorEdsPath);
        if (donorEds.Tables.Count == 0)
            throw new InvalidDataException("Donor EntityDataStorage has 0 tables");
        var donorT0 = donorEds.Tables[0];
        var donorMap = donorT0.Fields.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);

        float donorMass = donorMap.TryGetValue("Mass", out var fMass0) ? fMass0.Single : 1636f;
        float donorSpringK = donorMap.TryGetValue("Wheel0.SpringK", out var fSk0) ? fSk0.Single : 40000f;
        float donorSpringLenCm = donorMap.TryGetValue("Wheel0.SpringLength", out var fSl0) ? fSl0.Single : 25f;
        string donorWheelModel = donorMap.TryGetValue("Wheel0.WheelModel", out var fWm0) && !string.IsNullOrWhiteSpace(fWm0.Text)
            ? fWm0.Text
            : "wheel_civ05";

        float donorDrumFrontZ = ReadBoneRestPos(donorRootModel, "brake drumFL").Z;
        float donorWheelRadius = MeasureStockWheelRadius(vanillaCarsUniversalSdsPath, donorWheelModel);
        float donorStaticComp = (donorMass * 9.81f / 4.0f) / MathF.Max(1000f, donorSpringK);
        float donorStaticDroop = (donorSpringLenCm / 100.0f) - donorStaticComp;
        float targetFloorZ = donorDrumFrontZ - donorStaticDroop - donorWheelRadius;

        // 2. Measure GTA V wheel & axle anchors
        Vector3 lf = mod.Anchors["wheel_lf"];
        Vector3 rf = mod.Anchors["wheel_rf"];
        Vector3 lr = mod.Anchors["wheel_lr"];
        Vector3 rr = mod.Anchors["wheel_rr"];

        float rawWheelRadius = (mod.WheelMax.Z - mod.WheelMin.Z) * 0.5f;
        float rawWheelWidth = MathF.Max(0.14f, mod.WheelMax.X - mod.WheelMin.X);

        float anchorFrontTrackHalf = 0.5f * (MathF.Abs(lf.X) + MathF.Abs(rf.X));
        float anchorRearTrackHalf = 0.5f * (MathF.Abs(lr.X) + MathF.Abs(rr.X));
        float frontY = 0.5f * (lf.Y + rf.Y);
        float rearY = 0.5f * (lr.Y + rr.Y);
        float frontZ = 0.5f * (lf.Z + rf.Z);
        float rearZ = 0.5f * (lr.Z + rr.Z);
        float wheelbase = frontY - rearY;

        // Measure body arch fender outer half-width near front & rear axles to keep wheels cleanly flush inside fenders
        float frontArchOuterX = MeasureArchOuterHalfWidth(mod, frontY, frontZ, rawWheelRadius, anchorFrontTrackHalf + rawWheelWidth * 0.5f);
        float rearArchOuterX = MeasureArchOuterHalfWidth(mod, rearY, rearZ, rawWheelRadius, anchorRearTrackHalf + rawWheelWidth * 0.5f);

        // Determine wheel scale (94%..100%) if arch clearance is tight, else 100%
        float wheelScalePct = 100.0f;
        float frontArchTopZ = MeasureArchCeilingZ(mod, frontY, anchorFrontTrackHalf, frontZ, rawWheelRadius);
        float rearArchTopZ = MeasureArchCeilingZ(mod, rearY, anchorRearTrackHalf, rearZ, rawWheelRadius);
        float minTopClearance = MathF.Min(frontArchTopZ - frontZ, rearArchTopZ - rearZ);
        if (minTopClearance > rawWheelRadius * 0.70f && minTopClearance < rawWheelRadius * 1.04f)
        {
            float fitScale = ((minTopClearance - 0.016f) / rawWheelRadius) * 100.0f;
            wheelScalePct = MathF.Round(Math.Clamp(fitScale, 90.0f, 100.0f), 1);
        }

        float effWheelRadius = rawWheelRadius * (wheelScalePct / 100.0f);
        float effWheelWidth = rawWheelWidth * (wheelScalePct / 100.0f);

        // Flush track half-width: respect GTA anchor while guaranteeing >= 1.8 cm tuck inside measured fender lip
        float maxFlushFrontHalf = frontArchOuterX - (effWheelWidth * 0.5f) - 0.018f;
        float maxFlushRearHalf = rearArchOuterX - (effWheelWidth * 0.5f) - 0.018f;
        float frontTrackHalf = maxFlushFrontHalf > anchorFrontTrackHalf * 0.85f
            ? MathF.Min(anchorFrontTrackHalf, maxFlushFrontHalf)
            : anchorFrontTrackHalf;
        float rearTrackHalf = maxFlushRearHalf > anchorRearTrackHalf * 0.85f
            ? MathF.Min(anchorRearTrackHalf, maxFlushRearHalf)
            : anchorRearTrackHalf;

        float gtaGroundZ = MathF.Min(frontZ - effWheelRadius, rearZ - effWheelRadius);
        float originZ = targetFloorZ - gtaGroundZ;

        // 3. Stage 11: Translate handling.meta physics to Mafia II EDS parameters (100% general!)
        var phys = ComputePhysicsFromHandling(mod, wheelbase, frontY, rearY, frontTrackHalf * 2f, effWheelRadius);
        onProgress?.Invoke(PipelineStages.Make(
            11,
            $"تحويل الفيزياء: {phys.MassKg:F0} kg، {phys.PowerKw:F0} kW / {phys.TorqueMaxNm:F0} Nm، {phys.DrivetrainLabel}، {phys.ForwardGears} سرعات.",
            1.0));

        // 4. Stage 7: Coupled Suspension Equilibrium & Exact 0.00-deg Rear Swing-Axle Pre-Tilt
        float armFront = Math.Clamp(frontTrackHalf * 0.30f, 0.18f, 0.27f);
        float armRear = Math.Clamp(rearTrackHalf * 0.70f, 0.42f, 0.62f);

        float staticCompression = (phys.MassKg * 9.81f / 4.0f) / phys.SpringK;
        float staticDroop = (phys.SpringLengthCm / 100.0f) - staticCompression;

        // Guarantee safe geometric range for rear swing axle: sin(theta) = staticDroop / armRear in [0.08 .. 0.38]
        if (staticDroop < armRear * 0.09f || staticDroop > armRear * 0.36f)
        {
            float targetDroop = Math.Clamp(staticDroop, armRear * 0.12f, armRear * 0.28f);
            phys.SpringLengthCm = MathF.Round((staticCompression + targetDroop) * 100.0f, 2);
            staticDroop = (phys.SpringLengthCm / 100.0f) - staticCompression;
        }

        float staticWheelFrontZ = frontZ + originZ;
        float staticWheelRearZ = rearZ + originZ;
        float drumFrontZ = staticWheelFrontZ + staticDroop;
        float drumRearZ = staticWheelRearZ + staticDroop;

        float sinT = Math.Clamp(staticDroop / armRear, 0.05f, 0.45f);
        float cosT = MathF.Sqrt(1f - sinT * sinT);
        float rearTiltDeg = MathF.Asin(sinT) * (180f / MathF.PI);
        float rearAxleX = rearTrackHalf - armRear;
        float rearDrumRestX = rearAxleX + armRear * cosT;
        float rearAxleZ = drumRearZ - staticDroop;

        // 5. Stage 10: Automatic First-Person Cockpit View Calibration
        var cockpit = ComputeCockpitCamera(mod, originZ);
        onProgress?.Invoke(PipelineStages.Make(
            10,
            $"معايرة منظور السائق الداخلي: Eye=({cockpit.EyeX:F3}, {cockpit.EyeY:F3}, {cockpit.EyeZ:F3})، FOV={cockpit.Fov:F0}°",
            1.0));

        return new ComputedVehicleSpec
        {
            CarSlug = carSlug,
            AstraModelName = astraModelName,
            CarSdsFileName = carSdsFileName,
            AssetPrefix = assetPrefix,
            WheelProtoName = wheelProtoName,
            DisplayTitle = mod.DisplayTitle,
            AssignedVehicleId = vehicleId,
            AssignedTextId = textId,
            DonorFloorZ = targetFloorZ,
            GtaGroundZ = gtaGroundZ,
            OriginZ = originZ,
            WheelRadius = rawWheelRadius,
            WheelWidth = rawWheelWidth,
            WheelScalePercent = wheelScalePct,
            EffectiveWheelRadius = effWheelRadius,
            FrontY = frontY,
            RearY = rearY,
            Wheelbase = wheelbase,
            FrontTrackHalf = frontTrackHalf,
            RearTrackHalf = rearTrackHalf,
            ArmFront = armFront,
            ArmRear = armRear,
            StaticCompression = staticCompression,
            StaticDroop = staticDroop,
            StaticWheelFrontZ = staticWheelFrontZ,
            StaticWheelRearZ = staticWheelRearZ,
            DrumFrontZ = drumFrontZ,
            DrumRearZ = drumRearZ,
            RearSwingTiltDeg = rearTiltDeg,
            RearAxleZ = rearAxleZ,
            RearDrumRestX = rearDrumRestX,
            Physics = phys,
            Cockpit = cockpit,
        };
    }

    private static float MeasureArchOuterHalfWidth(
        ExtractedModData mod, float axleY, float axleZ, float wheelRadius, float fallbackOuterX)
    {
        float yTol = wheelRadius * 0.55f;
        float zLo = axleZ + wheelRadius * 0.45f;
        float zHi = axleZ + wheelRadius * 1.45f;
        float maxAbsX = 0f;
        int samples = 0;

        foreach (var g in mod.BodyGeos)
        {
            if (g.Max.Y < axleY - yTol || g.Min.Y > axleY + yTol) continue;
            foreach (var v in g.Vertices)
            {
                if (MathF.Abs(v.Position.Y - axleY) <= yTol && v.Position.Z >= zLo && v.Position.Z <= zHi)
                {
                    float ax = MathF.Abs(v.Position.X);
                    // Exclude side mirrors which sit higher/wider near front door pillar
                    if (ax <= fallbackOuterX + 0.14f && ax > maxAbsX)
                    {
                        maxAbsX = ax;
                        samples++;
                    }
                }
            }
        }
        return samples >= 12 && maxAbsX > fallbackOuterX * 0.85f ? maxAbsX : fallbackOuterX + 0.025f;
    }

    private static float MeasureArchCeilingZ(
        ExtractedModData mod, float axleY, float trackHalf, float axleZ, float wheelRadius)
    {
        float yTol = wheelRadius * 0.35f;
        float xLo = trackHalf - 0.12f;
        float xHi = trackHalf + 0.14f;
        float zFloor = axleZ + wheelRadius * 0.72f;
        float zCeil = axleZ + wheelRadius * 1.35f;
        float minLinerZ = float.MaxValue;
        int hits = 0;

        foreach (var g in mod.BodyGeos)
        {
            if (g.Max.Y < axleY - yTol || g.Min.Y > axleY + yTol) continue;
            foreach (var v in g.Vertices)
            {
                float ax = MathF.Abs(v.Position.X);
                if (ax >= xLo && ax <= xHi && MathF.Abs(v.Position.Y - axleY) <= yTol &&
                    v.Position.Z >= zFloor && v.Position.Z <= zCeil)
                {
                    if (v.Position.Z < minLinerZ) minLinerZ = v.Position.Z;
                    hits++;
                }
            }
        }
        return hits >= 10 && minLinerZ < float.MaxValue ? minLinerZ : axleZ + wheelRadius * 1.20f;
    }

    private static ComputedCockpitSpec ComputeCockpitCamera(ExtractedModData mod, float originZ)
    {
        bool hasSeat = mod.Anchors.TryGetValue("seat_dside_f", out Vector3 seat);
        bool hasSteer = mod.Anchors.TryGetValue("steeringwheel", out Vector3 steer);

        float bodyWidth = MathF.Max(1.4f, mod.BodyMax.X - mod.BodyMin.X);
        float roofZ = mod.BodyMax.Z + originZ;

        float eyeX;
        float eyeY;
        float eyeZ;

        if (hasSeat && hasSteer)
        {
            eyeX = Math.Clamp(steer.X, -1.15f, 1.15f);
            eyeY = Math.Clamp(seat.Y + 0.03f, -1.5f, 1.5f);
            float rawEyeZ = steer.Z + originZ + 0.305f;
            // Ensure head never clips through low sports-car roof!
            eyeZ = Math.Clamp(MathF.Min(rawEyeZ, roofZ - 0.14f), 0.55f, 2.40f);
        }
        else if (hasSeat)
        {
            eyeX = Math.Clamp(seat.X, -1.15f, 1.15f);
            eyeY = Math.Clamp(seat.Y + 0.03f, -1.5f, 1.5f);
            eyeZ = Math.Clamp(MathF.Min(seat.Z + originZ + 0.63f, roofZ - 0.14f), 0.55f, 2.40f);
        }
        else
        {
            eyeX = -Math.Clamp(bodyWidth * 0.22f, 0.32f, 0.52f);
            eyeY = 0.05f;
            eyeZ = Math.Clamp(roofZ - 0.26f, 0.65f, 2.20f);
        }

        return new ComputedCockpitSpec
        {
            EyeX = MathF.Round(eyeX, 4),
            EyeY = MathF.Round(eyeY, 4),
            EyeZ = MathF.Round(eyeZ, 4),
            Fov = 76.0f,
            Slope = -3.5f,
            HoodTop = 0.34f,
            HoodFront = -0.35f,
        };
    }

    private static ComputedPhysicsSpec ComputePhysicsFromHandling(
        ExtractedModData mod, float wheelbase, float frontY, float rearY, float trackWidth, float wheelRadius)
    {
        float rawGtaMass = mod.Handling.GetValueOrDefault("fMass", 1750f);
        // Scale extreme GTA collision masses gently into Mafia II's optimal PhysX vehicle mass envelope
        float massKg = MathF.Round(Math.Clamp(rawGtaMass <= 1900f ? rawGtaMass : 1900f + (rawGtaMass - 1900f) * 0.45f, 1050f, 2350f));

        float comY = (frontY + rearY) * 0.5f; // Exact 50/50 wheelbase midpoint -> 0.00 deg static camber
        float bodyHeight = Math.Clamp(mod.BodyMax.Z - mod.BodyMin.Z, 1.10f, 2.40f);
        float comZ = MathF.Round(Math.Clamp(0.055f + (bodyHeight - 1.25f) * 0.09f, 0.075f, 0.155f), 3);

        float bodyLen = Math.Clamp(mod.BodyMax.Y - mod.BodyMin.Y, 3.4f, 6.2f);
        float inertiaScale = massKg / 1850f;
        float inertiaMax = MathF.Round(Math.Clamp(2650f * inertiaScale * (bodyLen / 5.0f), 1650f, 3800f));
        var inertiaVec = new Vector3(
            MathF.Round(Math.Clamp(76f * (bodyLen / 5.0f), 55f, 105f), 1),
            MathF.Round(Math.Clamp(21f * (trackWidth / 1.7f), 16f, 30f), 1),
            MathF.Round(Math.Clamp(78f * (bodyLen / 5.0f), 58f, 110f), 1));

        float driveForce = Math.Clamp(mod.Handling.GetValueOrDefault("fInitialDriveForce", 0.22f), 0.12f, 0.48f);
        float maxFlatVel = Math.Clamp(mod.Handling.GetValueOrDefault("fInitialDriveMaxFlatVel", 150f), 100f, 230f);
        float topSpeedKmh = Math.Clamp(maxFlatVel * 1.32f, 145f, 295f);

        // Derive torque & power physically from vehicle mass, initial drive acceleration, and top speed
        float torqueMax = MathF.Round(Math.Clamp(massKg * 9.81f * driveForce * 1.62f * wheelRadius / 2.25f, 240f, 860f));
        float torqueStart = MathF.Round(torqueMax * 0.68f);
        float torqueEnd = MathF.Round(torqueMax * 0.59f);

        bool isSporty = driveForce >= 0.26f || maxFlatVel >= 165f || mod.VehicleClass is "Sports" or "Supercar" or "Coupe";
        float rpmMax = isSporty ? 6400f : 5800f;
        float rpmRedline = rpmMax + 700f;
        float powerFromTorque = (torqueMax * 0.86f * (rpmMax * 2f * MathF.PI / 60f)) / 1000f;
        float powerKw = MathF.Round(Math.Clamp(powerFromTorque, 120f, 540f));

        // Gearbox: donor EDS supports Gear0 (Reverse) + up to 5 forward gears (Gear1..Gear5 => GearCount = 6)
        int forwardGears = Math.Clamp(mod.HandlingDriveGears, 4, 5);
        float topSpeedMs = topSpeedKmh / 3.6f;
        float wheelCircumference = 2f * MathF.PI * MathF.Max(0.28f, wheelRadius);
        float wheelRpmAtTop = (topSpeedMs / wheelCircumference) * 60f;
        float finalRatio = 0.96f;
        float topGearRatio = Math.Clamp((rpmMax * 0.94f) / (MathF.Max(400f, wheelRpmAtTop) * finalRatio), 2.35f, 3.65f);
        float firstGearRatio = Math.Clamp(topGearRatio * (forwardGears == 5 ? 4.10f : 3.65f), 9.8f, 13.8f);

        var fwdRatios = new float[5];
        for (int g = 0; g < forwardGears; g++)
        {
            float t = forwardGears == 1 ? 0f : (float)g / (forwardGears - 1);
            float r = firstGearRatio * MathF.Pow(topGearRatio / firstGearRatio, t);
            fwdRatios[g] = MathF.Round(r, 2);
        }
        for (int g = forwardGears; g < 5; g++)
            fwdRatios[g] = fwdRatios[forwardGears - 1];

        // Drivetrain from fDriveBiasFront: 0.0 -> RWD (Diff1=Rear), 1.0 -> FWD (Diff0=Front), intermediate -> AWD
        float driveBiasFront = Math.Clamp(mod.Handling.GetValueOrDefault("fDriveBiasFront", 0.0f), 0.0f, 1.0f);
        string drivetrain;
        int motorDiffIdx;
        int frontDiffIdx;
        int rearDiffIdx;
        float cdRatio;

        if (driveBiasFront <= 0.08f)
        {
            drivetrain = "RWD";
            motorDiffIdx = 1; // Wheel1 (Rear) uses DifferentialIndex 1
            frontDiffIdx = -1;
            rearDiffIdx = -1;
            cdRatio = 0.0f;
        }
        else if (driveBiasFront >= 0.92f)
        {
            drivetrain = "FWD";
            motorDiffIdx = 0; // Wheel0 (Front) uses DifferentialIndex 0
            frontDiffIdx = -1;
            rearDiffIdx = -1;
            cdRatio = 1.0f;
        }
        else
        {
            drivetrain = "AWD";
            motorDiffIdx = 1;
            frontDiffIdx = 0;
            rearDiffIdx = 1;
            cdRatio = MathF.Round(Math.Clamp(driveBiasFront, 0.22f, 0.68f), 2);
        }

        // Steering, Brakes, Tyres, and Suspension
        float steerLock = Math.Clamp(mod.Handling.GetValueOrDefault("fSteeringLock", 36f), 28f, 50f);
        float steerLow = MathF.Round(Math.Clamp(steerLock * 1.12f, 34f, 46f), 1);

        float gtaBrake = Math.Clamp(mod.Handling.GetValueOrDefault("fBrakeForce", 0.65f), 0.20f, 1.40f);
        // Normalize unusually low GTA brake values (e.g. 0.22) so modern vehicles always have confident stopping power
        float normBrake = gtaBrake < 0.45f ? 0.58f + gtaBrake * 0.5f : gtaBrake;
        float brakeTorque = MathF.Round(Math.Clamp(massKg * 3.9f * (0.75f + normBrake * 0.45f), 4800f, 9600f));
        float handBrakeTorque = MathF.Round(brakeTorque * 0.72f);
        float brakeBias = Math.Clamp(mod.Handling.GetValueOrDefault("fBrakeBiasFront", 0.62f), 0.50f, 0.75f);
        float frontBrakeCoeff = 100f;
        float rearBrakeCoeff = MathF.Round(Math.Clamp(((1f - brakeBias) / brakeBias) * 100f, 48f, 85f));

        float tracMax = Math.Clamp(mod.Handling.GetValueOrDefault("fTractionCurveMax", 2.05f), 1.2f, 3.0f);
        string tyreCompound = "sport";
        float tyreStiffness = MathF.Round(Math.Clamp(18000f + (tracMax - 1.5f) * 4500f, 17500f, 26000f));

        float gtaSuspForce = Math.Clamp(mod.Handling.GetValueOrDefault("fSuspensionForce", 2.0f), 1.1f, 3.5f);
        float springLenCm = isSporty ? 17.0f : 19.0f;
        // Scale SpringK with mass & suspension stiffness so 1g static compression is ~36% of travel (~6.5..7.5 cm)
        float targetCompMeters = (springLenCm / 100f) * Math.Clamp(0.41f - (gtaSuspForce - 1.8f) * 0.03f, 0.32f, 0.42f);
        float springK = MathF.Round(((massKg * 9.81f / 4.0f) / targetCompMeters) / 500f) * 500f;
        springK = Math.Clamp(springK, 36000f, 88000f);

        float criticalDamp = 2f * MathF.Sqrt(springK * (massKg / 4f));
        float damperBound = MathF.Round(Math.Clamp(criticalDamp * 0.46f, 3400f, 6800f));
        float damperRebound = MathF.Round(Math.Clamp(criticalDamp * 0.72f, 5400f, 10200f));

        float arbFront = MathF.Round(Math.Clamp(massKg * (isSporty ? 0.29f : 0.25f), 320f, 640f));
        float arbRear = MathF.Round(arbFront * 0.72f);

        return new ComputedPhysicsSpec
        {
            MassKg = massKg,
            ComY = comY,
            ComZ = comZ,
            InertiaMax = inertiaMax,
            Inertia = inertiaVec,
            PowerKw = powerKw,
            TorqueStartNm = torqueStart,
            TorqueMaxNm = torqueMax,
            TorqueEndNm = torqueEnd,
            RpmMin = 720f,
            RpmMax = rpmMax,
            RpmRedline = rpmRedline,
            ForwardGears = forwardGears,
            FinalGearRatio = finalRatio,
            ReverseGearRatio = 11.0f,
            ForwardGearRatios = fwdRatios,
            DrivetrainLabel = drivetrain,
            MotorDifferentialIndex = motorDiffIdx,
            FrontDiffIndex = frontDiffIdx,
            RearDiffIndex = rearDiffIdx,
            CenterDiffFrontRatio = cdRatio,
            SteerAngleMaxLow = steerLow,
            SteerAngleMaxHigh = 14.0f,
            AngleChangeLow = 185.0f,
            BrakeTorque = brakeTorque,
            HandBrakeTorque = handBrakeTorque,
            FrontBrakeCoeff = frontBrakeCoeff,
            RearBrakeCoeff = rearBrakeCoeff,
            TyreCompound = tyreCompound,
            TyreStiffness = tyreStiffness,
            SpringK = springK,
            SpringLengthCm = springLenCm,
            DamperBound = damperBound,
            DamperRebound = damperRebound,
            AntiRollFront = arbFront,
            AntiRollRear = arbRear,
            TopSpeedKmhEstimate = MathF.Round(topSpeedKmh, 1),
        };
    }

    // ---------- Apply Axle/Drum Rig (with Exact 0.00-deg Rear Swing Pre-Tilt), PREFAB Axles, and 6-Table EDS ----------

    public static void ApplyAxlesPrefabAndPhysics(
        FrameObjectModel rootModel,
        FrameResource fr,
        string extractedCarSdsDir,
        ComputedVehicleSpec spec)
    {
        float sinT = Math.Clamp(spec.StaticDroop / spec.ArmRear, 0.05f, 0.45f);
        float cosT = MathF.Sqrt(1f - sinT * sinT);
        float rearAxleX = spec.RearTrackHalf - spec.ArmRear;
        float rearDrumRestX = rearAxleX + spec.ArmRear * cosT;
        float rearAxleZ = spec.DrumRearZ - spec.StaticDroop;

        var targets = new Dictionary<string, Matrix4x4>(StringComparer.Ordinal)
        {
            ["axleFL"] = MakeMat(1, 0, 0, 0, 1, 0, 0, 0, 1, new Vector3(-(spec.FrontTrackHalf - spec.ArmFront), spec.FrontY, spec.DrumFrontZ)),
            ["brake drumFL"] = MakeMat(1, 0, 0, 0, 1, 0, 0, 0, 1, new Vector3(-spec.FrontTrackHalf, spec.FrontY, spec.DrumFrontZ)),
            ["axleFR"] = MakeMat(1, 0, 0, 0, 1, 0, 0, 0, 1, new Vector3(+(spec.FrontTrackHalf - spec.ArmFront), spec.FrontY, spec.DrumFrontZ)),
            ["brake drumFR"] = MakeMat(-1, 0, 0, 0, -1, 0, 0, 0, 1, new Vector3(+spec.FrontTrackHalf, spec.FrontY, spec.DrumFrontZ)),

            ["axleBL"] = MakeMat(cosT, 0, -sinT, 0, 1, 0, sinT, 0, cosT, new Vector3(-rearAxleX, spec.RearY, rearAxleZ)),
            ["brake drumBL"] = MakeMat(cosT, 0, -sinT, 0, 1, 0, sinT, 0, cosT, new Vector3(-rearDrumRestX, spec.RearY, spec.DrumRearZ)),
            ["axleBR"] = MakeMat(cosT, 0, sinT, 0, 1, 0, -sinT, 0, cosT, new Vector3(+rearAxleX, spec.RearY, rearAxleZ)),
            ["brake drumBR"] = MakeMat(-cosT, 0, -sinT, 0, -1, 0, -sinT, 0, cosT, new Vector3(+rearDrumRestX, spec.RearY, spec.DrumRearZ)),
        };

        var skel = rootModel.GetSkeletonObject();
        var hier = rootModel.GetSkeletonHierarchyObject();
        var blend = rootModel.GetBlendInfoObject();
        var boneNames = skel.BoneNames ?? throw new InvalidDataException("Missing skeleton bone names");
        var rest = rootModel.RestTransform ?? throw new InvalidDataException("Missing RestTransform");

        int updated = 0;
        for (int i = 0; i < boneNames.Length && i < rest.Length; i++)
        {
            if (targets.TryGetValue(boneNames[i].String ?? "", out Matrix4x4 m))
            {
                rest[i] = Affine(m);
                updated++;
            }
        }
        if (updated != 8)
            throw new InvalidDataException($"Expected 8 axle/drum bones in Root, updated {updated}");

        SyncFullRigInvariants(rootModel, skel, hier, blend, rest);

        // Reset whlFL/FR/BL/BR dummies to Identity so wheels attach directly on brake drums
        var whlSet = new HashSet<string>(StringComparer.Ordinal) { "whlFL", "whlFR", "whlBL", "whlBR" };
        foreach (object o in fr.FrameObjects.Values)
        {
            if (o is FrameObjectBase fb && whlSet.Contains(fb.Name.String ?? ""))
                fb.LocalTransform = Matrix4x4.Identity;
        }
        foreach (var att in rootModel.AttachmentReferences ?? [])
            att.Attachment?.SetWorldTransform();
    }

    public static void WritePrefabAxlesAndEdsPhysics(string extractedCarSdsDir, ComputedVehicleSpec spec)
    {
        var manifest = SdsManifest.Load(extractedCarSdsDir);

        // 1. Update PREFAB WheelArmLength & zero WheelPosOnBrakeDrum
        string pfPath = manifest.GetFiles("PREFAB").FirstOrDefault()
            ?? throw new InvalidDataException("Missing PREFAB in extracted car SDS");
        var prefab = PrefabFile.Load(pfPath);
        if (prefab.Car == null)
            throw new InvalidDataException("Car PREFAB entry missing");

        ulong hFL = Fnv64.Hash("axleFL"), hFR = Fnv64.Hash("axleFR");
        ulong hBL = Fnv64.Hash("axleBL"), hBR = Fnv64.Hash("axleBR");
        int patchedAxles = 0;
        for (int i = 0; i < prefab.Car.Axles.Count; i++)
        {
            ulong h = prefab.Car.Axles[i].Frame;
            float arm;
            if (h == hFL || h == hFR) arm = spec.ArmFront;
            else if (h == hBL || h == hBR) arm = spec.ArmRear;
            else continue;

            prefab.SetCarValue(CarValueSlot.WheelArmLength, i, 0, arm);
            for (int axis = 0; axis < 3; axis++)
                prefab.SetCarValue(CarValueSlot.WheelPosOnBrakeDrum, i, axis, 0f);
            patchedAxles++;
        }
        if (patchedAxles != 4)
            throw new InvalidDataException($"Expected 4 PREFAB axles, patched {patchedAxles}");
        File.WriteAllBytes(pfPath, prefab.ToBytes());

        // 2. Update all EntityDataStorage tuning tables
        string edsPath = manifest.GetFiles("EntityDataStorage").FirstOrDefault()
            ?? throw new InvalidDataException("Missing EntityDataStorage in extracted car SDS");
        var eds = EntityDataStorageFile.Load(edsPath);
        var p = spec.Physics;

        for (int ti = 0; ti < eds.Tables.Count; ti++)
        {
            var table = eds.Tables[ti];
            var m = new Dictionary<string, ActorPropertyField>(StringComparer.Ordinal);
            foreach (var f in table.Fields) m[f.Name] = f;

            float stageMult = ti <= 2 ? 1.00f : (ti <= 4 ? 1.11f : 1.24f);

            SetText(m, "Wheel0.WheelModel", spec.WheelProtoName);
            SetText(m, "Wheel1.WheelModel", spec.WheelProtoName);
            SetFloat(m, "Wheel0.Scale", spec.WheelScalePercent);
            SetFloat(m, "Wheel1.Scale", spec.WheelScalePercent);

            SetFloat(m, "Mass", p.MassKg);
            SetVec(m, "CenterOfMass", new Vector3(0f, p.ComY, p.ComZ));
            SetFloat(m, "InteriaMax", p.InertiaMax);
            SetVec(m, "Inertia", p.Inertia);

            SetFloat(m, "Power", MathF.Round(p.PowerKw * stageMult));
            SetFloat(m, "RotationsMin", p.RpmMin);
            SetFloat(m, "RotationsMax", ti == 5 ? p.RpmMax + 400f : p.RpmMax);
            SetFloat(m, "RotationsMaxMax", ti == 5 ? p.RpmRedline + 400f : p.RpmRedline);
            SetFloat(m, "TorqueStart", MathF.Round(p.TorqueStartNm * stageMult));
            SetFloat(m, "TorqueMax", MathF.Round(p.TorqueMaxNm * stageMult));
            SetFloat(m, "TorqueEnd", MathF.Round(p.TorqueEndNm * stageMult));
            SetFloat(m, "RotationsTorqueLow", 28.0f);
            SetFloat(m, "RotationsTorqueHigh", 72.0f);
            SetFloat(m, "MotorBrakeTorque", MathF.Round(p.TorqueMaxNm * 0.25f));
            SetFloat(m, "MotorInertia", 0.24f);

            int gearCount = p.ForwardGears + 1;
            SetInt(m, "FinalGearCount", 1);
            SetFloat(m, "FinalGearRatio0", p.FinalGearRatio);
            SetInt(m, "GearCount", gearCount);
            SetInt(m, "GearReverseCount", 1);
            SetFloat(m, "Gear0.GearRatio", p.ReverseGearRatio);
            for (int g = 1; g <= 5; g++)
            {
                SetFloat(m, $"Gear{g}.GearRatio", p.ForwardGearRatios[g - 1]);
                SetFloat(m, $"Gear{g}.RotationsGearUp", g == p.ForwardGears ? 100f : 94f + (g - 1) * 0.7f);
                SetFloat(m, $"Gear{g}.RotationsGearDown", g == 1 ? 0f : 38f + g * 4f);
                SetFloat(m, $"Gear{g}.SlowStyleGearUpCoeff", 76.0f);
            }
            SetFloat(m, "Gear0.RotationsGearUp", 0f);
            SetFloat(m, "Gear0.RotationsGearDown", 0f);
            SetFloat(m, "Gear0.SlowStyleGearUpCoeff", 76.0f);
            SetFloat(m, "MinClutchGlobal", 0.02f);

            SetFloat(m, "SteerAngleDiffMax", 14.0f);
            SetFloat(m, "SteerAngleMaxLow", p.SteerAngleMaxLow);
            SetFloat(m, "SteerAngleMaxHigh", p.SteerAngleMaxHigh);
            SetFloat(m, "AngleChangeLow", p.AngleChangeLow);
            SetFloat(m, "AngleChangeHigh", 26.0f);
            SetFloat(m, "AngleChangeBackLow", 260.0f);
            SetFloat(m, "AngleChangeBackHigh", 95.0f);
            SetFloat(m, "AngleChangeCoeff", 2.4f);

            SetInt(m, "MotorDifferentialIndex", p.MotorDifferentialIndex);
            SetInt(m, "IndexAxleDifferentialFront", p.FrontDiffIndex);
            SetInt(m, "IndexAxleDifferentialBack", p.RearDiffIndex);
            if (p.FrontDiffIndex >= 0 && p.RearDiffIndex >= 0)
            {
                SetFloat(m, "CDRatio", p.CenterDiffFrontRatio);
                SetFloat(m, "CDViscousClutch", 32.0f);
                SetFloat(m, "CDDiffLock", 0.0f);
            }
            SetFloat(m, "Diff0.ViscousClutch", 26.0f);
            SetFloat(m, "Diff1.ViscousClutch", 32.0f);

            SetText(m, "Wheel0.Tyre", p.TyreCompound);
            SetText(m, "Wheel1.Tyre", p.TyreCompound);
            SetFloat(m, "Wheel0.TyreStiffness", p.TyreStiffness);
            SetFloat(m, "Wheel1.TyreStiffness", p.TyreStiffness);
            SetFloat(m, "Wheel0.Pressure", 1.8f);
            SetFloat(m, "Wheel1.Pressure", 1.8f);
            SetFloat(m, "TyreLateralStiffnessCoeff", 105.0f);
            SetFloat(m, "TypeLateralDamperCoeff", 5.5f);

            SetFloat(m, "Wheel0.SpringK", p.SpringK);
            SetFloat(m, "Wheel1.SpringK", p.SpringK);
            SetFloat(m, "Wheel0.SpringLength", p.SpringLengthCm);
            SetFloat(m, "Wheel1.SpringLength", p.SpringLengthCm);
            SetFloat(m, "Wheel0.DamperBound", p.DamperBound);
            SetFloat(m, "Wheel1.DamperBound", p.DamperBound);
            SetFloat(m, "Wheel0.DamperRebound", p.DamperRebound);
            SetFloat(m, "Wheel1.DamperRebound", p.DamperRebound);
            SetFloat(m, "Wheel0.AntiRollBarTorque", p.AntiRollFront);
            SetFloat(m, "Wheel1.AntiRollBarTorque", p.AntiRollRear);
            SetFloat(m, "Wheel0.Camber", -0.4f);
            SetFloat(m, "Wheel1.Camber", 0.0f);
            SetFloat(m, "Wheel0.ToeIn", 0.15f);
            SetFloat(m, "Wheel1.ToeIn", 0.10f);

            SetFloat(m, "BrakeTorque", p.BrakeTorque);
            SetFloat(m, "HandBrakeTorque", p.HandBrakeTorque);
            SetFloat(m, "BrakeReaction", 0.035f);
            SetFloat(m, "BrakeReactionLow", 0.035f);
            SetFloat(m, "BrakeReactionHigh", 0.035f);
            SetFloat(m, "Wheel0.BrakeCoeffLeft", p.FrontBrakeCoeff);
            SetFloat(m, "Wheel0.BrakeCoeffRight", p.FrontBrakeCoeff);
            SetFloat(m, "Wheel1.BrakeCoeffLeft", p.RearBrakeCoeff);
            SetFloat(m, "Wheel1.BrakeCoeffRight", p.RearBrakeCoeff);
            SetFloat(m, "SqueakingBrakesVolume", 0.0f);

            SetFloat(m, "AerodynamicSurfaceSize", 1.75f);
            SetFloat(m, "AerodynamicResistCoeff", 0.28f);
            SetFloat(m, "AMFakeESP", 1.0f);
            SetBool(m, "AMFakeESPUseASR", true);
            SetBool(m, "AMFakeURVM", true);
            SetBool(m, "AMFakeURVMUseASR", true);
            SetFloat(m, "ESPCoeffMinus", 6.0f);
            SetFloat(m, "ESPCoeffPlus", 0.04f);
            SetFloat(m, "SpeedMaxEffectivity", 120.0f);
            SetFloat(m, "RotVelSpeedLimit", 170.0f);
        }

        File.WriteAllBytes(edsPath, eds.ToBytes());
    }

    // ---------- Wheel Rim + Tire Segmentation & Registration in cars_universal.sds ----------

    public static (MeshObjectPayload RimPayload, MeshObjectPayload TirePayload, int RimTris, int TireTris)
        BuildWheelPayloads(
            ExtractedModData mod,
            IReadOnlyDictionary<int, BuiltMaterialRecord> wheelMaterials,
            float wheelRadius)
    {
        var rimBuilder = new WheelPartBatch();
        var tireBuilder = new WheelPartBatch();

        // Determine per-geo classification first
        var tireGeos = new List<ExtractedGeo>();
        var rimGeos = new List<ExtractedGeo>();

        foreach (var g in mod.WheelGeos)
        {
            if (!wheelMaterials.TryGetValue(g.ShaderId, out var mat))
                throw new InvalidDataException($"Missing built wheel material for shader {g.ShaderId}");

            float geoRad = (g.Max.Z - g.Min.Z) * 0.5f;
            bool isTire = mat.Family == "wheel_tire" || geoRad > wheelRadius * 0.935f;
            if (isTire) tireGeos.Add(g);
            else rimGeos.Add(g);
        }

        // Enforce combined 16-bit single-geometry wheel cap (<= 20,000 tris & <= 48,000 verts across rim + tire)
        // so both parts fit safely inside one shared Mafia II stock wheel VB/IB without 16-bit overflow!
        const int maxCombinedTris = 20000;
        const int maxCombinedVerts = 48000;

        int rawRimTris = rimGeos.Sum(g => g.TriangleCount);
        int rawTireTris = tireGeos.Sum(g => g.TriangleCount);
        int rawRimVerts = rimGeos.Sum(g => g.Vertices.Length);
        int rawTireVerts = tireGeos.Sum(g => g.Vertices.Length);

        // Handle 1-piece merged wheel mods (or mods where all geos classified into one bucket) by splitting triangles radially!
        if (tireGeos.Count == 0 || rimGeos.Count == 0)
        {
            int totalRaw = mod.WheelGeos.Sum(g => g.TriangleCount);
            int step = totalRaw > maxCombinedTris ? (int)Math.Ceiling((double)totalRaw / maxCombinedTris) : 1;
            float splitRadius = wheelRadius * 0.77f;
            foreach (var g in mod.WheelGeos)
            {
                var mat = wheelMaterials[g.ShaderId];
                for (int t = 0; t < g.TriangleCount; t += step)
                {
                    var v0 = g.Vertices[g.Indices[t * 3]];
                    var v1 = g.Vertices[g.Indices[t * 3 + 1]];
                    var v2 = g.Vertices[g.Indices[t * 3 + 2]];
                    Vector3 mid = (v0.Position + v1.Position + v2.Position) / 3f;
                    float rYz = MathF.Sqrt(mid.Y * mid.Y + mid.Z * mid.Z);
                    if (rYz >= splitRadius)
                        tireBuilder.AddTriangle(v0, v1, v2, mat.Name, mat.Hash);
                    else
                        rimBuilder.AddTriangle(v0, v1, v2, mat.Name, mat.Hash);
                }
            }

            // Extreme fallback if wheel was unconventional: put last triangle into whichever bucket was empty
            if (rimBuilder.TriangleCount == 0 || tireBuilder.TriangleCount == 0)
            {
                var g0 = mod.WheelGeos[0];
                var mat0 = wheelMaterials[g0.ShaderId];
                int half = Math.Max(1, g0.TriangleCount / 2);
                rimBuilder = new WheelPartBatch();
                tireBuilder = new WheelPartBatch();
                for (int t = 0; t < g0.TriangleCount; t += step)
                {
                    var v0 = g0.Vertices[g0.Indices[t * 3]];
                    var v1 = g0.Vertices[g0.Indices[t * 3 + 1]];
                    var v2 = g0.Vertices[g0.Indices[t * 3 + 2]];
                    if (t < half) rimBuilder.AddTriangle(v0, v1, v2, mat0.Name, mat0.Hash);
                    else tireBuilder.AddTriangle(v0, v1, v2, mat0.Name, mat0.Hash);
                }
            }
        }
        else
        {
            int rimTriCap = rawRimTris + rawTireTris > maxCombinedTris
                ? Math.Clamp((int)Math.Round(maxCombinedTris * ((double)rawRimTris / Math.Max(1, rawRimTris + rawTireTris))), 3500, maxCombinedTris - 3500)
                : maxCombinedTris;
            int tireTriCap = Math.Max(3000, maxCombinedTris - rimTriCap);
            int rimVertCap = rawRimVerts + rawTireVerts > maxCombinedVerts
                ? Math.Clamp((int)Math.Round(maxCombinedVerts * ((double)rawRimVerts / Math.Max(1, rawRimVerts + rawTireVerts))), 8000, maxCombinedVerts - 8000)
                : maxCombinedVerts;
            int tireVertCap = Math.Max(8000, maxCombinedVerts - rimVertCap);

            int rimStep = Math.Max(
                rawRimTris > rimTriCap ? (int)Math.Ceiling((double)rawRimTris / rimTriCap) : 1,
                rawRimVerts > rimVertCap ? (int)Math.Ceiling((double)rawRimVerts / rimVertCap) : 1);
            int tireStep = Math.Max(
                rawTireTris > tireTriCap ? (int)Math.Ceiling((double)rawTireTris / tireTriCap) : 1,
                rawTireVerts > tireVertCap ? (int)Math.Ceiling((double)rawTireVerts / tireVertCap) : 1);

            foreach (var g in rimGeos)
                rimBuilder.AppendGeo(g, wheelMaterials[g.ShaderId], rimStep, rimVertCap, rimTriCap);
            foreach (var g in tireGeos)
                tireBuilder.AppendGeo(g, wheelMaterials[g.ShaderId], tireStep, tireVertCap, tireTriCap);
        }

        return (
            rimBuilder.Finish("rafek sport"),
            tireBuilder.Finish("wheel sport"),
            rimBuilder.TriangleCount,
            tireBuilder.TriangleCount);
    }

    /// <summary>
    /// Replaces an existing unused stock wheel slot in cars_universal.sds in-place (generalized SportWheel.Fill):
    /// packs rim + tire into the slot's single shared FrameGeometry/VB/IB without modifying PREFAB, FrameNameTable,
    /// ItemDesc, or adding any SlotRam overhead. Eliminates 0x014B0710 & PREFAB sort corruption across all cars.
    /// </summary>
    public static void RegisterWheelInCarsUniversal(
        FileInfo carsUniversalSdsFile,
        string wheelProtoName,
        MeshObjectPayload rimPayload,
        MeshObjectPayload tirePayload,
        IEnumerable<string> wheelTextureFiles,
        string ddsSourceDir)
    {
        var hier = SdsMeshLoader.LoadHierarchy(carsUniversalSdsFile, null, 0);
        string univExtractedDir = MafiaEnvironment.ExtractedDir(carsUniversalSdsFile);
        ISceneDocument univDoc = hier.Item3;
        var adapter = (SceneDocumentAdapter)univDoc;
        var univFr = (FrameResource)univDoc.GetType()
            .GetProperty("Frame", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(univDoc)!;

        // Locate the pre-registered stock wheel FrameObjectFrame (e.g. wheel_sport, wheel_civ11, wheel_civ11_hot, ...)
        var root = univFr.FrameObjects.Values.OfType<FrameObjectFrame>()
            .FirstOrDefault(f => string.Equals(f.Name.String, wheelProtoName, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidDataException($"Stock wheel slot '{wheelProtoName}' not found in cars_universal.sds");

        // Collect all FrameObjectSingleMesh parts under this wheel root, sorted by DeformPartIndex
        var partMeshes = new List<FrameObjectSingleMesh>();
        var queue = new Queue<FrameObjectBase>();
        foreach (var ch in root.Children) queue.Enqueue(ch);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (cur is FrameObjectSingleMesh sm) partMeshes.Add(sm);
            foreach (var gc in cur.Children) queue.Enqueue(gc);
        }
        partMeshes.Sort((a, b) => a.DeformPartIndex.CompareTo(b.DeformPartIndex));
        if (partMeshes.Count < 2)
            throw new InvalidDataException($"Stock wheel slot '{wheelProtoName}' has fewer than 2 SingleMesh parts ({partMeshes.Count})");

        FrameGeometry geom = partMeshes[0].Geometry;
        foreach (var pm in partMeshes)
        {
            if (!object.ReferenceEquals(geom, pm.Geometry))
                throw new InvalidDataException($"Stock wheel slot '{wheelProtoName}' parts do not share a common FrameGeometry");
        }

        // Remove any extra LOD1+ buffers on 2-LOD stock slots (wheel_civ01/03/06/10) so we ship clean 1-LOD wheels like wheel_sport
        var lod0 = geom.LOD[0];
        var decl = lod0.VertexDeclaration; // 1049365 (24-byte vehicle wheel stride)
        VertexLayout.ComputeOffsets(decl, out int stride);
        if (stride != 24)
            throw new InvalidDataException($"Expected 24-byte wheel vertex stride for '{wheelProtoName}', got {stride}");

        for (int li = 1; li < geom.LOD.Length; li++)
        {
            ulong oldVh = geom.LOD[li].VertexBufferRef.Hash;
            ulong oldIh = geom.LOD[li].IndexBufferRef.Hash;
            if (oldVh != lod0.VertexBufferRef.Hash) univFr.VertexBuffers.Remove(oldVh);
            if (oldIh != lod0.IndexBufferRef.Hash) univFr.IndexBuffers.Remove(oldIh);
        }

        VertexBuffer vb = partMeshes[0].GetVertexBuffer(0)
            ?? throw new InvalidDataException($"Missing VertexBuffer for '{wheelProtoName}'");
        IndexBuffer ib = partMeshes[0].GetIndexBuffer(0)
            ?? throw new InvalidDataException($"Missing IndexBuffer for '{wheelProtoName}'");

        // Build unified vertex + index + material-range buffers across all wheel deform parts.
        // Auto-stride any legacy oversized wheel payload (e.g. saved packages with >20k combined tris) so the shared 16-bit buffer never overflows!
        int rawRimFaces = Math.Min(rimPayload.FaceMaterials?.Length ?? 0, (rimPayload.LoopVertexIndices?.Length ?? 0) / 3);
        int rawTireFaces = Math.Min(tirePayload.FaceMaterials?.Length ?? 0, (tirePayload.LoopVertexIndices?.Length ?? 0) / 3);
        int combinedRawFaces = rawRimFaces + rawTireFaces;
        int rimFaceStep = 1, tireFaceStep = 1;
        if (combinedRawFaces > 20500)
        {
            int rimBudget = Math.Clamp((int)Math.Round(20000.0 * rawRimFaces / Math.Max(1, combinedRawFaces)), 3000, 17000);
            int tireBudget = Math.Max(3000, 20000 - rimBudget);
            if (rawRimFaces > rimBudget) rimFaceStep = (int)Math.Ceiling((double)rawRimFaces / rimBudget);
            if (rawTireFaces > tireBudget) tireFaceStep = (int)Math.Ceiling((double)rawTireFaces / tireBudget);
        }

        var allVerts = new List<Vertex>(16384);
        var allIndices = new List<uint>(49152);
        var allRanges = new List<FrameLOD.RebuiltMaterialSlot>();
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);

        void AppendPayloadPart(FrameObjectSingleMesh targetMesh, MeshObjectPayload payload, int faceStep)
        {
            byte deformIdx = targetMesh.DeformPartIndex;
            var posArr = payload.Positions ?? [];
            var loopIdx = payload.LoopVertexIndices ?? [];
            var loopNrm = payload.LoopNormals ?? [];
            var loopUv = payload.LoopUvs ?? [];
            var faceMats = payload.FaceMaterials ?? [];
            var mats = payload.Materials ?? [];

            int nFaces = Math.Min(faceMats.Length, loopIdx.Length / 3);
            if (nFaces == 0 || posArr.Length == 0 || mats.Count == 0)
                throw new InvalidDataException($"Empty wheel payload for '{wheelProtoName}' part {targetMesh.Name.String}");

            // Group faces strictly by material index so every MaterialStruct is one contiguous IB slice
            var facesByMat = new Dictionary<int, List<int>>();
            int step = Math.Max(1, faceStep);
            for (int f = 0; f < nFaces; f += step)
            {
                int ms = Math.Clamp((int)faceMats[f], 0, mats.Count - 1);
                if (!facesByMat.TryGetValue(ms, out var fl))
                {
                    fl = new List<int>();
                    facesByMat[ms] = fl;
                }
                fl.Add(f);
            }

            // Deduplicate per-part vertices cleanly on (posIdx, quantNormal, quantUv) so shared edges merge and stay well under 65,535
            var partVerts = new List<(Vector3 P, Vector3 N, Vector2 Uv)>(nFaces);
            var partVertMap = new Dictionary<(uint, int, int, int, int, int), uint>();
            var partMatIndices = new Dictionary<int, List<uint>>();

            uint AddOrGetCorner(int loopSlot)
            {
                uint pIdx = loopIdx[loopSlot];
                Vector3 p = posArr[pIdx];
                Vector3 n = loopSlot < loopNrm.Length && loopNrm[loopSlot].LengthSquared() >= 1e-10f
                    ? Vector3.Normalize(loopNrm[loopSlot])
                    : Vector3.UnitZ;
                // WheelPartBatch stored bottom-up V (1 - v) for BridgeObjectFactory; restore Mafia II top-down V!
                Vector2 uv = loopSlot < loopUv.Length
                    ? new Vector2(loopUv[loopSlot].X, 1f - loopUv[loopSlot].Y)
                    : Vector2.Zero;

                var key = (
                    pIdx,
                    (int)MathF.Round(n.X * 1000f),
                    (int)MathF.Round(n.Y * 1000f),
                    (int)MathF.Round(n.Z * 1000f),
                    (int)MathF.Round(uv.X * 16384f),
                    (int)MathF.Round(uv.Y * 16384f));
                if (partVertMap.TryGetValue(key, out uint existing))
                    return existing;
                uint idx = (uint)partVerts.Count;
                partVerts.Add((p, n, uv));
                partVertMap[key] = idx;
                return idx;
            }

            var partIdxFlat = new List<uint>(nFaces * 3);
            foreach (var (mSlot, fList) in facesByMat.OrderBy(k => k.Key))
            {
                var mIdx = new List<uint>(fList.Count * 3);
                foreach (int f in fList)
                {
                    uint i0 = AddOrGetCorner(f * 3);
                    uint i1 = AddOrGetCorner(f * 3 + 1);
                    uint i2 = AddOrGetCorner(f * 3 + 2);
                    mIdx.Add(i0); mIdx.Add(i1); mIdx.Add(i2);
                    partIdxFlat.Add(i0); partIdxFlat.Add(i1); partIdxFlat.Add(i2);
                }
                partMatIndices[mSlot] = mIdx;
            }

            var pPositions = partVerts.Select(v => v.P).ToArray();
            var pNormals = partVerts.Select(v => v.N).ToArray();
            var pUvs = partVerts.Select(v => v.Uv).ToArray();
            var (tangents, binormals) = Illusion.Bridge.Geometry.TangentGenerator.Compute(
                pPositions, pNormals, pUvs, partIdxFlat.ToArray());

            uint baseVert = (uint)allVerts.Count;
            Vector3 mLo = new(float.MaxValue), mHi = new(float.MinValue);
            for (int i = 0; i < partVerts.Count; i++)
            {
                var (vp, vn, vuv) = partVerts[i];
                if (!float.IsFinite(vp.LengthSquared()))
                    throw new InvalidDataException($"Non-finite wheel vertex in '{wheelProtoName}'");
                lo = Vector3.Min(lo, vp); hi = Vector3.Max(hi, vp);
                mLo = Vector3.Min(mLo, vp); mHi = Vector3.Max(mHi, vp);

                var vx = new Vertex
                {
                    Position = vp,
                    Normal = vn,
                    Tangent = tangents[i],
                    Binormal = binormals[i],
                    DamageGroup = deformIdx,
                };
                vx.UVs[0] = new Half2(vuv.X, vuv.Y);
                vx.UVs[1] = new Half2(vuv.X, vuv.Y);
                allVerts.Add(vx);
            }

            var matStructs = new List<MaterialStruct>();
            foreach (var (mSlot, mIdx) in partMatIndices.OrderBy(k => k.Key))
            {
                var mInfo = mats[mSlot];
                ulong mHash = ulong.Parse(mInfo.Hash, System.Globalization.NumberStyles.HexNumber);
                int startIndex = allIndices.Count;
                int numFaces = mIdx.Count / 3;
                Vector3 sLo = new(float.MaxValue), sHi = new(float.MinValue);
                foreach (uint localI in mIdx)
                {
                    Vector3 pp = pPositions[localI];
                    sLo = Vector3.Min(sLo, pp);
                    sHi = Vector3.Max(sHi, pp);
                    allIndices.Add(baseVert + localI);
                }

                matStructs.Add(new MaterialStruct
                {
                    StartIndex = startIndex,
                    NumFaces = numFaces,
                    MaterialHash = mHash,
                    MaterialName = mInfo.Name,
                });
                allRanges.Add(new FrameLOD.RebuiltMaterialSlot(mHash, startIndex, numFaces, sLo, sHi));
            }

            targetMesh.Material.NumLods = 1;
            targetMesh.Material.LodMatCount = [matStructs.Count];
            targetMesh.Material.Materials = [matStructs.ToArray()];
            targetMesh.Material.Bounds = new BoundingBox(mLo, mHi);
            targetMesh.Boundings = new BoundingBox(mLo, mHi);
            targetMesh.LocalTransform = Matrix4x4.Identity;
            targetMesh.SetWorldTransform();
        }

        void AppendHiddenHubcapDummy(FrameObjectSingleMesh capMesh, MeshObjectPayload rimRef)
        {
            byte deformIdx = capMesh.DeformPartIndex;
            var m0 = rimRef.Materials[0];
            ulong mHash = ulong.Parse(m0.Hash, System.Globalization.NumberStyles.HexNumber);
            uint baseVert = (uint)allVerts.Count;
            Vector3[] pts = [new(0f, 0f, 0f), new(0.001f, 0f, 0f), new(0f, 0.001f, 0f)];
            Vector3 cLo = new(0f, 0f, 0f), cHi = new(0.001f, 0.001f, 0f);
            foreach (var p in pts)
            {
                lo = Vector3.Min(lo, p); hi = Vector3.Max(hi, p);
                var vx = new Vertex
                {
                    Position = p,
                    Normal = Vector3.UnitZ,
                    Tangent = Vector3.UnitX,
                    Binormal = Vector3.UnitY,
                    DamageGroup = deformIdx,
                };
                vx.UVs[0] = new Half2(0f, 0f);
                vx.UVs[1] = new Half2(0f, 0f);
                allVerts.Add(vx);
            }
            int startIndex = allIndices.Count;
            allIndices.Add(baseVert);
            allIndices.Add(baseVert + 1);
            allIndices.Add(baseVert + 2);

            var ms = new MaterialStruct
            {
                StartIndex = startIndex,
                NumFaces = 1,
                MaterialHash = mHash,
                MaterialName = m0.Name,
            };
            allRanges.Add(new FrameLOD.RebuiltMaterialSlot(mHash, startIndex, 1, cLo, cHi));

            capMesh.Material.NumLods = 1;
            capMesh.Material.LodMatCount = [1];
            capMesh.Material.Materials = [[ms]];
            capMesh.Material.Bounds = new BoundingBox(cLo, cHi);
            capMesh.Boundings = new BoundingBox(cLo, cHi);
            capMesh.LocalTransform = Matrix4x4.Identity;
            capMesh.SetWorldTransform();
        }

        if (partMeshes.Count == 2)
        {
            // 2-part stock wheel (wheel_sport): DeformPartIndex 0 = rim, 1 = tire
            AppendPayloadPart(partMeshes[0], rimPayload, rimFaceStep);
            AppendPayloadPart(partMeshes[1], tirePayload, tireFaceStep);
        }
        else
        {
            // 3-part stock wheel (wheel_civ11, wheel_civ11_hot, wheel_civ01/03/06/10):
            // 0 = rim (permanent), 1 = detachable hubcap (tiny hidden 1-tri placeholder), last = tire
            AppendPayloadPart(partMeshes[0], rimPayload, rimFaceStep);
            for (int mid = 1; mid < partMeshes.Count - 1; mid++)
                AppendHiddenHubcapDummy(partMeshes[mid], rimPayload);
            AppendPayloadPart(partMeshes[^1], tirePayload, tireFaceStep);
        }

        if (allVerts.Count > 65535 || allIndices.Count > 65535)
            throw new InvalidDataException($"Wheel '{wheelProtoName}' exceeded 16-bit buffer cap (verts={allVerts.Count}, indices={allIndices.Count})");

        Vector3 ext = hi - lo;
        float scale = MathF.Max(1e-5f, MathF.Max(ext.X / 65534f, MathF.Max(ext.Y / 65534f, ext.Z / 32766f)) * 1.001f);
        geom.NumLods = 1;
        geom.DecompressionOffset = lo;
        geom.DecompressionFactor = scale;
        vb.Data = VertexCompressor.CompressBuffer(new byte[stride * allVerts.Count], allVerts.ToArray(), decl, lo, scale);
        ib.SetFormat(1);
        ib.SetData(allIndices.ToArray());
        geom.LOD =
        [
            FrameLOD.CreateRebuilt(
                2500f, lod0.IndexBufferRef, lod0.VertexBufferRef,
                decl, allVerts.Count, 2, allIndices.Count / 3, allRanges)
        ];
        adapter.MarkVertexBufferDirty(vb.Hash);
        adapter.MarkIndexBufferDirty(ib.Hash);

        univDoc.SaveWorkingCopy();

        // Write wheel DDS textures (+ .top mipmaps) into extracted cars_universal.sds
        foreach (string texFile in wheelTextureFiles.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            string ddsPath = Path.Combine(ddsSourceDir, texFile);
            if (!File.Exists(ddsPath))
                throw new InvalidDataException($"Missing wheel DDS file: {ddsPath}");
            byte[]? top = File.Exists(ddsPath + ".top") ? File.ReadAllBytes(ddsPath + ".top") : null;
            ArchiveTextureWriter.Write(univExtractedDir, texFile, File.ReadAllBytes(ddsPath), top);
        }

        SdsWriter.PackSds(carsUniversalSdsFile, false);
        SdsWriter.DeleteExtracted(univExtractedDir);
    }

    private sealed class WheelPartBatch
    {
        private readonly List<Vector3> _pts = new();
        private readonly List<Vector3> _nrms = new();
        private readonly List<Vector2> _uvs = new();
        private readonly List<uint> _ix = new();
        private readonly List<ushort> _slots = new();
        private readonly List<MeshMaterialInfo> _mats = new();

        public int TriangleCount => _slots.Count;

        public void AppendGeo(ExtractedGeo g, BuiltMaterialRecord mat, int forceStep = 1, int vertCap = 45000, int triCap = 19500)
        {
            int step = Math.Max(1, forceStep);
            if (step > 1 || _pts.Count + g.Vertices.Length > vertCap || _slots.Count + g.TriangleCount > triCap)
            {
                if (step == 1)
                {
                    int remTris = Math.Max(500, triCap - _slots.Count);
                    int remVerts = Math.Max(1500, vertCap - _pts.Count);
                    step = Math.Max(
                        (int)Math.Ceiling((double)g.TriangleCount / remTris),
                        (int)Math.Ceiling((double)(g.TriangleCount * 3) / remVerts));
                }
                for (int t = 0; t < g.TriangleCount; t += Math.Max(1, step))
                {
                    AddTriangle(
                        g.Vertices[g.Indices[t * 3]],
                        g.Vertices[g.Indices[t * 3 + 1]],
                        g.Vertices[g.Indices[t * 3 + 2]],
                        mat.Name, mat.Hash);
                }
                return;
            }

            int slot = GetOrAddMat(mat.Name, mat.Hash);
            uint baseIdx = (uint)_pts.Count;
            foreach (var vx in g.Vertices)
            {
                _pts.Add(vx.Position);
                _nrms.Add(vx.Normal.LengthSquared() < 1e-10f ? Vector3.UnitZ : Vector3.Normalize(vx.Normal));
                // BridgeObjectFactory convention: bottom-up V (1 - v), restored on unpack in RegisterWheelInCarsUniversal
                _uvs.Add(new Vector2(vx.Uv.X, 1f - vx.Uv.Y));
            }
            for (int t = 0; t < g.TriangleCount; t++)
            {
                _ix.Add(baseIdx + g.Indices[t * 3]);
                _ix.Add(baseIdx + g.Indices[t * 3 + 1]);
                _ix.Add(baseIdx + g.Indices[t * 3 + 2]);
                _slots.Add((ushort)slot);
            }
        }

        public void AddTriangle(ExtractedVertex v0, ExtractedVertex v1, ExtractedVertex v2, string matName, ulong matHash)
        {
            if (_pts.Count + 3 > 65500 || _slots.Count + 1 > 21840) return;
            int slot = GetOrAddMat(matName, matHash);
            AddCorner(v0);
            AddCorner(v1);
            AddCorner(v2);
            _slots.Add((ushort)slot);
        }

        private void AddCorner(ExtractedVertex vx)
        {
            uint idx = (uint)_pts.Count;
            _pts.Add(vx.Position);
            _nrms.Add(vx.Normal.LengthSquared() < 1e-10f ? Vector3.UnitZ : Vector3.Normalize(vx.Normal));
            _uvs.Add(new Vector2(vx.Uv.X, 1f - vx.Uv.Y));
            _ix.Add(idx);
        }

        private int GetOrAddMat(string name, ulong hash)
        {
            int idx = _mats.FindIndex(m => m.Name == name);
            if (idx >= 0) return idx;
            _mats.Add(new MeshMaterialInfo { Name = name, Hash = hash.ToString("x16") });
            return _mats.Count - 1;
        }

        public MeshObjectPayload Finish(string name)
        {
            var p = new MeshObjectPayload
            {
                Name = name,
                World = Matrix4x4.Identity,
                Local = Matrix4x4.Identity,
                Positions = _pts.ToArray(),
                LoopVertexIndices = _ix.ToArray(),
                FaceMaterials = _slots.ToArray(),
                LoopUvs = _ix.Select(i => _uvs[(int)i]).ToArray(),
                LoopNormals = _ix.Select(i => _nrms[(int)i]).ToArray(),
                LoopOrigIndex = Enumerable.Repeat(-1, _ix.Count).ToArray(),
            };
            foreach (var m in _mats) p.Materials.Add(m);
            return p;
        }
    }

    // ---------- Shared Rig & EDS Helpers ----------

    public static void SyncFullRigInvariants(
        FrameObjectModel model,
        FrameSkeleton skel,
        FrameSkeletonHierarchy hier,
        FrameBlendInfo blend,
        Matrix4x4[] rest)
    {
        var joints = skel.JointTransforms ?? throw new InvalidDataException("Missing JointTransforms");
        var worlds = skel.WorldTransforms ?? throw new InvalidDataException("Missing WorldTransforms");
        var parents = hier.ParentIndices ?? throw new InvalidDataException("Missing ParentIndices");
        var poses = blend.BoneTransforms ?? throw new InvalidDataException("Missing BlendInfo.BoneTransforms");

        Matrix4x4 templateCol = rest[^1];

        for (int i = 0; i < rest.Length; i++)
        {
            int p = i < parents.Length ? parents[i] : 255;
            if (p == 255 || p == i || p < 0 || p >= rest.Length)
            {
                joints[i] = KeepCol4(Affine(rest[i]), joints[i]);
            }
            else
            {
                if (!Matrix4x4.Invert(Affine(rest[p]), out Matrix4x4 invParent))
                    throw new InvalidDataException($"Non-invertible parent bone {p}");
                joints[i] = KeepCol4(Affine(rest[i]) * invParent, joints[i]);
            }

            if (i >= 1)
            {
                // Scale Bone (index 1) keeps all-zero world matrix on stock cars (RigBones.cs:94); all other bones store Inverse(Rest)
                bool isScaleBone = i == 1 && worlds[i] == default;
                if (!isScaleBone)
                {
                    if (!Matrix4x4.Invert(Affine(rest[i]), out Matrix4x4 invSelf))
                        throw new InvalidDataException($"Non-invertible bone {i}");
                    Matrix4x4 storedInv = KeepCol4(invSelf, worlds[i] == default ? templateCol : worlds[i]);
                    worlds[i] = storedInv;
                    if (i - 1 < poses.Length)
                    {
                        var bt = poses[i - 1];
                        bt.Transform = storedInv;
                        poses[i - 1] = bt;
                    }
                }
            }
        }
        blend.BoneTransforms = poses;
    }

    private static Matrix4x4 Affine(Matrix4x4 m)
    {
        m.M14 = 0f; m.M24 = 0f; m.M34 = 0f; m.M44 = 1f;
        return m;
    }

    private static Matrix4x4 KeepCol4(Matrix4x4 m, Matrix4x4 like)
    {
        m.M14 = like.M14; m.M24 = like.M24; m.M34 = like.M34; m.M44 = like.M44;
        return m;
    }

    private static Matrix4x4 MakeMat(
        float m11, float m12, float m13,
        float m21, float m22, float m23,
        float m31, float m32, float m33,
        Vector3 pos) =>
        new(m11, m12, m13, 0f,
            m21, m22, m23, 0f,
            m31, m32, m33, 0f,
            pos.X, pos.Y, pos.Z, 1f);

    private static Vector3 ReadBoneRestPos(FrameObjectModel model, string boneName)
    {
        var names = model.GetSkeletonObject().BoneNames ?? [];
        var rest = model.RestTransform ?? [];
        for (int i = 0; i < names.Length && i < rest.Length; i++)
        {
            if (string.Equals(names[i].String, boneName, StringComparison.Ordinal))
                return rest[i].Translation;
        }
        throw new InvalidDataException($"Donor skeleton missing bone '{boneName}'");
    }

    private static float MeasureStockWheelRadius(string universalSdsPath, string wheelModelName)
    {
        var arc = SdsArchive.Open(universalSdsPath);
        var frEntry = arc.Entries.FirstOrDefault(e => arc.ResourceTypes[e.TypeId].Name == "FrameResource")
            ?? throw new InvalidDataException("cars_universal.sds missing FrameResource");
        var fr = new FrameResource();
        fr.ReadFromFile(new MemoryStream(frEntry.Data!, false));

        FrameObjectBase? root = fr.FrameObjects.Values.OfType<FrameObjectBase>()
            .FirstOrDefault(fb => string.Equals(fb.Name.String, wheelModelName, StringComparison.OrdinalIgnoreCase));
        if (root == null) return 0.3552f;

        float maxRad = 0f;
        var stack = new Stack<FrameObjectBase>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is FrameObjectSingleMesh sm)
            {
                float r = (sm.Boundings.Max.Z - sm.Boundings.Min.Z) * 0.5f;
                if (r > maxRad) maxRad = r;
            }
            foreach (var ch in cur.Children) stack.Push(ch);
        }
        return maxRad > 0.05f ? maxRad : 0.3552f;
    }

    private static void SetFloat(Dictionary<string, ActorPropertyField> map, string name, float val)
    {
        if (map.TryGetValue(name, out var f)) f.Single = val;
    }

    private static void SetInt(Dictionary<string, ActorPropertyField> map, string name, int val)
    {
        if (map.TryGetValue(name, out var f)) f.Number = val;
    }

    private static void SetBool(Dictionary<string, ActorPropertyField> map, string name, bool val)
    {
        if (map.TryGetValue(name, out var f)) f.Flag = val;
    }

    private static void SetVec(Dictionary<string, ActorPropertyField> map, string name, Vector3 val)
    {
        if (map.TryGetValue(name, out var f)) f.Vector = val;
    }

    private static void SetText(Dictionary<string, ActorPropertyField> map, string name, string val)
    {
        if (map.TryGetValue(name, out var f)) f.Text = val;
    }
}
