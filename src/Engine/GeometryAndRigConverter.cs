#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Illusion.Assets.Adapters;
using Illusion.Assets.Frames;
using Illusion.Bridge.Geometry;
using Illusion.Domain;
using Illusion.Formats.Archive;
using Illusion.Formats.Frames;
using Illusion.Formats.Frames.ObjectTypes;
using Illusion.Formats.Frames.Resources;
using Illusion.Formats.Geometry;
using Illusion.Formats.Hashing;
using Illusion.Formats.Mathematics;
using Illusion.Formats.Prefab;

namespace AstraConverter.Engine;

public sealed class GeometryBuildSummary
{
    public int SourceBodyTriangles { get; set; }
    public int DegenerateRemoved { get; set; }
    public int DuplicatesRemoved { get; set; }
    public int CoplanarShifted { get; set; }
    public int ZeroNormalsRepaired { get; set; }
    public int PackedBodyTriangles { get; set; }
    public int PackedBodyVertices { get; set; }
    public int RootTriangles { get; set; }
    public int ChildModelCount { get; set; }
    public int AnimatedPartsPacked { get; set; }
    public List<string> AnimatedBoneNamesInRoot { get; } = [];
    public float MaxRoundtripErrorMm { get; set; }
}

public static class GeometryAndRigConverter
{
    public const int MaxChunkTris = 21000;
    public const int MaxChunkVerts = 58000;
    public const float ChunkLodDistance = 999999995904f;
    public const VertexFlags BodyVertexDecl = (VertexFlags)1050581; // 40-byte Mafia II vehicle declaration
    public const SingleMeshFlags SkinnedBodyMeshFlags = (SingleMeshFlags)671088752;
    // Verified in mafia2.exe @ 0x0068B33C / 0x0068B3D7: UnkFlags == 0 makes C_Model::Load skip reading
    // PhysSplitSize+HitBoxSize+BlendMeshSplits+HitBoxes, desyncing the FrameResource stream and crashing at 0x014B0710!
    public const uint SkinnedBodyUnkFlags = 0x80000003u; // 2147483651u
    private static readonly byte[] RestZoneToken = [0x00, 0x17, 0x17, 0x17];

