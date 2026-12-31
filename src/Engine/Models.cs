#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;

namespace AstraConverter.Engine;

/// <summary>
/// Thrown when an input file or GTA V mod cannot be converted, carrying a clear user-facing
/// explanation (Arabic + English) and technical details.
/// </summary>
public sealed class UnsupportedModException : Exception
{
    public string UserReason { get; }
    public string TechnicalDetail { get; }

    public UnsupportedModException(string userReason, string technicalDetail = "")
        : base(string.IsNullOrWhiteSpace(technicalDetail) ? userReason : $"{userReason} ({technicalDetail})")
    {
        UserReason = userReason;
        TechnicalDetail = technicalDetail;
    }
}

public sealed record StageProgress(
    int StageNumber,
    int TotalStages,
    string StageTitleAr,
    string StageTitleEn,
    string Detail,
    double OverallPercent);

public static class PipelineStages
{
    public const int Total = 20;

    public static readonly (string Ar, string En)[] Definitions =
    [
        ("التعرف على المود ونوع السيارة", "Identifying mod & vehicle type"),
        ("فتح أرشيف RPF واكتشاف محتوياته", "Opening RPF archive & discovering contents"),
        ("استخراج YFT وYTD وملفات META", "Extracting YFT, YTD, and META files"),
        ("تحليل المجسم ثلاثي الأبعاد", "Analyzing 3D vehicle geometry"),
        ("تحويل الهيكل الخارجي والداخلي", "Converting exterior & interior body"),
        ("تحويل الخامات والزجاج والانعكاسات والألوان", "Converting textures, glass, reflections & colors"),
        ("تحويل الإطارات والجنوط وضبط محاورها", "Converting tires, rims & aligning axles"),
        ("تحويل الأبواب والمفصلات والأجزاء المتحركة", "Converting doors, hinges & moving parts"),
        ("ضبط المقاعد والسائق وعجلة القيادة", "Calibrating seats, driver & steering wheel"),
        ("معايرة منظور الشخص الأول", "Calibrating first-person cockpit view"),
        ("تحويل فيزياء السيارة من handling.meta إلى نظام Mafia II", "Translating handling.meta physics to Mafia II"),
        ("إنشاء ملفات SDS الأصلية المتوافقة مع Mafia II", "Building native Mafia II SDS archives"),
        ("التحقق من سلامة الملفات الناتجة", "Verifying output archive & table integrity"),
        ("اكتشاف مسار تثبيت Mafia II تلقائيًا", "Auto-detecting Mafia II installation path"),
        ("إنشاء نسخة احتياطية", "Creating & verifying game backup"),
        ("تثبيت السيارة داخل اللعبة", "Installing vehicle archives into Mafia II"),
        ("تسجيلها بمعرف مستقل داخل جداول اللعبة", "Registering independent vehicle ID in game tables"),
        ("تفعيل الإضافة التلقائية إلى الكراج داخل اللعب", "Configuring automatic session Garage registration"),
        ("تفعيل قائمة السيارات F5 بعد التحقق من الاستقرار", "Configuring stability-gated F5 vehicle menu"),
        ("اكتمل التحويل والتثبيت بنجاح", "Conversion & installation completed"),
    ];

    public static StageProgress Make(int stage1Based, string detail, double subProgress01 = 0.0)
    {
        int idx = Math.Clamp(stage1Based, 1, Total) - 1;
        double sub = Math.Clamp(subProgress01, 0.0, 1.0);
        double pct = stage1Based >= Total
            ? 100.0
            : Math.Round(((idx + sub) / Total) * 100.0, 1);
        var def = Definitions[idx];
        return new StageProgress(stage1Based, Total, def.Ar, def.En, detail, pct);
    }
}

public sealed class BoneInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public int ParentIndex { get; set; }
    public ushort Tag { get; set; }
    public Vector3 Translation { get; set; }
}

