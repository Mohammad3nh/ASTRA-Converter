#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using Illusion.Assets;
using Illusion.Assets.Cars;
using Illusion.Assets.Frames;
using Illusion.Assets.Sds;
using Illusion.Assets.Text;
using Illusion.Assets.Textures;
using Illusion.Domain;
using Illusion.Formats;
using Illusion.Formats.Archive;
using Illusion.Formats.EntityData;
using Illusion.Formats.Frames;
using Illusion.Formats.Frames.ObjectTypes;
using Illusion.Formats.Geometry;
using Illusion.Formats.Materials;
using Illusion.Formats.Materials.Versions;
using Illusion.Formats.Prefab;
using Illusion.Formats.ResourceFormats;

namespace AstraConverter.Engine;

public static class SdsBuilderAndVerifier
{
    // Verified Mafia II Classic PC (mafia2.exe) hardware pool invariants:
    //  - 0x014B78DE: cmp eax, 100000h  (1,048,576 B hard cap per IndexBufferPool)
    //  - 0x014B787E: cmp eax, 1400000h (20,971,520 B hard cap per VertexBufferPool)
    //  - 0x016A7994: mov edx, 65h      (16-bit D3DFMT_INDEX16 only in pooled IBs)
    //  - 0x014BF84D: mov edi, 80h      (128 buffers max per pool)
    public const uint MaxIndexPoolBytes = 0x100000u;
    public const uint MaxVertexPoolBytes = 0x1400000u;
    public const int MaxBuffersPerPool = 128;

    private static uint Align4(uint bytes) => (bytes + 3u) & ~3u;

    private static uint AlignMiB(long bytes, int mibStep = 4)
    {
        long unit = mibStep * 1024L * 1024L;
        long aligned = ((bytes + unit - 1) / unit) * unit;
        return checked((uint)aligned);
    }

    // ---------- Stage 17 (in Staging): Hermetic Donor Clone & Table Registration ----------

    public static (int VehicleId, int TextId) CloneDonorInStage(
        string stageRoot,
        string donorStem,
        string astraModelName,
        string displayTitle,
        int? desiredVehicleId = null,
        int? desiredTextId = null)
    {
        if (!MafiaEnvironment.IsInitialized)
            throw new InvalidOperationException("MafiaEnvironment must be initialized to stageRoot before CloneDonorInStage");

        string pcDir = MafiaEnvironment.PcFolder;
        string sdsDir = Path.Combine(pcDir, "sds");
        var tablesSds = new FileInfo(Path.Combine(sdsDir, "tables", "tables.sds"));
        var ingameSds = new FileInfo(Path.Combine(sdsDir, "tables", "ingame.sds"));
        var donorCarSds = new FileInfo(Path.Combine(sdsDir, "cars", donorStem.ToLowerInvariant() + ".sds"));
        var targetCarSds = new FileInfo(Path.Combine(sdsDir, "cars", astraModelName.ToLowerInvariant() + ".sds"));

        if (!donorCarSds.Exists)
            throw new FileNotFoundException($"Donor vehicle SDS missing in stage: {donorCarSds.FullName}");
        if (!tablesSds.Exists || !ingameSds.Exists)
            throw new FileNotFoundException("tables.sds or ingame.sds missing in stage");

        var textSdsFiles = Directory.GetDirectories(pcDir, "sds_*")
            .Select(d => new FileInfo(Path.Combine(d, "text", "text_default.sds")))
            .Where(f => f.Exists)
            .ToList();

        SdsWriter.EnsureMemoryRequirements(donorCarSds);

        string tablesExt = SdsMeshLoader.EnsureExtracted(tablesSds);
        string ingameExt = SdsMeshLoader.EnsureExtracted(ingameSds);
        string donorExt = SdsMeshLoader.EnsureExtracted(donorCarSds);
        string targetExt = MafiaEnvironment.ExtractedDir(targetCarSds);
        var textExts = textSdsFiles.Select(SdsMeshLoader.EnsureExtracted).ToArray();

        if (Directory.Exists(targetExt))
            Directory.Delete(targetExt, recursive: true);

        var folders = new CarCloneFolders(
            tablesExt,
            ingameExt,
            [(donorExt, targetExt)],
            textExts);

        CarCloneResult? cloneRes = CarCloner.CloneExtracted(
            folders, donorStem, astraModelName, traffic: false, title: displayTitle, out string? refusal);
        if (cloneRes == null)
            throw new InvalidOperationException($"CarCloner refused '{astraModelName}': {refusal}");

        int clonedVehId = cloneRes.VehicleId;
        int clonedTextId = cloneRes.TextId ?? (60001000 + clonedVehId);
        int finalVehId = desiredVehicleId is > 0 ? desiredVehicleId.Value : clonedVehId;
        int finalTextId = desiredTextId is > 0
            ? desiredTextId.Value
            : (desiredVehicleId is > 0 ? 60001000 + finalVehId : clonedTextId);

        if (finalVehId != clonedVehId || finalTextId != clonedTextId)
        {
            string vehTblPath = Path.Combine(tablesExt, "tables", "vehicles.tbl");
            var vehTbl = GameTable.Load(vehTblPath);
            int vRow = vehTbl.FindRow(2, astraModelName);
            if (vRow >= 0)
            {
                bool idTakenByOther = false;
                for (int r = 0; r < vehTbl.RowCount; r++)
                {
                    if (r != vRow && (int)vehTbl.Cell(r, 0) == finalVehId)
                    {
                        idTakenByOther = true;
                        break;
                    }
                }
                if (idTakenByOther)
                {
                    finalVehId = clonedVehId;
                    finalTextId = clonedTextId;
                }
                else
                {
                    vehTbl.SetCell(vRow, 0, finalVehId);
                    vehTbl.SetCell(vRow, 3, finalTextId);
                    File.WriteAllBytes(vehTblPath, vehTbl.ToBytes());

                    foreach (string pcPath in Directory.GetFiles(ingameExt, "PaintCombinations.tbl", SearchOption.AllDirectories))
                    {
                        var pcTbl = GameTable.Load(pcPath);
                        int pRow = pcTbl.FindRow(1, astraModelName);
                        if (pRow >= 0)
                        {
                            pcTbl.SetCell(pRow, 0, finalVehId);
                            File.WriteAllBytes(pcPath, pcTbl.ToBytes());
                        }
                    }

                    if (finalTextId != clonedTextId)
                    {
                        string oldPrefix = GameText.Key(clonedTextId) + ":";
                        foreach (string txtExt in textExts)
                        {
                            foreach (string tdbPath in Directory.GetFiles(txtExt, "TextDatabase.dat", SearchOption.AllDirectories))
                            {
                                byte[] rawBytes = File.ReadAllBytes(tdbPath);
                                bool hasBom = rawBytes.Length >= 3 && rawBytes[0] == 0xEF && rawBytes[1] == 0xBB && rawBytes[2] == 0xBF;
                                var lines = File.ReadAllLines(tdbPath, Encoding.UTF8)
                                    .Where(l => !l.StartsWith(oldPrefix, StringComparison.Ordinal))
                                    .ToArray();
                                File.WriteAllLines(tdbPath, lines, new UTF8Encoding(hasBom));
                                GameText.Add(tdbPath, finalTextId, displayTitle);
                            }
                        }
                    }
                }
            }
        }

        DateTime now = DateTime.Now;
        SdsWriter.PackSds(targetCarSds, createBackup: false, now);
        SdsWriter.PackSds(tablesSds, createBackup: false, now);
        SdsWriter.PackSds(ingameSds, createBackup: false, now);
        foreach (var tf in textSdsFiles)
            SdsWriter.PackSds(tf, createBackup: false, now);

        // Clean extracted working folders so subsequent SdsMeshLoader.LoadHierarchy starts completely fresh
        foreach (string extDir in new[] { tablesExt, ingameExt, donorExt, targetExt }.Concat(textExts))
        {
            if (Directory.Exists(extDir))
                SdsWriter.DeleteExtracted(extDir);
        }

        return (finalVehId, finalTextId);
    }