    private static readonly Dictionary<string, string> GtaToMafiaBoneMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["steeringwheel"] = "driving wheel",
        ["door_dside_f"] = "doorFL",
        ["door_pside_f"] = "doorFR",
        ["door_dside_r"] = "doorBL",
        ["door_pside_r"] = "doorBR",
        ["bonnet"] = "coverF",
        ["boot"] = "coverB",
        ["bumper_f"] = "bumperF",
        ["bumper_r"] = "bumperB",
        ["exhaust"] = "exhaust",
        ["exhaust_2"] = "exhaust",
        ["windscreen_wiper_l"] = "wiperL",
        ["windscreen_wiper_r"] = "wiperR",
        ["wiper_l"] = "wiperL",
        ["wiper_r"] = "wiperR",
    };

    // Priority order for fitting whole animated moving parts inside Root's 21k-tri / 58k-vert budget
    private static readonly string[] MovingPartPriority =
    [
        "driving wheel",
        "wiperL",
        "wiperR",
        "doorFL",
        "doorFR",
        "doorBL",
        "doorBR",
        "coverF",
        "coverB",
        "bumperF",
        "bumperB",
        "exhaust",
    ];

    private readonly struct TriCorner
    {
        public readonly Vector3 Pos;
        public readonly Vector3 Norm;
        public readonly Vector2 Uv;
        public TriCorner(Vector3 p, Vector3 n, Vector2 uv) { Pos = p; Norm = n; Uv = uv; }
    }

    private sealed class TriRecord
    {
        public TriCorner C0;
        public TriCorner C1;
        public TriCorner C2;
        public Vector3 FaceNorm;
        public int GeoOrder;
        public int TriOrder;
        public BuiltMaterialRecord Mat = null!;
        public int RenderBucket;
        public int SortBucket; // 0: opaque, 1: alpha non-glass, 2: inner glass, 3: outer glass
        public string TargetMafiaBone = "Rest bone";
        public byte Pool0RemapIdx;
    }

    private readonly struct QuantPt : IComparable<QuantPt>, IEquatable<QuantPt>
    {
        public readonly int X, Y, Z;
        public QuantPt(int x, int y, int z) { X = x; Y = y; Z = z; }
        public int CompareTo(QuantPt o)
        {
            int c = X.CompareTo(o.X); if (c != 0) return c;
            c = Y.CompareTo(o.Y); return c != 0 ? c : Z.CompareTo(o.Z);
        }
        public bool Equals(QuantPt o) => X == o.X && Y == o.Y && Z == o.Z;
        public override bool Equals(object? obj) => obj is QuantPt q && Equals(q);
        public override int GetHashCode() => HashCode.Combine(X, Y, Z);
    }

    private readonly struct DedupKey : IEquatable<DedupKey>
    {
        public readonly int ShaderId;
        public readonly QuantPt A, B, C;
        public DedupKey(int sh, QuantPt a, QuantPt b, QuantPt c) { ShaderId = sh; A = a; B = b; C = c; }
        public bool Equals(DedupKey o) => ShaderId == o.ShaderId && A.Equals(o.A) && B.Equals(o.B) && C.Equals(o.C);
        public override bool Equals(object? obj) => obj is DedupKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(ShaderId, A, B, C);
    }

    private readonly struct VertMergeKey : IEquatable<VertMergeKey>
    {
        public readonly ulong MatHash;
        public readonly byte RemapIdx;
        public readonly int Px, Py, Pz, Nx, Ny, Nz, U, V;
        public VertMergeKey(ulong mh, byte remapIdx, Vector3 p, Vector3 n, Vector2 uv)
        {
            MatHash = mh;
            RemapIdx = remapIdx;
            Px = (int)MathF.Round(p.X * 100000f);
            Py = (int)MathF.Round(p.Y * 100000f);
            Pz = (int)MathF.Round(p.Z * 100000f);
            Nx = (int)MathF.Round(n.X * 10000f);
            Ny = (int)MathF.Round(n.Y * 10000f);
            Nz = (int)MathF.Round(n.Z * 10000f);
            U = (int)MathF.Round(uv.X * 32768f);
            V = (int)MathF.Round(uv.Y * 32768f);
        }
        public bool Equals(VertMergeKey o) =>
            MatHash == o.MatHash && RemapIdx == o.RemapIdx &&
            Px == o.Px && Py == o.Py && Pz == o.Pz &&
            Nx == o.Nx && Ny == o.Ny && Nz == o.Nz && U == o.U && V == o.V;
        public override bool Equals(object? obj) => obj is VertMergeKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(MatHash, RemapIdx, Px, Py, Pz, Nx, Ny, HashCode.Combine(Nz, U, V));
    }

    // ---------- Stage 8 & 9: Align Doors, Hinges, Steering Wheel, Seat Dummies & PREFAB ----------

    public static void AlignDoorsSeatsAndSteering(
        ExtractedModData mod,
        ComputedVehicleSpec spec,
        FrameObjectModel rootModel,
        FrameResource fr,
        string extractedCarSdsDir,
        Action<StageProgress>? onProgress)
    {
        var skel = rootModel.GetSkeletonObject();
        var hier = rootModel.GetSkeletonHierarchyObject();
        var blend = rootModel.GetBlendInfoObject();
        var boneNames = skel.BoneNames ?? throw new InvalidDataException("Missing Root BoneNames");
        var parents = hier.ParentIndices ?? throw new InvalidDataException("Missing Root ParentIndices");
        var rest = rootModel.RestTransform ?? throw new InvalidDataException("Missing Root RestTransform");

        var boneIdxByName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < boneNames.Length; i++)
        {
            if (!string.IsNullOrEmpty(boneNames[i].String))
                boneIdxByName[boneNames[i].String!] = i;
        }

        Vector3 zShift = new(0f, 0f, spec.OriginZ);
        int hingesMoved = 0;

        // 1. Move animated bone pivots (preserving donor 3x3 hinge/steering rotation axes!)
        (string GtaAnchor, string MafiaBone)[] pivotPairs =
        [
            ("door_dside_f", "doorFL"),
            ("door_pside_f", "doorFR"),
            ("door_dside_r", "doorBL"),
            ("door_pside_r", "doorBR"),
            ("bonnet", "coverF"),
            ("boot", "coverB"),
            ("steeringwheel", "driving wheel"),
            ("bumper_f", "bumperF"),
            ("bumper_r", "bumperB"),
            ("exhaust", "exhaust"),
        ];

        foreach (var (gtaName, mafiaBone) in pivotPairs)
        {
            if (!mod.Anchors.TryGetValue(gtaName, out Vector3 gtaPos)) continue;
            if (!boneIdxByName.TryGetValue(mafiaBone, out int bi) || bi <= 1 || bi >= rest.Length) continue;

            Vector3 newWorldPos = gtaPos + zShift;
            Vector3 oldWorldPos = rest[bi].Translation;
            Vector3 delta = newWorldPos - oldWorldPos;

            Matrix4x4 m = rest[bi];
            m.M41 = newWorldPos.X;
            m.M42 = newWorldPos.Y;
            m.M43 = newWorldPos.Z;
            rest[bi] = m;
            hingesMoved++;

            // Shift direct child bones (e.g. window_doorFL, deform_doorFL) by the same delta
            for (int ci = 0; ci < rest.Length && ci < parents.Length; ci++)
            {
                if (parents[ci] == bi)
                {
                    Matrix4x4 cm = rest[ci];
                    cm.M41 += delta.X;
                    cm.M42 += delta.Y;
                    cm.M43 += delta.Z;
                    rest[ci] = cm;
                }
            }
        }

        WheelAndPhysicsConverter.SyncFullRigInvariants(rootModel, skel, hier, blend, rest);

        onProgress?.Invoke(PipelineStages.Make(
            8,
            $"تم ضبط {hingesMoved} مفصل باب وغطاء وأجزاء متحركة وفق إحداثيات المود.",
            1.0));

        // 2. Stage 9: Compute target world positions for Seats, Steering Hand Grips, Door Handles & Locks
        float halfBodyWidth = Math.Clamp((mod.BodyMax.X - mod.BodyMin.X) * 0.5f, 0.72f, 1.15f);
        Vector3 bodyMinWorld = mod.BodyMin + zShift;
        Vector3 bodyMaxWorld = mod.BodyMax + zShift;

        Vector3 seat0World = mod.Anchors.TryGetValue("seat_dside_f", out var sLF)
            ? sLF + zShift
            : new Vector3(-0.42f, 0.10f, spec.StaticWheelFrontZ + 0.18f);
        Vector3 seat1World = mod.Anchors.TryGetValue("seat_pside_f", out var sRF)
            ? sRF + zShift
            : new Vector3(-seat0World.X, seat0World.Y, seat0World.Z);
        Vector3 seat2World = mod.Anchors.TryGetValue("seat_dside_r", out var sLR)
            ? sLR + zShift
            : new Vector3(seat0World.X, seat0World.Y - 0.85f, seat0World.Z - 0.03f);
        Vector3 seat3World = mod.Anchors.TryGetValue("seat_pside_r", out var sRR)
            ? sRR + zShift
            : new Vector3(-seat2World.X, seat2World.Y, seat2World.Z);

        Vector3 steerWorld = mod.Anchors.TryGetValue("steeringwheel", out var stPos)
            ? stPos + zShift
            : (boneIdxByName.TryGetValue("driving wheel", out int dwIdx) ? rest[dwIdx].Translation : seat0World + new Vector3(0f, 0.36f, 0.34f));

        Vector3 doorFLWorld = boneIdxByName.TryGetValue("doorFL", out int dFL) ? rest[dFL].Translation : new Vector3(-halfBodyWidth, 0.85f, seat0World.Z + 0.15f);
        Vector3 doorFRWorld = boneIdxByName.TryGetValue("doorFR", out int dFR) ? rest[dFR].Translation : new Vector3(+halfBodyWidth, 0.85f, seat1World.Z + 0.15f);
        Vector3 doorBLWorld = boneIdxByName.TryGetValue("doorBL", out int dBL) ? rest[dBL].Translation : new Vector3(-halfBodyWidth, -0.20f, seat2World.Z + 0.15f);
        Vector3 doorBRWorld = boneIdxByName.TryGetValue("doorBR", out int dBR) ? rest[dBR].Translation : new Vector3(+halfBodyWidth, -0.20f, seat3World.Z + 0.15f);

        float outerHandleX = MathF.Max(MathF.Abs(doorFLWorld.X), halfBodyWidth - 0.04f);
        float innerLockX = MathF.Max(0.55f, outerHandleX - 0.16f);

        var targetAttachmentWorld = new Dictionary<string, Vector3>(StringComparer.Ordinal)
        {
            ["SEAT0"] = seat0World,
            ["SEAT1"] = seat1World,
            ["SEAT2"] = seat2World,
            ["SEAT3"] = seat3World,
            ["DWHEELL"] = steerWorld + new Vector3(-0.155f, -0.02f, 0.02f),
            ["DWHEELR"] = steerWorld + new Vector3(+0.155f, -0.02f, 0.02f),
            ["handleFL"] = new Vector3(-outerHandleX, doorFLWorld.Y - 0.82f, doorFLWorld.Z + 0.24f),
            ["handleFR"] = new Vector3(+outerHandleX, doorFRWorld.Y - 0.82f, doorFRWorld.Z + 0.24f),
            ["handleBL"] = new Vector3(-outerHandleX, doorBLWorld.Y - 0.76f, doorBLWorld.Z + 0.24f),
            ["handleBR"] = new Vector3(+outerHandleX, doorBRWorld.Y - 0.76f, doorBRWorld.Z + 0.24f),
            ["lockFL"] = new Vector3(-innerLockX, doorFLWorld.Y - 0.76f, doorFLWorld.Z + 0.32f),
            ["lockFR"] = new Vector3(+innerLockX, doorFRWorld.Y - 0.76f, doorFRWorld.Z + 0.32f),
            ["lockBL"] = new Vector3(-innerLockX, doorBLWorld.Y - 0.70f, doorBLWorld.Z + 0.32f),
            ["lockBR"] = new Vector3(+innerLockX, doorBRWorld.Y - 0.70f, doorBRWorld.Z + 0.32f),
        };

        foreach (var att in rootModel.AttachmentReferences ?? [])
        {
            if (att.Attachment == null) continue;
            string aName = att.Attachment.Name.String ?? "";
            if (!targetAttachmentWorld.TryGetValue(aName, out Vector3 desiredWorld)) continue;
            int jIdx = att.JointIndex;
            if (jIdx < 0 || jIdx >= rest.Length) continue;

            if (Matrix4x4.Invert(Affine(rest[jIdx]), out Matrix4x4 invBone))
            {
                // Preserve attachment's local rotation while placing its world translation at desiredWorld
                Matrix4x4 curWorld = Affine(att.Attachment.LocalTransform) * Affine(rest[jIdx]);
                curWorld.M41 = desiredWorld.X;
                curWorld.M42 = desiredWorld.Y;
                curWorld.M43 = desiredWorld.Z;
                att.Attachment.LocalTransform = curWorld * invBone;
            }
            att.Attachment.SetWorldTransform();
        }

        // Update PREFAB SeatPosition, DoorHandle, DoorLock, and ClimbBoxes to match world positions
        var sdsManifest = SdsManifest.Load(extractedCarSdsDir);
        string? pfPath = sdsManifest.GetFiles("PREFAB").FirstOrDefault();
        if (pfPath != null)
        {
            var pf = PrefabFile.Load(pfPath);
            if (pf.Car != null)
            {
                var seatWorldByHash = new Dictionary<ulong, Vector3>
                {
                    [Fnv64.Hash("SEAT0")] = seat0World,
                    [Fnv64.Hash("SEAT1")] = seat1World,
                    [Fnv64.Hash("SEAT2")] = seat2World,
                    [Fnv64.Hash("SEAT3")] = seat3World,
                };
                for (int i = 0; i < pf.Car.Seats.Count; i++)
                {
                    if (seatWorldByHash.TryGetValue(pf.Car.Seats[i].Frame, out Vector3 sp))
                    {
                        pf.SetCarValue(CarValueSlot.SeatPosition, i, 0, sp.X);
                        pf.SetCarValue(CarValueSlot.SeatPosition, i, 1, sp.Y);
                        pf.SetCarValue(CarValueSlot.SeatPosition, i, 2, sp.Z);
                    }
                }

                var doorPointsByHash = new Dictionary<ulong, (Vector3 Handle, Vector3 Lock)>
                {
                    [Fnv64.Hash("doorFL")] = (targetAttachmentWorld["handleFL"], targetAttachmentWorld["lockFL"]),
                    [Fnv64.Hash("doorFR")] = (targetAttachmentWorld["handleFR"], targetAttachmentWorld["lockFR"]),
                    [Fnv64.Hash("doorBL")] = (targetAttachmentWorld["handleBL"], targetAttachmentWorld["lockBL"]),
                    [Fnv64.Hash("doorBR")] = (targetAttachmentWorld["handleBR"], targetAttachmentWorld["lockBR"]),
                };
                for (int i = 0; i < pf.Car.Doors.Count; i++)
                {
                    if (doorPointsByHash.TryGetValue(pf.Car.Doors[i].Frame, out var dp))
                    {
                        for (int ax = 0; ax < 3; ax++)
                        {
                            float hv = ax == 0 ? dp.Handle.X : (ax == 1 ? dp.Handle.Y : dp.Handle.Z);
                            float lv = ax == 0 ? dp.Lock.X : (ax == 1 ? dp.Lock.Y : dp.Lock.Z);
                            pf.SetCarValue(CarValueSlot.DoorHandle, i, ax, hv);
                            pf.SetCarValue(CarValueSlot.DoorLock, i, ax, lv);
                        }
                    }
                }

                // Scale roof/hood/trunk ClimbBoxes gently to vehicle body bounds
                if (pf.Car.ClimbBoxes.Count >= 1)
                {
                    pf.SetCarValue(CarValueSlot.ClimbBoxMax, 0, 2, MathF.Max(1.30f, bodyMaxWorld.Z - 0.04f));
                }

                File.WriteAllBytes(pfPath, pf.ToBytes());
            }
        }

        onProgress?.Invoke(PipelineStages.Make(
            9,
            $"تم ضبط المقاعد الأربعة ومقود القيادة ({steerWorld.X:F2}, {steerWorld.Y:F2}, {steerWorld.Z:F2}) ومقابض الأبواب.",
            1.0));
    }

    // ---------- Stage 5: Convert Exterior, Interior & Animated Moving Parts into Skinned 40-Byte Models ----------

    public static GeometryBuildSummary BuildBodyAndMovingParts(
        ISceneDocument doc,
        FrameResource fr,
        ExtractedModData mod,
        ComputedVehicleSpec spec,
        IReadOnlyDictionary<int, BuiltMaterialRecord> bodyMaterials,
        Action<StageProgress>? onProgress)
    {
        if (doc is not SceneDocumentAdapter adapter)
            throw new InvalidOperationException("Expected SceneDocumentAdapter");

        var rootModel = fr.FrameObjects.Values.OfType<FrameObjectModel>()
            .FirstOrDefault(m => m.Name.String == "Root")
            ?? throw new InvalidOperationException("Donor Root FrameObjectModel not found");

        FrameEntry carFolder = (FrameEntry?)rootModel.Parent
            ?? throw new InvalidOperationException("Root model has no parent vehicle folder");

        // Build GTA bone index -> Mafia bone name mapping by walking ancestor bone chain
        string[] gtaBoneTarget = BuildGtaBoneToMafiaMap(mod.Bones);

        // Map Mafia bone name -> Root Pool 0 remap index
        var skel = rootModel.GetSkeletonObject();
        var blend = rootModel.GetBlendInfoObject();
        if (blend.BoneIndexInfos == null || blend.BoneIndexInfos.Length == 0)
            throw new InvalidDataException("Root BlendInfo has no BoneIndexInfos");

        int pool0Size = blend.BoneIndexInfos[0].BonesPerRemapPool[0];
        byte[] rootRemap = blend.BoneIndexInfos[0].BoneRemapIDs;
        var pool0RemapByBoneName = new Dictionary<string, byte>(StringComparer.Ordinal);
        var splitAvailableRemap = new HashSet<byte>(
            (rootModel.BlendMeshSplits ?? []).Select(sp => (byte)sp.BlendIndex));

        for (int r = 0; r < Math.Min(pool0Size, rootRemap.Length); r++)
        {
            byte globalBone = rootRemap[r];
            if (globalBone < skel.BoneNames.Length && splitAvailableRemap.Contains((byte)r))
            {
                string bName = skel.BoneNames[globalBone].String ?? "";
                if (!string.IsNullOrEmpty(bName))
                    pool0RemapByBoneName[bName] = (byte)r;
            }
        }

        if (!pool0RemapByBoneName.TryGetValue("Rest bone", out byte restPool0Remap))
            throw new InvalidDataException("'Rest bone' missing from Root Pool 0 / BlendMeshSplits");
        int restGlobalBoneIdx = Array.FindIndex(skel.BoneNames, b => b.String == "Rest bone");
        if (restGlobalBoneIdx <= 1)
            throw new InvalidDataException("Invalid 'Rest bone' global index in Root skeleton");

        var summary = new GeometryBuildSummary();
        Vector3 originOffset = new(0f, 0f, spec.OriginZ);

        onProgress?.Invoke(PipelineStages.Make(5, $"تنظيف وفحص {mod.BodyTriangles:N0} مثلث للهيكل الخارجي والداخلي...", 0.15));

        var rawTris = IngestAndFilterDegenerates(mod, bodyMaterials, gtaBoneTarget, pool0RemapByBoneName, restPool0Remap, originOffset, summary);
        var dedupTris = DeduplicateExactTriangles(rawTris, summary);
        summary.CoplanarShifted = ApplyCoplanarMicroOffset(dedupTris);

        onProgress?.Invoke(PipelineStages.Make(5, "تقسيم الأجزاء المتحركة والهيكل إلى شبكات 16-بت متوافقة مع Mafia II...", 0.45));

        var (rootTris, childTris) = PartitionRootWithAtomicMovingParts(dedupTris, pool0RemapByBoneName, restPool0Remap, summary);
        Vector3 carCenter = ComputeCentroid(dedupTris);
        var childChunks = BuildChildChunks(childTris, carCenter);

        // Rebuild Root (retains full 69-bone rig & supports multi-bone animated moving parts + primary body panels)
        RebuildSkinnedModel(adapter, fr, rootModel, rootTris, isRoot: true, spec.AssetPrefix, restGlobalBoneIdx, restPool0Remap, summary);
        summary.RootTriangles = rootTris.Count;

        // Rebuild child chunks (<prefix>s00..sNN) with Sport6 compact 3-bone Rest rig + Sport7 40-byte zone 00 17 17 17
        for (int c = 0; c < childChunks.Count; c++)
        {
            string chunkName = $"{spec.AssetPrefix}s{c:D2}";
            var childModel = CreateCompactRigidChildModel(fr, rootModel, carFolder, chunkName, restGlobalBoneIdx);
            RebuildSkinnedModel(adapter, fr, childModel, childChunks[c], isRoot: false, spec.AssetPrefix, restGlobalBoneIdx: 2, restRemapIdx: 0, summary);
            summary.ChildModelCount++;

            if ((c & 3) == 0)
            {
                onProgress?.Invoke(PipelineStages.Make(
                    5,
                    $"تحويل أجزاء الهيكل ({c + 1}/{childChunks.Count}): {chunkName}",
                    0.50 + 0.45 * ((c + 1.0) / Math.Max(1, childChunks.Count))));
            }
        }

        if (summary.SourceBodyTriangles != summary.PackedBodyTriangles + summary.DuplicatesRemoved + summary.DegenerateRemoved)
        {
            throw new InvalidOperationException(
                $"Triangle accounting mismatch: source={summary.SourceBodyTriangles} != packed({summary.PackedBodyTriangles}) + dup({summary.DuplicatesRemoved}) + degen({summary.DegenerateRemoved})");
        }

        onProgress?.Invoke(PipelineStages.Make(
            5,
            $"اكتمل تحويل الهيكل: {summary.PackedBodyTriangles:N0} مثلث ({1 + summary.ChildModelCount} شبكة، {summary.AnimatedPartsPacked} جزء متحرك في Root).",
            1.0));

        return summary;
    }

    private static string[] BuildGtaBoneToMafiaMap(BoneInfo[] gtaBones)
    {
        var map = new string[gtaBones.Length];
        for (int i = 0; i < gtaBones.Length; i++)
        {
            string target = "Rest bone";
            int cur = i;
            for (int depth = 0; cur >= 0 && cur < gtaBones.Length && depth < 64; depth++)
            {
                if (GtaToMafiaBoneMap.TryGetValue(gtaBones[cur].Name, out string? hit))
                {
                    target = hit;
                    break;
                }
                int parent = gtaBones[cur].ParentIndex;
                if (parent == cur) break;
                cur = parent;
            }
            map[i] = target;
        }
        return map;
    }

    private static List<TriRecord> IngestAndFilterDegenerates(
        ExtractedModData mod,
        IReadOnlyDictionary<int, BuiltMaterialRecord> bodyMats,
        string[] gtaBoneTarget,
        Dictionary<string, byte> pool0RemapByBoneName,
        byte restPool0Remap,
        Vector3 originOffset,
        GeometryBuildSummary summary)
    {
        var list = new List<TriRecord>(mod.BodyTriangles);

        for (int gIdx = 0; gIdx < mod.BodyGeos.Count; gIdx++)
        {
            var g = mod.BodyGeos[gIdx];
            var mat = bodyMats[g.ShaderId];
            int renderBucket = g.ShaderId >= 0 && g.ShaderId < mod.Shaders.Count ? mod.Shaders[g.ShaderId].RenderBucket : 0;

            int nVerts = g.Vertices.Length;
            var pos = new Vector3[nVerts];
            var origNorm = new Vector3[nVerts];
            var smoothAccum = new Vector3[nVerts];
            var uvs = new Vector2[nVerts];
            var vBones = new string[nVerts];

            for (int v = 0; v < nVerts; v++)
            {
                var vx = g.Vertices[v];
                pos[v] = vx.Position + originOffset;
                origNorm[v] = vx.Normal;
                uvs[v] = vx.Uv;
                string mb = vx.BoneIndex >= 0 && vx.BoneIndex < gtaBoneTarget.Length ? gtaBoneTarget[vx.BoneIndex] : "Rest bone";
                vBones[v] = pool0RemapByBoneName.ContainsKey(mb) ? mb : "Rest bone";
            }

            int nTris = g.TriangleCount;
            summary.SourceBodyTriangles += nTris;
            var surviving = new List<(ushort i0, ushort i1, ushort i2, Vector3 fn, int tOrd, string boneName)>(nTris);

            for (int t = 0; t < nTris; t++)
            {
                ushort i0 = g.Indices[t * 3];
                ushort i1 = g.Indices[t * 3 + 1];
                ushort i2 = g.Indices[t * 3 + 2];

                Vector3 cross = Vector3.Cross(pos[i1] - pos[i0], pos[i2] - pos[i0]);
                float area = 0.5f * cross.Length();
                if (!float.IsFinite(area) || area < 1e-10f)
                {
                    summary.DegenerateRemoved++;
                    continue;
                }
                Vector3 fn = Vector3.Normalize(cross);
                if (origNorm[i0].LengthSquared() < 1e-6f) smoothAccum[i0] += cross;
                if (origNorm[i1].LengthSquared() < 1e-6f) smoothAccum[i1] += cross;
                if (origNorm[i2].LengthSquared() < 1e-6f) smoothAccum[i2] += cross;

                // Majority vote across the triangle's 3 corners so each triangle binds cleanly to 1 bone
                string b0 = vBones[i0], b1 = vBones[i1], b2 = vBones[i2];
                string triBone = (b0 == b1 || b0 == b2) ? b0 : (b1 == b2 ? b1 : b0);
                surviving.Add((i0, i1, i2, fn, t, triBone));
            }

            var finalNorm = new Vector3[nVerts];
            for (int v = 0; v < nVerts; v++)
            {
                if (origNorm[v].LengthSquared() >= 1e-6f)
                {
                    finalNorm[v] = Vector3.Normalize(origNorm[v]);
                }
                else
                {
                    summary.ZeroNormalsRepaired++;
                    finalNorm[v] = smoothAccum[v].LengthSquared() >= 1e-20f
                        ? Vector3.Normalize(smoothAccum[v])
                        : Vector3.UnitZ;
                }
            }

            int tier = mat.IsGlass ? (mat.IsInnerGlass ? 2 : 3) : (mat.IsAlphaNonGlass ? 1 : 0);

            foreach (var s in surviving)
            {
                byte remap = pool0RemapByBoneName.GetValueOrDefault(s.boneName, restPool0Remap);
                list.Add(new TriRecord
                {
                    C0 = new TriCorner(pos[s.i0], finalNorm[s.i0], uvs[s.i0]),
                    C1 = new TriCorner(pos[s.i1], finalNorm[s.i1], uvs[s.i1]),
                    C2 = new TriCorner(pos[s.i2], finalNorm[s.i2], uvs[s.i2]),
                    FaceNorm = s.fn,
                    GeoOrder = gIdx,
                    TriOrder = s.tOrd,
                    Mat = mat,
                    RenderBucket = renderBucket,
                    SortBucket = tier,
                    TargetMafiaBone = s.boneName,
                    Pool0RemapIdx = remap,
                });
            }
        }
        return list;
    }

    private static QuantPt Quantize01mm(Vector3 p) => new(
        (int)MathF.Round(p.X * 10000f),
        (int)MathF.Round(p.Y * 10000f),
        (int)MathF.Round(p.Z * 10000f));

    private static List<TriRecord> DeduplicateExactTriangles(List<TriRecord> tris, GeometryBuildSummary summary)
    {
        var seen = new Dictionary<DedupKey, List<Vector3>>(tris.Count);
        var kept = new List<TriRecord>(tris.Count);

        foreach (var tri in tris)
        {
            var q0 = Quantize01mm(tri.C0.Pos);
            var q1 = Quantize01mm(tri.C1.Pos);
            var q2 = Quantize01mm(tri.C2.Pos);
            if (q1.CompareTo(q0) < 0) (q0, q1) = (q1, q0);
            if (q2.CompareTo(q1) < 0) (q1, q2) = (q2, q1);
            if (q1.CompareTo(q0) < 0) (q0, q1) = (q1, q0);

            var key = new DedupKey(tri.Mat.ShaderId, q0, q1, q2);
            if (!seen.TryGetValue(key, out var normals))
            {
                seen[key] = [tri.FaceNorm];
                kept.Add(tri);
                continue;
            }
            bool dup = false;
            for (int i = 0; i < normals.Count; i++)
            {
                if (Vector3.Dot(tri.FaceNorm, normals[i]) > 0f) { dup = true; break; }
            }
            if (dup) summary.DuplicatesRemoved++;
            else { normals.Add(tri.FaceNorm); kept.Add(tri); }
        }
        return kept;
    }

    private static int ApplyCoplanarMicroOffset(List<TriRecord> tris)
    {
        const float cellSize = 0.01f;
        const float maxDistSq = 0.0003f * 0.0003f;
        const float offsetMeters = 0.0004f; // +0.4 mm

        var grid = new Dictionary<(int, int, int), List<int>>();
        for (int i = 0; i < tris.Count; i++)
        {
            var tr = tris[i];
            if (tr.RenderBucket != 0 || tr.Mat.IsGlass || tr.Mat.IsAlphaNonGlass) continue;
            Vector3 mn = Vector3.Min(tr.C0.Pos, Vector3.Min(tr.C1.Pos, tr.C2.Pos));
            Vector3 mx = Vector3.Max(tr.C0.Pos, Vector3.Max(tr.C1.Pos, tr.C2.Pos));
            int x0 = (int)MathF.Floor((mn.X - 0.0005f) / cellSize), x1 = (int)MathF.Floor((mx.X + 0.0005f) / cellSize);
            int y0 = (int)MathF.Floor((mn.Y - 0.0005f) / cellSize), y1 = (int)MathF.Floor((mx.Y + 0.0005f) / cellSize);
            int z0 = (int)MathF.Floor((mn.Z - 0.0005f) / cellSize), z1 = (int)MathF.Floor((mx.Z + 0.0005f) / cellSize);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    for (int z = z0; z <= z1; z++)
                    {
                        var cell = (x, y, z);
                        if (!grid.TryGetValue(cell, out var bucket))
                        {
                            bucket = new List<int>(4);
                            grid[cell] = bucket;
                        }
                        bucket.Add(i);
                    }
        }

        int shifted = 0;
        for (int i = 0; i < tris.Count; i++)
        {
            var tr = tris[i];
            if (!tr.Mat.IsOverlay || tr.Mat.IsGlass) continue;
            Vector3 c = (tr.C0.Pos + tr.C1.Pos + tr.C2.Pos) / 3f;
            int cx = (int)MathF.Floor(c.X / cellSize);
            int cy = (int)MathF.Floor(c.Y / cellSize);
            int cz = (int)MathF.Floor(c.Z / cellSize);

            bool nearCoplanar = false;
            for (int dx = -1; dx <= 1 && !nearCoplanar; dx++)
                for (int dy = -1; dy <= 1 && !nearCoplanar; dy++)
                    for (int dz = -1; dz <= 1 && !nearCoplanar; dz++)
                    {
                        if (!grid.TryGetValue((cx + dx, cy + dy, cz + dz), out var bucket)) continue;
                        for (int b = 0; b < bucket.Count; b++)
                        {
                            var op = tris[bucket[b]];
                            if (Vector3.Dot(tr.FaceNorm, op.FaceNorm) <= 0.99f) continue;
                            if (PointToTriDistanceSq(c, op.C0.Pos, op.C1.Pos, op.C2.Pos) <= maxDistSq)
                            {
                                nearCoplanar = true;
                                break;
                            }
                        }
                    }

            if (!nearCoplanar) continue;
            tr.C0 = ShiftCorner(tr.C0, tr.FaceNorm, offsetMeters);
            tr.C1 = ShiftCorner(tr.C1, tr.FaceNorm, offsetMeters);
            tr.C2 = ShiftCorner(tr.C2, tr.FaceNorm, offsetMeters);
            shifted++;
        }
        return shifted;
    }

    private static TriCorner ShiftCorner(TriCorner c, Vector3 fallbackNorm, float dist)
    {
        Vector3 n = c.Norm.LengthSquared() >= 1e-6f ? Vector3.Normalize(c.Norm) : fallbackNorm;
        return new TriCorner(c.Pos + n * dist, c.Norm, c.Uv);
    }

    private static float PointToTriDistanceSq(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector3 ab = b - a, ac = c - a, ap = p - a;
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0f && d2 <= 0f) return Vector3.DistanceSquared(p, a);

        Vector3 bp = p - b;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0f && d4 <= d3) return Vector3.DistanceSquared(p, b);

        float vc = d1 * d4 - d3 * d2;
        if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            return Vector3.DistanceSquared(p, a + (d1 / (d1 - d3)) * ab);

        Vector3 cp = p - c;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0f && d5 <= d6) return Vector3.DistanceSquared(p, c);

        float vb = d5 * d2 - d1 * d6;
        if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            return Vector3.DistanceSquared(p, a + (d2 / (d2 - d6)) * ac);

        float va = d3 * d6 - d5 * d4;
        if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            return Vector3.DistanceSquared(p, b + ((d4 - d3) / ((d4 - d3) + (d5 - d6))) * (c - b));

        float denom = 1f / (va + vb + vc);
        return Vector3.DistanceSquared(p, a + ab * (vb * denom) + ac * (vc * denom));
    }

    private static (List<TriRecord> Root, List<TriRecord> Children) PartitionRootWithAtomicMovingParts(
        List<TriRecord> all,
        Dictionary<string, byte> pool0RemapByBoneName,
        byte restPool0Remap,
        GeometryBuildSummary summary)
    {
        var rootSet = new HashSet<TriRecord>(ReferenceEqualityComparer.Instance);
        var rootVerts = new HashSet<VertMergeKey>();

        // 1. Pack WHOLE moving parts atomically into Root (never half-splitting a door or hood!)
        var byBone = all
            .Where(t => t.TargetMafiaBone != "Rest bone")
            .GroupBy(t => t.TargetMafiaBone, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

        foreach (string partBone in MovingPartPriority)
        {
            if (!byBone.TryGetValue(partBone, out var partTris) || partTris.Count == 0)
                continue;

            bool fitsTris = rootSet.Count + partTris.Count <= MaxChunkTris;
            var testVerts = new HashSet<VertMergeKey>();
            if (fitsTris)
            {
                foreach (var tr in partTris) AddTriKeys(testVerts, tr, tr.Pool0RemapIdx);
            }
            int newVertCount = fitsTris ? testVerts.Count(k => !rootVerts.Contains(k)) : int.MaxValue;

            if (fitsTris && rootVerts.Count + newVertCount <= MaxChunkVerts)
            {
                foreach (var tr in partTris) rootSet.Add(tr);
                foreach (var k in testVerts) rootVerts.Add(k);
                summary.AnimatedPartsPacked++;
                summary.AnimatedBoneNamesInRoot.Add(partBone);
            }
            else
            {
                // Keep oversized moving part cohesive on Rest bone so it never splits/tears
                foreach (var tr in partTris)
                {
                    tr.TargetMafiaBone = "Rest bone";
                    tr.Pool0RemapIdx = restPool0Remap;
                }
            }
        }

        // Any remaining non-Rest bones not in priority list map cleanly to Rest bone
        foreach (var tr in all)
        {
            if (!rootSet.Contains(tr) && tr.TargetMafiaBone != "Rest bone")
            {
                tr.TargetMafiaBone = "Rest bone";
                tr.Pool0RemapIdx = restPool0Remap;
            }
        }

        // 2. Fill remaining Root capacity with primary-paint opaque Rest-bone panels (and ensure Root is never empty)
        var restCandidates = all
            .Where(t => !rootSet.Contains(t) && t.SortBucket == 0 && t.Mat.IsPaintPrimary)
            .Concat(all.Where(t => !rootSet.Contains(t) && t.SortBucket == 0 && !t.Mat.IsPaintPrimary))
            .ToList();

        foreach (var grp in restCandidates.GroupBy(t => t.GeoOrder))
        {
            int grpCnt = grp.Count();
            if (rootSet.Count > 0 && rootSet.Count + grpCnt > MaxChunkTris) continue;
            var testVerts = new HashSet<VertMergeKey>();
            foreach (var tr in grp) AddTriKeys(testVerts, tr, tr.Pool0RemapIdx);
            int added = testVerts.Count(k => !rootVerts.Contains(k));
            if (rootSet.Count > 0 && rootVerts.Count + added > MaxChunkVerts) continue;

            foreach (var tr in grp)
            {
                if (rootSet.Count >= MaxChunkTris || rootVerts.Count + 3 > MaxChunkVerts) break;
                rootSet.Add(tr);
                AddTriKeys(rootVerts, tr, tr.Pool0RemapIdx);
            }
        }

        if (rootSet.Count == 0)
        {
            foreach (var tr in all)
            {
                if (rootSet.Count >= MaxChunkTris || rootVerts.Count + 3 > MaxChunkVerts) break;
                tr.TargetMafiaBone = "Rest bone";
                tr.Pool0RemapIdx = restPool0Remap;
                rootSet.Add(tr);
                AddTriKeys(rootVerts, tr, restPool0Remap);
            }
        }

        Vector3 carCenter = ComputeCentroid(all);
        var rootList = all.Where(rootSet.Contains).ToList();
        SortRootTris(rootList, carCenter);

        var childList = all.Where(t => !rootSet.Contains(t)).ToList();
        return (rootList, childList);
    }

    private static void AddTriKeys(HashSet<VertMergeKey> set, TriRecord tr, byte remap)
    {
        ulong mh = tr.Mat.Hash;
        set.Add(new VertMergeKey(mh, remap, tr.C0.Pos, tr.C0.Norm, tr.C0.Uv));
        set.Add(new VertMergeKey(mh, remap, tr.C1.Pos, tr.C1.Norm, tr.C1.Uv));
        set.Add(new VertMergeKey(mh, remap, tr.C2.Pos, tr.C2.Norm, tr.C2.Uv));
    }

    private static int CountNewVerts(HashSet<VertMergeKey> set, TriRecord tr, byte remap)
    {
        ulong mh = tr.Mat.Hash;
        int n = 0;
        if (!set.Contains(new VertMergeKey(mh, remap, tr.C0.Pos, tr.C0.Norm, tr.C0.Uv))) n++;
        if (!set.Contains(new VertMergeKey(mh, remap, tr.C1.Pos, tr.C1.Norm, tr.C1.Uv))) n++;
        if (!set.Contains(new VertMergeKey(mh, remap, tr.C2.Pos, tr.C2.Norm, tr.C2.Uv))) n++;
        return n;
    }

    private static Vector3 ComputeCentroid(List<TriRecord> tris)
    {
        if (tris.Count == 0) return Vector3.Zero;
        Vector3 sum = Vector3.Zero;
        foreach (var t in tris) sum += (t.C0.Pos + t.C1.Pos + t.C2.Pos) / 3f;
        return sum / tris.Count;
    }

    private static float GlassDepthKey(TriRecord tr, Vector3 carCenter)
    {
        Vector3 mid = (tr.C0.Pos + tr.C1.Pos + tr.C2.Pos) / 3f;
        Vector3 radial = mid - carCenter;
        float facing = Vector3.Dot(radial, tr.FaceNorm);
        return (facing < 0f ? 0f : 1000f) + radial.LengthSquared();
    }

    private static void SortRootTris(List<TriRecord> tris, Vector3 carCenter)
    {
        // Group strictly by (SortBucket -> ShaderId/MatHash -> Pool0RemapIdx) so every (material, bone) slice is contiguous!
        tris.Sort((a, b) =>
        {
            int c = a.SortBucket.CompareTo(b.SortBucket); if (c != 0) return c;
            c = a.Mat.ShaderId.CompareTo(b.Mat.ShaderId); if (c != 0) return c;
            c = a.Pool0RemapIdx.CompareTo(b.Pool0RemapIdx); if (c != 0) return c;
            if (a.Mat.IsGlass)
            {
                int gc = GlassDepthKey(a, carCenter).CompareTo(GlassDepthKey(b, carCenter));
                if (gc != 0) return gc;
            }
            c = a.GeoOrder.CompareTo(b.GeoOrder); if (c != 0) return c;
            return a.TriOrder.CompareTo(b.TriOrder);
        });
    }

    private static void SortChildTris(List<TriRecord> tris, Vector3 carCenter)
    {
        tris.Sort((a, b) =>
        {
            int c = a.SortBucket.CompareTo(b.SortBucket); if (c != 0) return c;
            c = a.Mat.ShaderId.CompareTo(b.Mat.ShaderId); if (c != 0) return c;
            if (a.Mat.IsGlass)
            {
                int gc = GlassDepthKey(a, carCenter).CompareTo(GlassDepthKey(b, carCenter));
                if (gc != 0) return gc;
            }
            c = a.GeoOrder.CompareTo(b.GeoOrder); if (c != 0) return c;
            return a.TriOrder.CompareTo(b.TriOrder);
        });
    }

    private static List<List<TriRecord>> BuildChildChunks(List<TriRecord> childTris, Vector3 carCenter)
    {
        SortChildTris(childTris, carCenter);
        var chunks = new List<List<TriRecord>>();
        var cur = new List<TriRecord>(MaxChunkTris);
        var curVerts = new HashSet<VertMergeKey>();

        foreach (var tr in childTris)
        {
            int addVerts = CountNewVerts(curVerts, tr, 0);
            if (cur.Count >= MaxChunkTris || curVerts.Count + addVerts > MaxChunkVerts)
            {
                SortChildTris(cur, carCenter);
                chunks.Add(cur);
                cur = new List<TriRecord>(MaxChunkTris);
                curVerts.Clear();
            }
            cur.Add(tr);
            AddTriKeys(curVerts, tr, 0);
        }
        if (cur.Count > 0)
        {
            SortChildTris(cur, carCenter);
            chunks.Add(cur);
        }
        return chunks;
    }

    /// <summary>
    /// Creates a child FrameObjectModel already trimmed to Sport6's compact 3-bone [0, 1, Rest bone] ancestor rig
    /// so FrameResource stays ~69 KB instead of ~790 KB (well inside Mafia II's 292 KB car SlotRam budget!).
    /// </summary>
    private static FrameObjectModel CreateCompactRigidChildModel(
        FrameResource fr, FrameObjectModel rootModel, FrameEntry carFolder, string name, int rootRestBoneIdx)
    {
        var model = fr.ConstructFrameAssetOfType<FrameObjectModel>();
        model.Name.Set(name);
        model.IsOnFrameTable = false;
        model.SetParent(ParentInfo.ParentType.ParentIndex1, carFolder);
        model.SetParent(ParentInfo.ParentType.ParentIndex2, carFolder);
        model.LocalTransform = Matrix4x4.Identity;
        model.SetWorldTransform();

        model.Geometry = fr.ConstructFrameAssetOfType<FrameGeometry>();
        model.Material = fr.ConstructFrameAssetOfType<FrameMaterial>();
        model.BlendInfo = fr.ConstructFrameAssetOfType<FrameBlendInfo>();
        model.Skeleton = fr.ConstructFrameAssetOfType<FrameSkeleton>();
        model.SkeletonHierarchy = fr.ConstructFrameAssetOfType<FrameSkeletonHierarchy>();
        model.Refs[FrameEntryRefTypes.Geometry] = model.Geometry.RefID;
        model.Refs[FrameEntryRefTypes.Material] = model.Material.RefID;
        model.Refs[FrameEntryRefTypes.BlendInfo] = model.BlendInfo.RefID;
        model.Refs[FrameEntryRefTypes.Skeleton] = model.Skeleton.RefID;
        model.Refs[FrameEntryRefTypes.SkeletonHierarchy] = model.SkeletonHierarchy.RefID;
        model.Refs[FrameEntryRefTypes.Parent1] = carFolder.RefID;
        model.Refs[FrameEntryRefTypes.Parent2] = carFolder.RefID;

        int[] keep = [0, 1, rootRestBoneIdx];
        var rs = rootModel.Skeleton;
        var rb = rootModel.BlendInfo;

        model.RestTransform = keep.Select(i => rootModel.RestTransform[i]).ToArray();
        model.UnkTransform = rootModel.UnkTransform;

        model.Skeleton.IDType = rs.IDType;
        model.Skeleton.NumBlendIDs = 1;
        model.Skeleton.NumUnkCount2 = 3;
        model.Skeleton.NumBones = [3, 3, 3, 3];
        model.Skeleton.LodRemapIDCount = [1];
        model.Skeleton.BoneNames = keep.Select(i => rs.BoneNames[i]).ToArray();
        model.Skeleton.JointTransforms = keep.Select(i => rs.JointTransforms[i]).ToArray();
        model.Skeleton.WorldTransforms = keep.Select(i => rs.WorldTransforms[i]).ToArray();
        model.Skeleton.BoneLODUsage = [0, 0, 1];
        model.Skeleton.MappingForBlendingInfos =
        [
            new FrameSkeleton.MappingForBlendingInfo
            {
                Bounds = keep.Select(i => rs.MappingForBlendingInfos[0].Bounds[i]).ToArray(),
                RefToUsageArray = [0, 0, 0],
                UsageArray = [2],
            }
        ];

        model.SkeletonHierarchy.Unk01 = rootModel.SkeletonHierarchy.Unk01;
        model.SkeletonHierarchy.ParentIndices = [255, 0, 1];
        model.SkeletonHierarchy.LastChildIndices = [1, 2, 2];
        model.SkeletonHierarchy.UnkData = [3, 1, 2, 0];

        model.BlendInfo.BoneTransforms = [rb.BoneTransforms[0], rb.BoneTransforms[rootRestBoneIdx - 1]];
        model.BlendInfo.BoneIndexInfos =
        [
            new FrameBlendInfo.BoneIndexInfo
            {
                BonesPerRemapPool = [1, 0, 0, 0, 0, 0, 0, 0],
                BoneRemapIDs = [2],
                SkinnedMaterialInfo = [],
            }
        ];

        // Single clean split pointing to remap index 0 (bone 2 = Rest bone)
        var templateSplit = rootModel.BlendMeshSplits.First();
        var singleSplit = new FrameObjectModel.WeightedByMeshSplit(templateSplit)
        {
            BlendIndex = 0,
            Data = [new FrameObjectModel.BlendMeshSplitInfo(templateSplit.Data[0])],
        };
        model.BlendMeshSplits = [singleSplit];
        model.HitBoxes = [new FrameObjectModel.HitBoxInfo(rootModel.HitBoxes[0])];
        model.AttachmentReferences = [];
        model.UnkFlags = rootModel.UnkFlags != 0 ? rootModel.UnkFlags : SkinnedBodyUnkFlags;
        model.DeformPartIndex = 255;
        return model;
    }

    private static float Wrap01(float x)
    {
        if (!float.IsFinite(x)) return 0f;
        float r = x - MathF.Floor(x);
        return r < 0f ? r + 1f : r;
    }

    private static void RebuildSkinnedModel(
        SceneDocumentAdapter adapter,
        FrameResource fr,
        FrameObjectModel model,
        List<TriRecord> tris,
        bool isRoot,
        string assetPrefix,
        int restGlobalBoneIdx,
        byte restRemapIdx,
        GeometryBuildSummary summary)
    {
        var vertList = new List<(Vector3 Pos, Vector3 Norm, Vector2 Uv, BuiltMaterialRecord Mat, byte RemapIdx)>(tris.Count * 2);
        var vertMap = new Dictionary<VertMergeKey, uint>(tris.Count * 2);
        var indices = new List<uint>(tris.Count * 3);
        var slots = new List<FrameLOD.RebuiltMaterialSlot>();
        var matStructs = new List<MaterialStruct>();

        // Track contiguous face bursts per (RemapIdx -> MaterialSlotIndex -> List<FacesBurst>)
        var burstsByRemap = new Dictionary<byte, Dictionary<int, List<FrameObjectModel.FacesBurst>>>();

        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);

        uint GetOrAddVert(TriCorner c, BuiltMaterialRecord mat, byte remap)
        {
            var key = new VertMergeKey(mat.Hash, remap, c.Pos, c.Norm, c.Uv);
            if (vertMap.TryGetValue(key, out uint existing)) return existing;
            uint idx = (uint)vertList.Count;
            vertList.Add((c.Pos, c.Norm, c.Uv, mat, remap));
            vertMap[key] = idx;
            lo = Vector3.Min(lo, c.Pos);
            hi = Vector3.Max(hi, c.Pos);
            return idx;
        }

        int cursor = 0;
        while (cursor < tris.Count)
        {
            var first = tris[cursor];
            ulong matHash = first.Mat.Hash;
            string matName = first.Mat.Name;
            int matSlotIdx = matStructs.Count;
            int matStartIndex = indices.Count;
            Vector3 sMin = new(float.MaxValue), sMax = new(float.MinValue);
            int matFaces = 0;

            while (cursor < tris.Count && tris[cursor].Mat.Hash == matHash)
            {
                byte curRemap = isRoot ? tris[cursor].Pool0RemapIdx : restRemapIdx;
                int burstStart = indices.Count;
                int burstFaces = 0;

                while (cursor < tris.Count &&
                       tris[cursor].Mat.Hash == matHash &&
                       (isRoot ? tris[cursor].Pool0RemapIdx : restRemapIdx) == curRemap)
                {
                    var tr = tris[cursor++];
                    uint i0 = GetOrAddVert(tr.C0, tr.Mat, curRemap);
                    uint i1 = GetOrAddVert(tr.C1, tr.Mat, curRemap);
                    uint i2 = GetOrAddVert(tr.C2, tr.Mat, curRemap);
                    indices.Add(i0); indices.Add(i1); indices.Add(i2);
                    sMin = Vector3.Min(sMin, Vector3.Min(tr.C0.Pos, Vector3.Min(tr.C1.Pos, tr.C2.Pos)));
                    sMax = Vector3.Max(sMax, Vector3.Max(tr.C0.Pos, Vector3.Max(tr.C1.Pos, tr.C2.Pos)));
                    matFaces++;
                    burstFaces++;
                }

                if (!burstsByRemap.TryGetValue(curRemap, out var byMat))
                {
                    byMat = new Dictionary<int, List<FrameObjectModel.FacesBurst>>();
                    burstsByRemap[curRemap] = byMat;
                }
                if (!byMat.TryGetValue(matSlotIdx, out var fbList))
                {
                    fbList = new List<FrameObjectModel.FacesBurst>();
                    byMat[matSlotIdx] = fbList;
                }
                fbList.Add(new FrameObjectModel.FacesBurst
                {
                    StartIndex = checked((ushort)burstStart),
                    NumFaces = checked((ushort)burstFaces),
                });
            }

            slots.Add(new FrameLOD.RebuiltMaterialSlot(matHash, matStartIndex, matFaces, sMin, sMax));
            matStructs.Add(new MaterialStruct
            {
                StartIndex = matStartIndex,
                NumFaces = matFaces,
                MaterialHash = matHash,
                MaterialName = matName,
            });
        }

        int nVerts = vertList.Count;
        if (nVerts > 65535 || indices.Count > 65535)
            throw new InvalidOperationException($"{model.Name.String}: 16-bit buffer overflow (verts={nVerts}, indices={indices.Count})");

        var posArr = new Vector3[nVerts];
        var normArr = new Vector3[nVerts];
        var uvArr = new Vector2[nVerts];
        for (int i = 0; i < nVerts; i++)
        {
            posArr[i] = vertList[i].Pos;
            normArr[i] = vertList[i].Norm;
            uvArr[i] = vertList[i].Uv;
        }
        uint[] idxArr = indices.ToArray();
        var (tangents, binormals) = TangentGenerator.Compute(posArr, normArr, uvArr, idxArr);

        var vertices = new Vertex[nVerts];
        for (int i = 0; i < nVerts; i++)
        {
            var (vp, vn, vuv, mat, remap) = vertList[i];
            var vx = new Vertex
            {
                Position = vp,
                Normal = vn,
                Tangent = tangents[i],
                Binormal = binormals[i],
                DamageGroup = 0,
            };
            vx.UVs[0] = new Half2(vuv.X, vuv.Y);
            vx.UVs[1] = new Half2(Wrap01(vuv.X), Wrap01(vuv.Y));
            vx.UVs[2] = new Half2(0f, 1f);
            vx.UVs[3] = new Half2(0f, 0f);
            vx.BoneWeights[0] = 1f;
            vx.BoneIDs[0] = remap;

            if (mat.IsPaintPrimary)
            {
                vx.Color0[0] = 255; vx.Color0[1] = 0; vx.Color0[2] = 0; vx.Color0[3] = 255;
            }
            else if (mat.IsPaintSecondary)
            {
                vx.Color0[0] = 0; vx.Color0[1] = 255; vx.Color0[2] = 0; vx.Color0[3] = 255;
            }
            else
            {
                vx.Color0[0] = 255; vx.Color0[1] = 255; vx.Color0[2] = 255; vx.Color0[3] = 255;
            }
            vertices[i] = vx;
        }

        Vector3 ext = hi - lo;
        float scale = MathF.Max(1e-5f, MathF.Max(ext.X / 65534f, MathF.Max(ext.Y / 65534f, ext.Z / 32766f)) * 1.001f);
        VertexLayout.ComputeOffsets(BodyVertexDecl, out int stride);
        if (stride != 40)
            throw new InvalidOperationException($"Expected 40-byte vertex stride for BodyVertexDecl, got {stride}");

        byte[] vbBytes = VertexCompressor.CompressBuffer(new byte[40 * nVerts], vertices, BodyVertexDecl, lo, scale);

        // Stamp verified Sport7 rest-zone token [00 17 17 17] at offset +24 on every vertex
        for (int i = 0; i < nVerts; i++)
        {
            Buffer.BlockCopy(RestZoneToken, 0, vbBytes, i * 40 + 24, 4);
        }

        var back = VertexTranslator.DecompressBuffer(vbBytes, nVerts, BodyVertexDecl, lo, scale);
        float maxErrMm = 0f;
        for (int i = 0; i < nVerts; i++)
        {
            float errMm = Vector3.Distance(back[i].Position, vertices[i].Position) * 1000f;
            if (!float.IsFinite(errMm))
                throw new InvalidDataException($"Non-finite roundtrip vertex in {model.Name.String}");
            if (errMm > maxErrMm) maxErrMm = errMm;
        }
        if (maxErrMm > summary.MaxRoundtripErrorMm)
            summary.MaxRoundtripErrorMm = maxErrMm;

        string mName = model.Name.String ?? "Root";
        var oldLodHashes = new HashSet<ulong>();
        if (isRoot && model.Geometry?.LOD != null)
        {
            foreach (var l in model.Geometry.LOD)
            {
                oldLodHashes.Add(l.VertexBufferRef.Hash);
                oldLodHashes.Add(l.IndexBufferRef.Hash);
            }
        }
        // Namespace Root VB/IB hashes per vehicle prefix so multiple custom cars NEVER collide in Mafia II's global buffer map (0x01470AF0)
        string bufKey = isRoot ? $"{assetPrefix}_{mName}" : mName;
        var vbRef = new HashName(); vbRef.Set($"{bufKey}_VB_0");
        var ibRef = new HashName(); ibRef.Set($"{bufKey}_IB_0");
        foreach (ulong oh in oldLodHashes)
        {
            if (oh != vbRef.Hash) fr.VertexBuffers.Remove(oh);
            if (oh != ibRef.Hash) fr.IndexBuffers.Remove(oh);
        }

        var vb = new VertexBuffer(vbRef.Hash) { Data = vbBytes };
        var ib = new IndexBuffer(ibRef.Hash);
        ib.SetFormat(1); // 16-bit D3DFMT_INDEX16
        ib.SetData(idxArr);

        fr.VertexBuffers.Remove(vbRef.Hash);
        fr.IndexBuffers.Remove(ibRef.Hash);
        fr.VertexBuffers.TryAddToPool(vb);
        fr.IndexBuffers.TryAddToPool(ib);
        adapter.MarkVertexBufferDirty(vb.Hash);
        adapter.MarkIndexBufferDirty(ib.Hash);

        model.Geometry.NumLods = 1;
        model.Geometry.Unk01 = 0;
        model.Geometry.DecompressionOffset = lo;
        model.Geometry.DecompressionFactor = scale;
        model.Geometry.LOD =
        [
            FrameLOD.CreateRebuilt(ChunkLodDistance, ibRef, vbRef, BodyVertexDecl, nVerts, 2, tris.Count, slots)
        ];

        model.Material.NumLods = 1;
        model.Material.LodMatCount = [matStructs.Count];
        model.Material.Bounds = new BoundingBox(lo, hi);
        model.Material.Materials = [matStructs.ToArray()];

        // Update BlendInfo & BlendMeshSplits with exact 1x face coverage per bone & material slot
        var info0 = model.BlendInfo.BoneIndexInfos[0];
        info0.SkinnedMaterialInfo = Enumerable.Repeat(
            new FrameBlendInfo.SkinnedMaterialInfo { AssignedPoolIndex = 0, NumWeightsPerVertex = 1 },
            matStructs.Count).ToArray();
        model.BlendInfo.BoneIndexInfos = [info0];
        model.BlendInfo.Bound = new BoundingBox(lo, hi);

        if (model.Skeleton.MappingForBlendingInfos.Length > 1)
            model.Skeleton.MappingForBlendingInfos = [model.Skeleton.MappingForBlendingInfos[0]];
        model.Skeleton.LodRemapIDCount = [info0.BoneRemapIDs.Length];

        foreach (var split in model.BlendMeshSplits)
        {
            foreach (var part in split.Data)
                part.Data = [];
        }

        foreach (var (remapIdx, byMat) in burstsByRemap)
        {
            var split = model.BlendMeshSplits.FirstOrDefault(x => x.BlendIndex == remapIdx)
                ?? throw new InvalidDataException($"Missing BlendMeshSplit for remap index {remapIdx} on {mName}");
            var miniBursts = new List<FrameObjectModel.MiniMaterialBurst>(byMat.Count);
            foreach (var (mSlot, fBursts) in byMat.OrderBy(k => k.Key))
            {
                miniBursts.Add(new FrameObjectModel.MiniMaterialBurst
                {
                    MaterialIndex = checked((ushort)mSlot),
                    Data = fBursts.ToArray(),
                });
            }
            split.Data[0].Data = miniBursts.ToArray();
        }

        model.Boundings = new BoundingBox(lo, hi);
        model.SingleMeshFlags = SkinnedBodyMeshFlags;
        model.UnkFlags = SkinnedBodyUnkFlags;
        model.DeformPartIndex = 255;
        model.RecomputeSplitCounters();

        if (!BlendPoolTables.Sync(model))
            throw new InvalidOperationException($"BlendPoolTables.Sync failed on {mName}");
        BoneBoundsBuilder.Rebuild(model, BoneBoundsBuilder.Rule.AnyInfluence);
        if (!HitBoxBuilder.Rebuild(model))
            throw new InvalidOperationException($"HitBoxBuilder.Rebuild failed on {mName}");

        summary.PackedBodyTriangles += tris.Count;
        summary.PackedBodyVertices += nVerts;
    }

    private static Matrix4x4 Affine(Matrix4x4 m)
    {
        m.M14 = 0f; m.M24 = 0f; m.M34 = 0f; m.M44 = 1f;
        return m;
    }
}