public sealed class GtaShaderInfo
{
    public int Id { get; set; }
    public string HashHex { get; set; } = "";
    public string ShaderName { get; set; } = "";
    public string FileName { get; set; } = "";
    public int RenderBucket { get; set; }
    public Dictionary<string, string> Bindings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, float[]> VectorParams { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public readonly struct ExtractedVertex
{
    public readonly Vector3 Position;
    public readonly Vector3 Normal;
    public readonly Vector2 Uv;
    public readonly int BoneIndex;

    public ExtractedVertex(Vector3 pos, Vector3 norm, Vector2 uv, int boneIndex)
    {
        Position = pos;
        Normal = norm;
        Uv = uv;
        BoneIndex = boneIndex;
    }
}

public sealed class ExtractedGeo
{
    public string Id { get; set; } = "";
    public bool IsWheel { get; set; }
    public int ShaderId { get; set; }
    public ExtractedVertex[] Vertices { get; set; } = [];
    public ushort[] Indices { get; set; } = [];
    public Vector3 Min { get; set; }
    public Vector3 Max { get; set; }
    public Dictionary<string, int> BoneVertexCounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int TriangleCount => Indices.Length / 3;
}

public enum PreviewSurfaceKind : byte
{
    Paint = 0,
    DarkTrim = 1,
    Chrome = 2,
    Glass = 3,
    Interior = 4,
    LightEmissive = 5,
    WheelRim = 6,
    WheelTire = 7,
}

public sealed class PreviewSubmesh
{
    public PreviewSurfaceKind Kind { get; set; }
    public float[] Positions { get; set; } = []; // x,y,z triples
    public float[] Normals { get; set; } = [];   // nx,ny,nz triples
    public int[] Indices { get; set; } = [];     // triangle indices
}

public sealed class Preview3DModel
{
    public string Title { get; set; } = "";
    public byte[] PaintRgb { get; set; } = [210, 216, 224];
    public int SourceBodyTriangles { get; set; }
    public int SourceWheelTriangles { get; set; }
    public int SourceTextures { get; set; }
    public float LengthMeters { get; set; }
    public float WidthMeters { get; set; }
    public float HeightMeters { get; set; }
    public List<PreviewSubmesh> Submeshes { get; set; } = [];
}

public sealed class EncodedTextureInfo
{
    public string Id { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string Format { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    public int EncodedWidth { get; set; }
    public int EncodedHeight { get; set; }
    public double MeanR { get; set; }
    public double MeanG { get; set; }
    public double MeanB { get; set; }
    public double MeanLum { get; set; }
    public double Spread { get; set; }
    public bool IsFlatNeutral { get; set; }
    public double MeanA { get; set; }
    public int MinA { get; set; }
    public Dictionary<string, string> Variants { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class TextureBundleManifest
{
    public string Prefix { get; set; } = "";
    public byte[] PaintRgb { get; set; } = [210, 216, 224];
    public string CleanDirtFile { get; set; } = "";
    public string DialsFile { get; set; } = "";
    public string DarkFallbackFile { get; set; } = "";
    public string DetailFallbackFile { get; set; } = "";
    public string GlassFallbackFile { get; set; } = "";
    public string PlateFallbackFile { get; set; } = "";
    public string TireAlbedoFallbackFile { get; set; } = "";
    public string TireNormalFallbackFile { get; set; } = "";
    public string TireSpecFallbackFile { get; set; } = "";
    public string AlloySpecFallbackFile { get; set; } = "";
    public int SourceTextureCount { get; set; }
    public int EncodedDdsCount { get; set; }
    public long TotalDdsBytes { get; set; }
    public Dictionary<string, EncodedTextureInfo> ByName { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class ExtractedModData
{
    public string SourceModelKey { get; set; } = "";
    public string SourceRpfPath { get; set; } = "";
    public string SourceRpfSha256 { get; set; } = "";
    public long SourceRpfBytes { get; set; }
    public string ModelKey { get; set; } = "";
    public string TxdName { get; set; } = "";
    public string MakeName { get; set; } = "";
    public string GameName { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string VehicleClass { get; set; } = "";
    public string Layout { get; set; } = "";
    public string HandlingId { get; set; } = "";
    public bool UsedHiYft { get; set; }
    public byte[] DefaultPaintRgb { get; set; } = [210, 216, 224];

    public int TotalRpfEntries { get; set; }
    public List<string> DiscoveredFiles { get; set; } = [];
    public BoneInfo[] Bones { get; set; } = [];
    public Dictionary<string, Vector3> Anchors { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, float> Handling { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Vector3? HandlingComOffset { get; set; }
    public int HandlingDriveGears { get; set; } = 5;

    public List<GtaShaderInfo> Shaders { get; set; } = [];
    public List<ExtractedGeo> BodyGeos { get; set; } = [];
    public List<ExtractedGeo> WheelGeos { get; set; } = [];

    public Vector3 BodyMin { get; set; }
    public Vector3 BodyMax { get; set; }
    public Vector3 WheelMin { get; set; }
    public Vector3 WheelMax { get; set; }
    public int BodyVertices { get; set; }
    public int BodyTriangles { get; set; }
    public int WheelVertices { get; set; }
    public int WheelTriangles { get; set; }

    public Preview3DModel Preview3D { get; set; } = new();
}

public sealed class ComputedPhysicsSpec
{
    public float MassKg { get; set; }
    public float ComY { get; set; }
    public float ComZ { get; set; }
    public float InertiaMax { get; set; }
    public Vector3 Inertia { get; set; }
    public float PowerKw { get; set; }
    public float TorqueStartNm { get; set; }
    public float TorqueMaxNm { get; set; }
    public float TorqueEndNm { get; set; }
    public float RpmMin { get; set; }
    public float RpmMax { get; set; }
    public float RpmRedline { get; set; }
    public int ForwardGears { get; set; }
    public float FinalGearRatio { get; set; }
    public float ReverseGearRatio { get; set; }
    public float[] ForwardGearRatios { get; set; } = [];
    public string DrivetrainLabel { get; set; } = "RWD"; // RWD, FWD, AWD
    public int MotorDifferentialIndex { get; set; }
    public int FrontDiffIndex { get; set; }
    public int RearDiffIndex { get; set; }
    public float CenterDiffFrontRatio { get; set; }
    public float SteerAngleMaxLow { get; set; }
    public float SteerAngleMaxHigh { get; set; }
    public float AngleChangeLow { get; set; }
    public float BrakeTorque { get; set; }
    public float HandBrakeTorque { get; set; }
    public float FrontBrakeCoeff { get; set; }
    public float RearBrakeCoeff { get; set; }
    public string TyreCompound { get; set; } = "sport";
    public float TyreStiffness { get; set; }
    public float SpringK { get; set; }
    public float SpringLengthCm { get; set; }
    public float DamperBound { get; set; }
    public float DamperRebound { get; set; }
    public float AntiRollFront { get; set; }
    public float AntiRollRear { get; set; }
    public float TopSpeedKmhEstimate { get; set; }
}

public sealed class ComputedCockpitSpec
{
    public float EyeX { get; set; }
    public float EyeY { get; set; }
    public float EyeZ { get; set; }
    public float Fov { get; set; } = 76.0f;
    public float Slope { get; set; } = -3.5f;
    public float HoodTop { get; set; } = 0.34f;
    public float HoodFront { get; set; } = -0.35f;
}

public sealed class ComputedVehicleSpec
{
    public string CarSlug { get; set; } = "";
    public string AstraModelName { get; set; } = "";
    public string CarSdsFileName { get; set; } = "";
    public string AssetPrefix { get; set; } = "";
    public string WheelProtoName { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public int AssignedVehicleId { get; set; }
    public int AssignedTextId { get; set; }

    public float DonorFloorZ { get; set; }
    public float GtaGroundZ { get; set; }
    public float OriginZ { get; set; }
    public float WheelRadius { get; set; }
    public float WheelWidth { get; set; }
    public float WheelScalePercent { get; set; }
    public float EffectiveWheelRadius { get; set; }
    public float FrontY { get; set; }
    public float RearY { get; set; }
    public float Wheelbase { get; set; }
    public float FrontTrackHalf { get; set; }
    public float RearTrackHalf { get; set; }
    public float ArmFront { get; set; }
    public float ArmRear { get; set; }
    public float StaticCompression { get; set; }
    public float StaticDroop { get; set; }
    public float StaticWheelFrontZ { get; set; }
    public float StaticWheelRearZ { get; set; }
    public float DrumFrontZ { get; set; }
    public float DrumRearZ { get; set; }
    public float RearSwingTiltDeg { get; set; }
    public float RearAxleZ { get; set; }
    public float RearDrumRestX { get; set; }

    public ComputedPhysicsSpec Physics { get; set; } = new();
    public ComputedCockpitSpec Cockpit { get; set; } = new();
}

public sealed class VerificationSummary
{
    public int IndexPoolCount { get; set; }
    public int TotalIndexBuffers { get; set; }
    public int RejectedIndexBuffers { get; set; }
    public uint MaxSingleIndexPoolBytes { get; set; }
    public uint VertexPoolBytes { get; set; }
    public int SkinnedBodyModels { get; set; }
    public int AnimatedPartsInRoot { get; set; }
    public int BodyVertices { get; set; }
    public int BodyTriangles { get; set; }
    public int WheelRimTriangles { get; set; }
    public int WheelTireTriangles { get; set; }
    public int MaterialsCreated { get; set; }
    public int MissingTextures { get; set; }
    public uint CarSlotRam { get; set; }
    public uint CarSlotVram { get; set; }
    public float MaxQuantizationErrorMm { get; set; }
    public bool SdsHierarchyReloadOk { get; set; }
    public bool TablesRoundtripOk { get; set; }
    public bool SdsConfigRoundtripOk { get; set; }
}

public sealed class InstalledCarRecord
{
    public string CarSlug { get; set; } = "";
    public int VehicleId { get; set; }
    public int TextId { get; set; }
    public string AstraModelName { get; set; } = "";
    public string CarSdsFileName { get; set; } = "";
    public string CarSdsSha256 { get; set; } = "";
    public long CarSdsBytes { get; set; }
    public string AssetPrefix { get; set; } = "";
    public string WheelProtoName { get; set; } = "";
    public string DisplayTitle { get; set; } = "";
    public string VehicleClass { get; set; } = "";
    public string Drivetrain { get; set; } = "";
    public float MassKg { get; set; }
    public float PowerKw { get; set; }
    public int BodyTriangles { get; set; }
    public int WheelTriangles { get; set; }
    public int TextureCount { get; set; }
    public string SourceModelKey { get; set; } = "";
    public string SourceRpfPath { get; set; } = "";
    public string SourceRpfSha256 { get; set; } = "";
    public DateTime InstalledAtUtc { get; set; }
    public float[] SeatDriver { get; set; } = [0, 0, 0];
    public float[] SteeringWheel { get; set; } = [0, 0, 0];
    public float OriginZ { get; set; }
    public ComputedCockpitSpec Cockpit { get; set; } = new();
    public List<string> MaterialNames { get; set; } = [];
    public List<string> WheelTextureFiles { get; set; } = [];
    public bool IsLegacyImported { get; set; }
}

public sealed class ConversionJobResult
{
    public InstalledCarRecord Car { get; set; } = new();
    public VerificationSummary Verification { get; set; } = new();
    public string GameRoot { get; set; } = "";
    public string PackageDir { get; set; } = "";
    public string StageDeployDir { get; set; } = "";
}