    // ---------- Write Body DDS Textures into Car SDS ----------

    public static List<string> WriteBodyTexturesToCarSds(
        string extractedCarSdsDir,
        string carsUniversalSdsPath,
        IEnumerable<string> neededBodyTextures,
        string ddsSourceDir)
    {
        var uniArc = SdsArchive.Open(carsUniversalSdsPath);
        uniArc.ResolveEntryNames();
        var uniSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(uniArc.ResourceInfoXml))
        {
            var xdoc = new XmlDocument();
            xdoc.LoadXml(uniArc.ResourceInfoXml);
            var nodes = xdoc.SelectNodes("//ResourceInfo[TypeName='Texture']/SourceDataDescription");
            if (nodes != null)
            {
                foreach (XmlNode n in nodes)
                    uniSet.Add(n.InnerText);
            }
        }

        var written = new List<string>();
        foreach (string tName in neededBodyTextures.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            string ddsPath = Path.Combine(ddsSourceDir, tName);
            if (File.Exists(ddsPath) && !uniSet.Contains(tName))
            {
                byte[]? top = File.Exists(ddsPath + ".top") ? File.ReadAllBytes(ddsPath + ".top") : null;
                ArchiveTextureWriter.Write(extractedCarSdsDir, tName, File.ReadAllBytes(ddsPath), top);
                written.Add(tName);
            }
        }
        return written;
    }

    // ---------- Sport8 IndexBufferPool (<= 1 MiB) & VertexBufferPool (<= 20 MiB) Automatic Splitter ----------

    public sealed class LoaderSimResult
    {
        public byte Version { get; init; }
        public uint DeclaredBufferCount { get; init; }
        public uint DeclaredTotalBytes { get; init; }
        public uint AcceptedBytes { get; init; }
        public int AcceptedCount { get; init; }
        public int RejectedCount { get; init; }
        public Dictionary<ulong, uint[]> Buffers { get; } = new();
    }

    /// <summary>
    /// Instruction-exact simulation of mafia2.exe LoadIndexBufferPool (0x014F2556)
    /// and C_IndexBufferPool::AddBuffer (0x014B78D0 -> cmp eax, 100000h).
    /// </summary>
    public static LoaderSimResult SimulateMafia2IndexPoolLoader(byte[] ibpBytes, uint maxPoolBytes = MaxIndexPoolBytes)
    {
        if (ibpBytes == null || ibpBytes.Length < 9)
            throw new InvalidDataException("Truncated IndexBufferPool header");
        byte ver = ibpBytes[0];
        if (ver != 3)
            throw new InvalidDataException($"Unsupported IndexBufferPool version {ver}");
        uint nbuf = BitConverter.ToUInt32(ibpBytes, 1);
        uint totalBytes = BitConverter.ToUInt32(ibpBytes, 5);
        if ((totalBytes & 0x80000000u) != 0)
            throw new InvalidDataException("32-bit IndexBufferPool flag (0x80000000) is unsupported by Mafia II Classic PC");
        if (nbuf == 0 || totalBytes == 0)
            throw new InvalidDataException("Empty IndexBufferPool is discarded by mafia2.exe");

        var res = new LoaderSimResult
        {
            Version = ver,
            DeclaredBufferCount = nbuf,
            DeclaredTotalBytes = totalBytes,
        };

        int pos = 9;
        uint deviceOffset = 0;
        uint poolTotalBytes = 0;
        int accepted = 0, rejected = 0;

        for (uint i = 0; i < nbuf; i++)
        {
            if (pos + 16 > ibpBytes.Length)
                throw new InvalidDataException($"Truncated IB header at {i}");
            ulong hash = BitConverter.ToUInt64(ibpBytes, pos);
            int fmt = BitConverter.ToInt32(ibpBytes, pos + 8);
            uint byteLen = BitConverter.ToUInt32(ibpBytes, pos + 12);
            pos += 16;

            if (fmt != 1)
                throw new InvalidDataException($"Unsupported pooled index format {fmt}: Mafia II requires 16-bit format 1");
            if (byteLen == 0 || (byteLen & 1) != 0 || pos + byteLen > ibpBytes.Length)
                throw new InvalidDataException($"Invalid index buffer byteLen {byteLen} at {i}");

            int count = (int)(byteLen / 2);
            var idx = new uint[count];
            for (int k = 0; k < count; k++) idx[k] = BitConverter.ToUInt16(ibpBytes, pos + k * 2);
            pos += (int)byteLen;

            deviceOffset += Align4(byteLen);
            if (!res.Buffers.TryAdd(hash, idx))
                throw new InvalidDataException($"Duplicate IB hash 0x{hash:X16} inside single IBP");

            if ((ulong)poolTotalBytes + byteLen <= maxPoolBytes)
            {
                poolTotalBytes += Align4(byteLen);
                accepted++;
            }
            else
            {
                rejected++;
            }
        }

        if (pos != ibpBytes.Length || deviceOffset != totalBytes)
            throw new InvalidDataException($"IndexBufferPool byte accounting mismatch: pos={pos}/{ibpBytes.Length}, aligned={deviceOffset}/{totalBytes}");

        var finalRes = new LoaderSimResult
        {
            Version = ver,
            DeclaredBufferCount = nbuf,
            DeclaredTotalBytes = totalBytes,
            AcceptedBytes = poolTotalBytes,
            AcceptedCount = accepted,
            RejectedCount = rejected,
        };
        foreach (var kv in res.Buffers) finalRes.Buffers[kv.Key] = kv.Value;
        return finalRes;
    }

    /// <summary>
    /// Splits any oversized IndexBufferPool (> 1 MiB or > 128 buffers) or VertexBufferPool (> 20 MiB or > 128 buffers)
    /// into contiguous Mafia II-compliant pools at their exact archive positions, updating ResourceInfoXml 1-to-1.
    /// </summary>
    public static int EnsureBufferPoolsWithinEngineCaps(string sdsFilePath)
    {
        var arc = SdsArchive.Open(sdsFilePath);
        bool modified = false;

        // 1. Check ALL IndexBufferPool entries (iterate backwards so splice indices stay invariant)
        var ibpIndices = Enumerable.Range(0, arc.Entries.Count)
            .Where(i => arc.ResourceTypes[arc.Entries[i].TypeId].Name == "IndexBufferPool")
            .ToList();

        for (int k = ibpIndices.Count - 1; k >= 0; k--)
        {
            int targetIdx = ibpIndices[k];
            var ibpEntry = arc.Entries[targetIdx];
            var sim = SimulateMafia2IndexPoolLoader(ibpEntry.Data!, MaxIndexPoolBytes);
            if (sim.RejectedCount > 0 || sim.DeclaredTotalBytes > MaxIndexPoolBytes || sim.DeclaredBufferCount > MaxBuffersPerPool)
            {
                var sourcePool = new IndexBufferPool(new MemoryStream(ibpEntry.Data!, false));
                var slices = PartitionIndexPool(sourcePool);

                var newEntries = new List<ResourceEntry>(arc.Entries.Count - 1 + slices.Count);
                for (int i = 0; i < targetIdx; i++) newEntries.Add(arc.Entries[i]);
                foreach (var sl in slices)
                {
                    newEntries.Add(new ResourceEntry
                    {
                        TypeId = ibpEntry.TypeId,
                        Version = ibpEntry.Version,
                        Data = sl.Bytes,
                        SlotRamRequired = 0,
                        SlotVramRequired = sl.AlignedBytes,
                        OtherRamRequired = 0,
                        OtherVramRequired = 0,
                    });
                }
                for (int i = targetIdx + 1; i < arc.Entries.Count; i++) newEntries.Add(arc.Entries[i]);

                arc.ResourceInfoXml = RewritePoolXml(
                    arc.ResourceInfoXml ?? "",
                    targetIdx,
                    "IndexBufferPool",
                    slices.Select(s => s.AlignedBytes).ToList(),
                    arc.Entries.Count);

                arc.Entries.Clear();
                arc.Entries.AddRange(newEntries);
                modified = true;
            }
        }

        // 2. Check ALL VertexBufferPool entries (<= 20 MiB and <= 128 buffers)
        var vbpIndices = Enumerable.Range(0, arc.Entries.Count)
            .Where(i => arc.ResourceTypes[arc.Entries[i].TypeId].Name == "VertexBufferPool")
            .ToList();

        for (int k = vbpIndices.Count - 1; k >= 0; k--)
        {
            int targetIdx = vbpIndices[k];
            var vbpEntry = arc.Entries[targetIdx];
            var vbPool = new VertexBufferPool(new MemoryStream(vbpEntry.Data!, false));
            long vbTotal = vbPool.Buffers.Values.Sum(v => (long)v.Data.Length);
            if (vbTotal > MaxVertexPoolBytes || vbPool.Buffers.Count > MaxBuffersPerPool)
            {
                var slices = PartitionVertexPool(vbPool);
                var newEntries = new List<ResourceEntry>(arc.Entries.Count - 1 + slices.Count);
                for (int i = 0; i < targetIdx; i++) newEntries.Add(arc.Entries[i]);
                foreach (var sl in slices)
                {
                    newEntries.Add(new ResourceEntry
                    {
                        TypeId = vbpEntry.TypeId,
                        Version = vbpEntry.Version,
                        Data = sl.Bytes,
                        SlotRamRequired = 0,
                        SlotVramRequired = sl.TotalBytes,
                        OtherRamRequired = 0,
                        OtherVramRequired = 0,
                    });
                }
                for (int i = targetIdx + 1; i < arc.Entries.Count; i++) newEntries.Add(arc.Entries[i]);

                arc.ResourceInfoXml = RewritePoolXml(
                    arc.ResourceInfoXml ?? "",
                    targetIdx,
                    "VertexBufferPool",
                    slices.Select(s => s.TotalBytes).ToList(),
                    arc.Entries.Count);

                arc.Entries.Clear();
                arc.Entries.AddRange(newEntries);
                modified = true;
            }
        }

        if (modified)
        {
            // Recompute archive-level totals so header matches entry sums 100%
            uint sRam = 0, sVram = 0, oRam = 0, oVram = 0;
            foreach (var e in arc.Entries)
            {
                sRam += e.SlotRamRequired;
                sVram += e.SlotVramRequired;
                oRam += e.OtherRamRequired;
                oVram += e.OtherVramRequired;
            }
            arc.SlotRamRequired = sRam;
            arc.SlotVramRequired = sVram;
            arc.OtherRamRequired = oRam;
            arc.OtherVramRequired = oVram;

            using var fs = File.Create(sdsFilePath);
            arc.Save(fs, new SdsWriteOptions());
        }

        var checkArc = modified ? SdsArchive.Open(sdsFilePath) : arc;
        return checkArc.Entries.Count(e => checkArc.ResourceTypes[e.TypeId].Name == "IndexBufferPool");
    }

    // ---------- Shipped-Grade SlotRamRequired & OtherRamRequired Calibration ----------

    public const uint MaxSafeCarSlotRamBytes = 286000u;     // Mafia II sdsconfig.bin 'car' slot RAM cap = 292,096 B
    public const uint MaxSafeCarUnivSlotRamBytes = 220992u; // Mafia II sdsconfig.bin 'car_univers' slot RAM cap = 220,992 B

    /// <summary>
    /// Applies shipped Mafia II runtime RAM/OtherRam overhead to a freshly packed car SDS so the engine's
    /// SlotRam arena never under-allocates FrameResource or PREFAB (preventing 0x014B0710 / SlotRam heap corruption).
    /// Synchronizes both ResourceEntry headers, ResourceInfoXml nodes, and top-level SdsArchive totals 1-to-1.
    /// </summary>
    public static void EnsureShippedCarMemoryRequirements(string carSdsPath, string donorCarSdsPath)
    {
        var donorArc = SdsArchive.Open(donorCarSdsPath);
        var arc = SdsArchive.Open(carSdsPath);

        uint donorFrLen = 69830u, donorFrSr = 72601u, donorFrOr = 811u;
        uint donorPfLen = 21710u, donorPfSr = 36004u;
        uint donorEffSr = 15921u, donorEffLen = 15673u;
        uint donorEdsSr = 20498u, donorEdsLen = 20468u;
        uint donorFntSr = 128u, donorFntLen = 108u;
        double donorItemRatio = 1.062;

        long dItemLen = 0, dItemSr = 0;
        foreach (var de in donorArc.Entries)
        {
            string tn = donorArc.ResourceTypes[de.TypeId].Name;
            uint dl = (uint)(de.Data?.Length ?? 0);
            switch (tn)
            {
                case "FrameResource":
                    donorFrLen = Math.Max(1u, dl);
                    donorFrSr = Math.Max(dl, de.SlotRamRequired);
                    donorFrOr = Math.Max(811u, de.OtherRamRequired);
                    break;
                case "PREFAB":
                    donorPfLen = Math.Max(1u, dl);
                    donorPfSr = Math.Max(dl, de.SlotRamRequired);
                    break;
                case "Effects":
                    donorEffLen = Math.Max(1u, dl);
                    donorEffSr = Math.Max(dl, de.SlotRamRequired);
                    break;
                case "EntityDataStorage":
                    donorEdsLen = Math.Max(1u, dl);
                    donorEdsSr = Math.Max(dl, de.SlotRamRequired);
                    break;
                case "FrameNameTable":
                    donorFntLen = Math.Max(1u, dl);
                    donorFntSr = Math.Max(dl, de.SlotRamRequired);
                    break;
                case "ItemDesc":
                    dItemLen += dl;
                    dItemSr += de.SlotRamRequired;
                    break;
            }
        }
        if (dItemLen > 0 && dItemSr > dItemLen)
            donorItemRatio = (double)dItemSr / dItemLen;

        // Count FrameObjectModel instances in this car so FrameResource SlotRam & OtherRam scale with model count
        int modelCount = 1;
        int frIdx = -1;
        for (int i = 0; i < arc.Entries.Count; i++)
        {
            if (arc.ResourceTypes[arc.Entries[i].TypeId].Name == "FrameResource")
            {
                frIdx = i;
                var fr = new FrameResource();
                fr.ReadFromFile(new MemoryStream(arc.Entries[i].Data!, false));
                modelCount = Math.Max(1, fr.FrameObjects.Values.OfType<FrameObjectModel>().Count());
                break;
            }
        }

        uint nonFrSlotRam = 0;
        for (int i = 0; i < arc.Entries.Count; i++)
        {
            var e = arc.Entries[i];
            string tn = arc.ResourceTypes[e.TypeId].Name;
            uint dl = (uint)(e.Data?.Length ?? 0);

            switch (tn)
            {
                case "Effects":
                    e.SlotRamRequired = Math.Max(e.SlotRamRequired,
                        Math.Max(donorEffSr, (uint)Math.Ceiling(dl * ((double)donorEffSr / donorEffLen))));
                    break;
                case "EntityDataStorage":
                    e.SlotRamRequired = Math.Max(e.SlotRamRequired,
                        Math.Max(donorEdsSr, (uint)Math.Ceiling(dl * ((double)donorEdsSr / donorEdsLen))));
                    break;
                case "FrameNameTable":
                    e.SlotRamRequired = Math.Max(e.SlotRamRequired, dl + Math.Max(20u, donorFntSr > donorFntLen ? donorFntSr - donorFntLen : 20u));
                    break;
                case "ItemDesc":
                    e.SlotRamRequired = Math.Max(e.SlotRamRequired, Math.Max(dl + 40u, (uint)Math.Ceiling(dl * donorItemRatio)));
                    break;
                case "PREFAB":
                {
                    double pfRatio = Math.Max(1.66, (double)donorPfSr / donorPfLen);
                    e.SlotRamRequired = Math.Max(e.SlotRamRequired, Math.Max(donorPfSr, (uint)Math.Ceiling(dl * pfRatio)));
                    break;
                }
            }

            if (i != frIdx)
                nonFrSlotRam += e.SlotRamRequired;
        }

        if (frIdx >= 0)
        {
            var frEntry = arc.Entries[frIdx];
            uint frLen = (uint)(frEntry.Data?.Length ?? 0);
            int extraModels = Math.Max(0, modelCount - 1);
            // Match proven Sport8/Sport11 (30 models, FR=69.5KB -> SR=100.9KB, OR=9.2KB) while staying inside 292 KB car slot RAM
            uint targetFrSr = Math.Max(
                (uint)Math.Ceiling(frLen * 1.48),
                donorFrSr + (uint)(extraModels * 1024));
            uint targetFrOr = Math.Max(
                (uint)Math.Ceiling(frLen * 0.14),
                donorFrOr + (uint)(extraModels * 300));

            uint maxFrSr = MaxSafeCarSlotRamBytes > nonFrSlotRam ? MaxSafeCarSlotRamBytes - nonFrSlotRam : frLen + 4096u;
            uint minFrSr = (uint)Math.Ceiling(frLen * 1.12);
            frEntry.SlotRamRequired = Math.Max(frEntry.SlotRamRequired, Math.Min(targetFrSr, Math.Max(minFrSr, maxFrSr)));
            frEntry.OtherRamRequired = Math.Max(frEntry.OtherRamRequired, targetFrOr);
        }

        // Sync ResourceInfoXml nodes 1-to-1 with ResourceEntry figures
        if (!string.IsNullOrWhiteSpace(arc.ResourceInfoXml))
        {
            var doc = new XmlDocument { PreserveWhitespace = true };
            doc.LoadXml(arc.ResourceInfoXml);
            XmlNodeList? infos = doc.DocumentElement?.SelectNodes("ResourceInfo");
            if (infos == null || infos.Count != arc.Entries.Count)
                throw new InvalidDataException($"ResourceInfoXml count mismatch in {Path.GetFileName(carSdsPath)}");

            for (int i = 0; i < arc.Entries.Count; i++)
            {
                var e = arc.Entries[i];
                XmlNode node = infos[i]!;
                SetXmlUint(node, ["SlotRamRequired", "SlotRAMRequired"], e.SlotRamRequired);
                SetXmlUint(node, ["SlotVRamRequired", "SlotVramRequired"], e.SlotVramRequired);
                SetXmlUint(node, ["OtherRamRequired", "OtherRAMRequired"], e.OtherRamRequired);
                SetXmlUint(node, ["OtherVRamRequired", "OtherVramRequired"], e.OtherVramRequired);
            }
            arc.ResourceInfoXml = doc.OuterXml;
        }

        uint sRam = 0, sVram = 0, oRam = 0, oVram = 0;
        foreach (var e in arc.Entries)
        {
            sRam += e.SlotRamRequired;
            sVram += e.SlotVramRequired;
            oRam += e.OtherRamRequired;
            oVram += e.OtherVramRequired;
        }
        arc.SlotRamRequired = sRam;
        arc.SlotVramRequired = sVram;
        arc.OtherRamRequired = oRam;
        arc.OtherVramRequired = oVram;

        using var fs = File.Create(carSdsPath);
        arc.Save(fs, new SdsWriteOptions());
    }

    private static void SetXmlUint(XmlNode parent, string[] candidateTags, uint value)
    {
        foreach (string tag in candidateTags)
        {
            XmlNode? n = parent.SelectSingleNode(tag);
            if (n != null)
            {
                n.InnerText = value.ToString(CultureInfo.InvariantCulture);
                return;
            }
        }
    }

    private static List<(byte[] Bytes, uint AlignedBytes)> PartitionIndexPool(IndexBufferPool source)
    {
        var slices = new List<(byte[] Bytes, uint AlignedBytes)>();
        var current = new IndexBufferPool();
        uint alignedBytes = 0;

        void Flush()
        {
            if (current.Buffers.Count == 0) return;
            using var ms = new MemoryStream();
            current.WriteToFile(ms);
            byte[] bytes = ms.ToArray();
            var sim = SimulateMafia2IndexPoolLoader(bytes, MaxIndexPoolBytes);
            if (sim.RejectedCount != 0 || sim.AcceptedCount != current.Buffers.Count)
                throw new InvalidDataException("Partitioned IndexBufferPool failed Mafia II 1 MiB loader simulation");
            slices.Add((bytes, alignedBytes));
            current = new IndexBufferPool();
            alignedBytes = 0;
        }

        foreach (var (hash, buf) in source.Buffers)
        {
            if (buf.IndexFormat != 1)
                throw new InvalidDataException($"IndexBuffer 0x{hash:X16} is not 16-bit format 1");
            uint len = buf.GetLength();
            uint alignedLen = Align4(len);
            if (len == 0 || alignedLen > MaxIndexPoolBytes)
                throw new InvalidDataException($"Single IndexBuffer 0x{hash:X16} size {alignedLen} invalid");

            if (current.Buffers.Count > 0 &&
                ((ulong)alignedBytes + alignedLen > MaxIndexPoolBytes || current.Buffers.Count >= MaxBuffersPerPool))
            {
                Flush();
            }

            var copy = new IndexBuffer(buf.Hash);
            copy.SetFormat(1);
            copy.SetData(buf.GetData().ToArray());
            current.Buffers.Add(copy.Hash, copy);
            alignedBytes += alignedLen;
        }
        Flush();
        return slices;
    }

    private static List<(byte[] Bytes, uint TotalBytes)> PartitionVertexPool(VertexBufferPool source)
    {
        var slices = new List<(byte[] Bytes, uint TotalBytes)>();
        var current = new VertexBufferPool();
        uint totalBytes = 0;

        void Flush()
        {
            if (current.Buffers.Count == 0) return;
            using var ms = new MemoryStream();
            current.WriteToFile(ms);
            slices.Add((ms.ToArray(), totalBytes));
            current = new VertexBufferPool();
            totalBytes = 0;
        }

        foreach (var (_, buf) in source.Buffers)
        {
            uint len = (uint)buf.Data.Length;
            if (len == 0 || len > MaxVertexPoolBytes)
                throw new InvalidDataException($"Single VertexBuffer 0x{buf.Hash:X16} size {len} invalid");

            if (current.Buffers.Count > 0 &&
                ((ulong)totalBytes + len > MaxVertexPoolBytes || current.Buffers.Count >= MaxBuffersPerPool))
            {
                Flush();
            }

            current.Buffers.Add(buf.Hash, new VertexBuffer(buf.Hash) { Data = buf.Data.ToArray() });
            totalBytes += len;
        }
        Flush();
        return slices;
    }

    private static string RewritePoolXml(
        string xml,
        int targetEntryIndex,
        string expectedTypeName,
        IReadOnlyList<uint> newVramSizes,
        int expectedOriginalEntries)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        doc.LoadXml(xml);
        XmlNode root = doc.DocumentElement ?? throw new InvalidDataException("Missing ResourceInfoXml root");
        XmlNodeList infos = root.SelectNodes("ResourceInfo") ?? throw new InvalidDataException("Missing ResourceInfo nodes");
        if (infos.Count != expectedOriginalEntries)
            throw new InvalidDataException($"ResourceInfo count {infos.Count} != {expectedOriginalEntries}");

        XmlNode target = infos[targetEntryIndex]!;
        if (target.SelectSingleNode("TypeName")?.InnerText != expectedTypeName)
            throw new InvalidDataException($"ResourceInfo[{targetEntryIndex}] is not {expectedTypeName}");

        XmlNode vramTemplate = target.SelectSingleNode("SlotVRamRequired")
                            ?? target.SelectSingleNode("SlotVramRequired")
                            ?? throw new InvalidDataException("Missing SlotVRamRequired tag");
        string vramTag = vramTemplate.Name;

        foreach (uint sz in newVramSizes)
        {
            XmlNode clone = target.CloneNode(true);
            clone.SelectSingleNode(vramTag)!.InnerText = sz.ToString(CultureInfo.InvariantCulture);
            XmlNode? ramNode = clone.SelectSingleNode("SlotRamRequired") ?? clone.SelectSingleNode("SlotRAMRequired");
            if (ramNode != null) ramNode.InnerText = "0";
            root.InsertBefore(clone, target);
        }
        root.RemoveChild(target);
        return doc.OuterXml;
    }

    // ---------- Native C# sdsconfig.bin VRAM Budget Patcher & Round-Trip Verifier (Sport10 Port) ----------

    public static byte[] BuildPatchedSdsConfig(
        byte[] vanillaSdsConfigBytes,
        long requiredCarsUniversalVram,
        long requiredMaxSingleCarVram)
    {
        // Dynamic headroom while keeping Total RAM 100.0% untouched (0-byte RAM delta!)
        uint targetCarUniversVram = Math.Max(24u * 1024u * 1024u, AlignMiB(requiredCarsUniversalVram + 12L * 1024L * 1024L, 4));
        uint targetCarSlotVram = Math.Max(40u * 1024u * 1024u, AlignMiB(requiredMaxSingleCarVram + 8L * 1024L * 1024L, 4));
        uint target3CarSlotVram = checked(targetCarSlotVram * 3u);
        uint targetCarsPoolVram = checked(targetCarSlotVram * 11u); // 5 x car + 2 x 3car_in_one == 11 x car

        var origParsed = ParseSdsConfig(vanillaSdsConfigBytes);
        byte[] patched = vanillaSdsConfigBytes.ToArray();
        int touched = 0;

        foreach (var s in origParsed.Statics)
        {
            if (s.Name == "car_univers")
            {
                BitConverter.GetBytes(targetCarUniversVram).CopyTo(patched, s.Pos + 12);
                touched++;
            }
        }

        foreach (var p in origParsed.Pools)
        {
            if (p.Name == "cars")
            {
                BitConverter.GetBytes(targetCarsPoolVram).CopyTo(patched, p.Pos + 6);
                touched++;
                foreach (var c in p.Configs)
                {
                    BitConverter.GetBytes(targetCarsPoolVram).CopyTo(patched, c.Pos + 6);
                    touched++;
                    foreach (var sl in c.Slots)
                    {
                        if (sl.Name == "car")
                        {
                            BitConverter.GetBytes(targetCarSlotVram).CopyTo(patched, sl.Pos + 12);
                            touched++;
                        }
                        else if (sl.Name == "3car_in_one")
                        {
                            BitConverter.GetBytes(target3CarSlotVram).CopyTo(patched, sl.Pos + 12);
                            touched++;
                        }
                    }
                }
            }
        }

        if (touched != 7)
            throw new InvalidDataException($"Expected 7 patched VRAM fields in sdsconfig.bin, patched {touched}");

        var verifyParsed = ParseSdsConfig(patched);
        if (verifyParsed.TotalRam != origParsed.TotalRam)
            throw new InvalidDataException($"sdsconfig.bin Total RAM changed! ({origParsed.TotalRam} -> {verifyParsed.TotalRam})");

        foreach (var p in verifyParsed.Pools)
        {
            foreach (var c in p.Configs)
            {
                long slotSum = c.Slots.Sum(sl => (long)sl.Count * sl.Vram);
                if (slotSum != c.Vram || c.Vram > p.Vram)
                    throw new InvalidDataException($"sdsconfig.bin pool '{p.Name}' config '{c.Name}' VRAM sum mismatch");
            }
        }

        return patched;
    }

    private sealed record SdsCfgSlot(int Pos, string Name, ushort Count, uint Ram, uint Vram);
    private sealed record SdsCfgConfig(int Pos, string Name, uint Ram, uint Vram, List<SdsCfgSlot> Slots);
    private sealed record SdsCfgPool(int Pos, string Name, uint Ram, uint Vram, List<SdsCfgConfig> Configs);
    private sealed record SdsCfgParsed(long TotalRam, long TotalVram, List<SdsCfgSlot> Statics, List<SdsCfgPool> Pools);

    private static SdsCfgParsed ParseSdsConfig(byte[] buf)
    {
        if (buf.Length < 16 || buf[0] != (byte)'p' || buf[1] != (byte)'s' || buf[2] != (byte)'d' || buf[3] != (byte)'s')
            throw new InvalidDataException("Invalid sdsconfig.bin magic (expected 'psds')");

        uint ver = BitConverter.ToUInt32(buf, 4);
        int slen = checked((int)BitConverter.ToUInt32(buf, 8));
        if (ver != 2 || 12 + slen > buf.Length)
            throw new InvalidDataException($"Unsupported sdsconfig.bin version {ver}");

        byte[] sraw = new byte[slen];
        for (int i = 0; i < slen; i++) sraw[i] = (byte)(~buf[12 + i] & 0xFF);

        string GetStr(ushort off)
        {
            if (off == 0xFFFF) return "";
            int end = Array.IndexOf(sraw, (byte)0, off);
            if (end < 0) end = sraw.Length;
            return Encoding.ASCII.GetString(sraw, off, end - off);
        }

        int pos = 12 + slen;
        ushort nGroups = BitConverter.ToUInt16(buf, pos); pos += 2;
        if (nGroups != 1)
            throw new InvalidDataException($"Unexpected sdsconfig.bin group count {nGroups}");

        pos += 2; // group name off
        ushort nStatic = BitConverter.ToUInt16(buf, pos); pos += 2;
        var statics = new List<SdsCfgSlot>(nStatic);
        for (int i = 0; i < nStatic; i++)
        {
            int rPos = pos;
            ushort nOff = BitConverter.ToUInt16(buf, pos);
            ushort cnt = BitConverter.ToUInt16(buf, pos + 2);
            uint ram = BitConverter.ToUInt32(buf, pos + 8);
            uint vram = BitConverter.ToUInt32(buf, pos + 12);
            pos += 16;
            statics.Add(new SdsCfgSlot(rPos, GetStr(nOff), cnt, ram, vram));
        }

        ushort nPools = BitConverter.ToUInt16(buf, pos); pos += 2;
        var pools = new List<SdsCfgPool>(nPools);
        for (int i = 0; i < nPools; i++)
        {
            int pPos = pos;
            ushort pnOff = BitConverter.ToUInt16(buf, pos); pos += 2;
            uint pRam = BitConverter.ToUInt32(buf, pos);
            uint pVram = BitConverter.ToUInt32(buf, pos + 4); pos += 8;
            ushort nCfgs = BitConverter.ToUInt16(buf, pos); pos += 2;
            var cfgs = new List<SdsCfgConfig>(nCfgs);
            for (int c = 0; c < nCfgs; c++)
            {
                int cPos = pos;
                ushort cnOff = BitConverter.ToUInt16(buf, pos); pos += 2;
                uint cRam = BitConverter.ToUInt32(buf, pos);
                uint cVram = BitConverter.ToUInt32(buf, pos + 4); pos += 8;
                pos += 1; // is_default
                ushort nSlots = BitConverter.ToUInt16(buf, pos); pos += 2;
                var slots = new List<SdsCfgSlot>(nSlots);
                for (int s = 0; s < nSlots; s++)
                {
                    int sPos = pos;
                    ushort snOff = BitConverter.ToUInt16(buf, pos);
                    ushort sCnt = BitConverter.ToUInt16(buf, pos + 2);
                    uint sRam = BitConverter.ToUInt32(buf, pos + 8);
                    uint sVram = BitConverter.ToUInt32(buf, pos + 12);
                    pos += 16;
                    slots.Add(new SdsCfgSlot(sPos, GetStr(snOff), sCnt, sRam, sVram));
                }
                cfgs.Add(new SdsCfgConfig(cPos, GetStr(cnOff), cRam, cVram, slots));
            }
            pools.Add(new SdsCfgPool(pPos, GetStr(pnOff), pRam, pVram, cfgs));
        }

        if (pos != buf.Length)
            throw new InvalidDataException($"Trailing bytes in sdsconfig.bin ({pos} != {buf.Length})");

        long totalRam = statics.Sum(s => (long)s.Count * s.Ram) + pools.Sum(p => (long)p.Ram);
        long totalVram = statics.Sum(s => (long)s.Count * s.Vram) + pools.Sum(p => (long)p.Vram);
        return new SdsCfgParsed(totalRam, totalVram, statics, pools);
    }

    // ---------- Stage 13: Full Structural & Binary Output Integrity Verification ----------

    public static VerificationSummary VerifyStageOutputs(
        string stageRoot,
        ComputedVehicleSpec spec,
        GeometryBuildSummary geoSummary,
        int wheelRimTris,
        int wheelTireTris,
        int materialsCreated,
        Action<StageProgress>? onProgress)
    {
        onProgress?.Invoke(PipelineStages.Make(13, "التحقق من مخازن الفهارس والرؤوس والخامات وجداول اللعبة...", 0.2));

        string carSdsPath = Path.Combine(stageRoot, "pc", "sds", "cars", spec.CarSdsFileName);
        string univSdsPath = Path.Combine(stageRoot, "pc", "sds", "cars", "cars_universal.sds");
        string mtlPath = Path.Combine(stageRoot, "edit", "materials", "default.mtl");
        string tablesSdsPath = Path.Combine(stageRoot, "pc", "sds", "tables", "tables.sds");
        string ingameSdsPath = Path.Combine(stageRoot, "pc", "sds", "tables", "ingame.sds");
        string sdsCfgPath = Path.Combine(stageRoot, "edit", "sdsconfig.bin");

        foreach (string req in new[] { carSdsPath, univSdsPath, mtlPath, tablesSdsPath, ingameSdsPath, sdsCfgPath })
        {
            if (!File.Exists(req))
                throw new FileNotFoundException($"Verification failed: missing output file {req}");
        }

        // 1. Verify car SDS header sums, ResourceInfoXml, shipped SlotRam/OtherRam budgets, IndexBufferPools & VertexBufferPools
        var carArc = SdsArchive.Open(carSdsPath);
        VerifyArchiveTotalsAndXml(carArc, spec.CarSdsFileName);

        var carFrCheck = carArc.Entries.Single(e => carArc.ResourceTypes[e.TypeId].Name == "FrameResource");
        var carPfCheck = carArc.Entries.Single(e => carArc.ResourceTypes[e.TypeId].Name == "PREFAB");
        if (carArc.OtherRamRequired == 0 ||
            carFrCheck.SlotRamRequired <= (uint)(carFrCheck.Data?.Length ?? 0) ||
            carPfCheck.SlotRamRequired <= (uint)(carPfCheck.Data?.Length ?? 0))
        {
            throw new InvalidDataException(
                $"{spec.CarSdsFileName} is missing shipped SlotRam/OtherRam overhead (FR SR={carFrCheck.SlotRamRequired}/{carFrCheck.Data?.Length}, PF SR={carPfCheck.SlotRamRequired}/{carPfCheck.Data?.Length}, OR={carArc.OtherRamRequired})");
        }
        if (carArc.SlotRamRequired > 292096u)
            throw new InvalidDataException($"{spec.CarSdsFileName} SlotRamRequired ({carArc.SlotRamRequired}) exceeds Mafia II car slot cap (292,096 B)");

        int ibpCount = 0, totalIbs = 0, rejectedIbs = 0;
        uint maxSingleIbp = 0;
        var mergedIbs = new List<IndexBufferPool>();

        foreach (var e in carArc.Entries.Where(x => carArc.ResourceTypes[x.TypeId].Name == "IndexBufferPool"))
        {
            var sim = SimulateMafia2IndexPoolLoader(e.Data!, MaxIndexPoolBytes);
            if (sim.RejectedCount != 0 || sim.DeclaredTotalBytes > MaxIndexPoolBytes || sim.DeclaredBufferCount > MaxBuffersPerPool)
                throw new InvalidDataException($"Car IBP[{ibpCount}] failed Mafia II 1 MiB loader check");
            ibpCount++;
            totalIbs += sim.AcceptedCount;
            rejectedIbs += sim.RejectedCount;
            if (sim.DeclaredTotalBytes > maxSingleIbp) maxSingleIbp = sim.DeclaredTotalBytes;
            mergedIbs.Add(new IndexBufferPool(new MemoryStream(e.Data!, false)));
        }
        if (ibpCount == 0 || totalIbs == 0)
            throw new InvalidDataException("Car SDS has 0 valid IndexBufferPools");

        uint totalVbBytes = 0;
        var mergedVbs = new List<VertexBufferPool>();
        foreach (var e in carArc.Entries.Where(x => carArc.ResourceTypes[x.TypeId].Name == "VertexBufferPool"))
        {
            var vp = new VertexBufferPool(new MemoryStream(e.Data!, false));
            uint sz = (uint)vp.Buffers.Values.Sum(v => (long)v.Data.Length);
            if (sz > MaxVertexPoolBytes || vp.Buffers.Count > MaxBuffersPerPool)
                throw new InvalidDataException($"Car VertexBufferPool exceeds 20 MiB / 128-buffer cap ({sz} B)");
            totalVbBytes += sz;
            mergedVbs.Add(vp);
        }

        // 2. Verify cars_universal.sds pools & RAM cap (<= 220,992 B) as well!
        var univArc = SdsArchive.Open(univSdsPath);
        VerifyArchiveTotalsAndXml(univArc, "cars_universal.sds");
        if (univArc.SlotRamRequired > MaxSafeCarUnivSlotRamBytes)
            throw new InvalidDataException($"cars_universal.sds SlotRamRequired ({univArc.SlotRamRequired}) exceeds car_univers cap ({MaxSafeCarUnivSlotRamBytes})");
        foreach (var e in univArc.Entries.Where(x => univArc.ResourceTypes[x.TypeId].Name == "IndexBufferPool"))
        {
            var sim = SimulateMafia2IndexPoolLoader(e.Data!, MaxIndexPoolBytes);
            if (sim.RejectedCount != 0)
                throw new InvalidDataException("cars_universal.sds IndexBufferPool exceeded 1 MiB cap");
        }

        // 3. Audit all FrameObjectModels in car SDS (40-byte stride, 1x face-split coverage, 0 out-of-bounds, finite normals)
        var frEntry = carArc.Entries.Single(e => carArc.ResourceTypes[e.TypeId].Name == "FrameResource");
        var fr = new FrameResource();
        fr.ReadFromFile(new MemoryStream(frEntry.Data!, false));
        fr.VertexBuffers = new VertexBufferManager([]);
        fr.IndexBuffers = new IndexBufferManager([]);
        foreach (var vp in mergedVbs)
            foreach (var kv in vp.Buffers) fr.VertexBuffers.Buffers.Add(kv.Key, kv.Value);
        foreach (var ip in mergedIbs)
            foreach (var kv in ip.Buffers) fr.IndexBuffers.Buffers.Add(kv.Key, kv.Value);

        var lib = new MaterialLibrary(MaterialVersion.V_57);
        lib.ReadMatFile(mtlPath);

        // Collect all available texture names across car SDS + cars_universal.sds + cars_universal2.sds
        var presentTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in new[] { carArc, univArc })
        {
            var names = a.ResolveEntryNames();
            foreach (string n in names) presentTextures.Add(n);
        }
        string univ2Path = Path.Combine(stageRoot, "pc", "sds", "cars", "cars_universal2.sds");
        if (File.Exists(univ2Path))
        {
            var u2 = SdsArchive.Open(univ2Path);
            foreach (string n in u2.ResolveEntryNames()) presentTextures.Add(n);
        }

        const ulong legacyRootVbHash = 0xD938EF39A9440DF9UL; // Fnv64("Root_VB_0") — forbidden collision hash
        const ulong legacyRootIbHash = 0xC4CC423A2F2E1770UL; // Fnv64("Root_IB_0") — forbidden collision hash
        int modelCount = 0, auditedTris = 0, auditedVerts = 0, missingTex = 0;
        foreach (var m in fr.FrameObjects.Values.OfType<FrameObjectModel>())
        {
            modelCount++;
            if (m.UnkFlags != GeometryAndRigConverter.SkinnedBodyUnkFlags)
                throw new InvalidDataException($"Model {m.Name.String} has invalid UnkFlags=0x{m.UnkFlags:X8} (required 0x80000003 for mafia2.exe 0x0068B33C)");
            if (m.DeformPartIndex != 255)
                throw new InvalidDataException($"Model {m.Name.String} has DeformPartIndex={m.DeformPartIndex} (expected 255)");
            if (m.SplitBlockSizeStored != m.ComputeSplitBlockSize())
                throw new InvalidDataException($"Model {m.Name.String} SplitBlockSizeStored={m.SplitBlockSizeStored} != computed={m.ComputeSplitBlockSize()}");
            int expectedPieces = m.BlendMeshSplits.Sum(s => s.Data.Length);
            if (m.HitBoxes.Length != expectedPieces)
                throw new InvalidDataException($"Model {m.Name.String} HitBoxes={m.HitBoxes.Length} != pieces={expectedPieces}");

            var lod = m.Geometry.LOD.Single();
            if (lod.VertexBufferRef.Hash == legacyRootVbHash || lod.IndexBufferRef.Hash == legacyRootIbHash)
                throw new InvalidDataException($"Model {m.Name.String} uses colliding global Root_VB_0/Root_IB_0 hash");
            var slots = m.Material.Materials.Single();
            uint[] ids = fr.IndexBuffers.GetBuffer(lod.IndexBufferRef.Hash)!.GetData();
            byte[] vbData = fr.VertexBuffers.GetBuffer(lod.VertexBufferRef.Hash)!.Data;

            if (vbData.Length != 40 * lod.NumVerts || (int)lod.VertexDeclaration != 1050581)
                throw new InvalidDataException($"Model {m.Name.String} does not have 40-byte VDecl 1050581");
            if (ids.Length % 3 != 0 || ids.Length > 65535 || ids.Any(ix => ix >= lod.NumVerts))
                throw new InvalidDataException($"Model {m.Name.String} has invalid index buffer");

            int used = 0;
            foreach (var sl in slots)
            {
                if (sl.StartIndex != used || sl.NumFaces <= 0)
                    throw new InvalidDataException($"Non-contiguous material slot on {m.Name.String}");
                used += sl.NumFaces * 3;

                if (!lib.Materials.TryGetValue(sl.MaterialHash, out var matObj))
                    throw new InvalidDataException($"Material 0x{sl.MaterialHash:X16} missing from default.mtl");
                if (matObj is Material_v57 mat57)
                {
                    foreach (var sp in mat57.Samplers)
                    {
                        string tn = sp.TextureName.String ?? "";
                        if (!string.IsNullOrEmpty(tn) && !presentTextures.Contains(tn))
                            missingTex++;
                    }
                }
            }
            if (used != ids.Length)
                throw new InvalidDataException($"Material slots do not cover full IB on {m.Name.String}");

            var coverage = new int[ids.Length / 3];
            foreach (var split in m.BlendMeshSplits)
            {
                foreach (var piece in split.Data)
                {
                    foreach (var burst in piece.Data)
                    {
                        foreach (var block in burst.Data)
                        {
                            int start = block.StartIndex, end = start + block.NumFaces * 3;
                            if (end > ids.Length || start % 3 != 0)
                                throw new InvalidDataException($"Out-of-bounds split burst on {m.Name.String}");
                            for (int k = start; k < end; k += 3)
                            {
                                if (++coverage[k / 3] > 1)
                                    throw new InvalidDataException($"Overlapping split burst on {m.Name.String}");
                            }
                        }
                    }
                }
            }
            if (coverage.Any(c => c != 1))
                throw new InvalidDataException($"Incomplete split face coverage on {m.Name.String}");

            var decVerts = VertexTranslator.DecompressBuffer(
                vbData, lod.NumVerts, lod.VertexDeclaration,
                m.Geometry.DecompressionOffset, m.Geometry.DecompressionFactor);
            foreach (var dv in decVerts)
            {
                if (!float.IsFinite(dv.Position.LengthSquared() + dv.Normal.LengthSquared() + dv.Tangent.LengthSquared()))
                    throw new InvalidDataException($"Non-finite vertex attribute in {m.Name.String}");
            }

            auditedTris += ids.Length / 3;
            auditedVerts += lod.NumVerts;
        }

        if (missingTex != 0)
            throw new InvalidDataException($"Missing {missingTex} texture reference(s) across archives");

        // 4. Verify SdsMeshLoader.LoadHierarchy round-trip reload on the final split SDS
        var reloadHier = SdsMeshLoader.LoadHierarchy(new FileInfo(carSdsPath), null, 0);
        bool reloadOk = reloadHier.Item3 != null && reloadHier.Item1.Count > 0;
        string reloadExt = MafiaEnvironment.ExtractedDir(new FileInfo(carSdsPath));
        if (Directory.Exists(reloadExt))
            SdsWriter.DeleteExtracted(reloadExt);
        if (!reloadOk)
            throw new InvalidDataException("SdsMeshLoader.LoadHierarchy failed to reload final car SDS");

        // 5. Verify vehicles.tbl row & sdsconfig.bin round-trip
        string tabExt = SdsMeshLoader.EnsureExtracted(new FileInfo(tablesSdsPath));
        var vehTbl = GameTable.Load(Path.Combine(tabExt, "tables", "vehicles.tbl"));
        int vRow = vehTbl.FindRow(2, spec.AstraModelName);
        bool tablesOk = vRow >= 0 && (int)vehTbl.Cell(vRow, 0) == spec.AssignedVehicleId;
        SdsWriter.DeleteExtracted(tabExt);
        if (!tablesOk)
            throw new InvalidDataException($"Vehicle '{spec.AstraModelName}' (id={spec.AssignedVehicleId}) missing from vehicles.tbl");

        var cfgParsed = ParseSdsConfig(File.ReadAllBytes(sdsCfgPath));
        bool cfgOk = cfgParsed.TotalRam > 0 && cfgParsed.Pools.Any(p => p.Name == "cars");

        onProgress?.Invoke(PipelineStages.Make(
            13,
            $"اجتازت جميع فحوص السلامة: {ibpCount} مخازن فهارس (0 مرفوض)، {modelCount} شبكة، 0 خامات مفقودة.",
            1.0));

        return new VerificationSummary
        {
            IndexPoolCount = ibpCount,
            TotalIndexBuffers = totalIbs,
            RejectedIndexBuffers = rejectedIbs,
            MaxSingleIndexPoolBytes = maxSingleIbp,
            VertexPoolBytes = totalVbBytes,
            SkinnedBodyModels = modelCount,
            AnimatedPartsInRoot = geoSummary.AnimatedPartsPacked,
            BodyVertices = auditedVerts,
            BodyTriangles = auditedTris,
            WheelRimTriangles = wheelRimTris,
            WheelTireTriangles = wheelTireTris,
            MaterialsCreated = materialsCreated,
            MissingTextures = missingTex,
            CarSlotRam = carArc.SlotRamRequired,
            CarSlotVram = carArc.SlotVramRequired,
            MaxQuantizationErrorMm = MathF.Round(geoSummary.MaxRoundtripErrorMm, 4),
            SdsHierarchyReloadOk = reloadOk,
            TablesRoundtripOk = tablesOk,
            SdsConfigRoundtripOk = cfgOk,
        };
    }

    private static void VerifyArchiveTotalsAndXml(SdsArchive arc, string label)
    {
        uint sRam = 0, sVram = 0, oRam = 0, oVram = 0;
        foreach (var e in arc.Entries)
        {
            sRam += e.SlotRamRequired;
            sVram += e.SlotVramRequired;
            oRam += e.OtherRamRequired;
            oVram += e.OtherVramRequired;
        }
        if (sRam != arc.SlotRamRequired || sVram != arc.SlotVramRequired ||
            oRam != arc.OtherRamRequired || oVram != arc.OtherVramRequired)
        {
            throw new InvalidDataException($"{label} header memory sums do not match entry totals");
        }

        var xdoc = new XmlDocument();
        xdoc.LoadXml(arc.ResourceInfoXml ?? "");
        int xmlCnt = xdoc.DocumentElement?.SelectNodes("ResourceInfo")?.Count ?? 0;
        if (xmlCnt != arc.Entries.Count)
            throw new InvalidDataException($"{label} ResourceInfoXml count ({xmlCnt}) != Entries ({arc.Entries.Count})");
    }
}
