#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Illusion.Bridge.Payload;
using Illusion.Formats.Materials;
using Illusion.Formats.Materials.Versions;

namespace AstraConverter.Engine;

public sealed class BackupFileEntry
{
    public string RelPath { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
}

public sealed class VanillaBackupManifest
{
    public string Schema { get; set; } = "astra-converter-backup-v1";
    public string GameRoot { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public bool ImportedFromPreConverterBackup { get; set; }
    public bool HasLegacyBaseline { get; set; }
    public List<BackupFileEntry> Files { get; set; } = [];
}

public sealed class TransactionWriteItem
{
    public string RelPath { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public string ExpectedSha256 { get; set; } = "";
}

public sealed class DeploymentTransactionPlan
{
    public string GameRoot { get; set; } = "";
    public List<TransactionWriteItem> Writes { get; set; } = [];
    public List<string> Deletes { get; set; } = [];
    public bool InvalidateMainGameVfsCache { get; set; }
    public int SimulateFailureAfterWriteCount { get; set; } = -1;
}

public sealed class DeploymentTransactionResult
{
    public bool Success { get; set; }
    public bool RolledBack { get; set; }
    public int FilesWritten { get; set; }
    public int FilesDeleted { get; set; }
    public string ErrorMessage { get; set; } = "";
}

public static class BackupAndTransactionManager
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    public static string ComputeGameKey(string gameRoot)
    {
        string norm = Path.GetFullPath(gameRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(norm));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }

    public static string GetGameStateDir(string gameRoot)
    {
        string dir = Path.Combine(MafiaGameLocator.GetAppDataRoot(), "games", ComputeGameKey(gameRoot));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string GetVanillaBackupDir(string gameRoot) =>
        Path.Combine(GetGameStateDir(gameRoot), "vanilla-backup");

    public static string GetLegacyBaselineDir(string gameRoot) =>
        Path.Combine(GetGameStateDir(gameRoot), "legacy-baseline");

    public static string GetPackagesDir(string gameRoot) =>
        Path.Combine(GetGameStateDir(gameRoot), "packages");

    public static string GetCarPackageDir(string gameRoot, string carSlug) =>
        Path.Combine(GetPackagesDir(gameRoot), carSlug.ToLowerInvariant());

    private static string GetInstalledRegistryPath(string gameRoot) =>
        Path.Combine(GetGameStateDir(gameRoot), "installed-cars.json");

    public static List<string> DiscoverManagedSharedRelativePaths(string gameRoot)
    {
        var rels = new List<string>
        {
            @"pc\sds\cars\cars_universal.sds",
            @"pc\sds\cars\houston_wasp_pha.sds",
            @"pc\sds\tables\tables.sds",
            @"pc\sds\tables\ingame.sds",
            @"edit\materials\default.mtl",
            @"edit\sdsconfig.bin",
        };

        string pcDir = Path.Combine(gameRoot, "pc");
        if (Directory.Exists(pcDir))
        {
            foreach (string sdsLangDir in Directory.GetDirectories(pcDir, "sds_*").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                string langFolder = Path.GetFileName(sdsLangDir);
                string relText = Path.Combine("pc", langFolder, "text", "text_default.sds");
                if (File.Exists(Path.Combine(gameRoot, relText)))
                    rels.Add(relText);
            }
        }
        return rels;
    }

    public static VanillaBackupManifest EnsureVanillaBackup(
        string gameRoot,
        Action<StageProgress>? onProgress = null)
    {
        if (!MafiaGameLocator.TryNormalizeAndValidateGameRoot(gameRoot, out string validRoot, out string err))
            throw new InvalidOperationException($"مسار Mafia II غير صالح للنسخ الاحتياطي: {err}");

        onProgress?.Invoke(PipelineStages.Make(15, "التحقق من النسخة الاحتياطية لملفات اللعبة الأصلية...", 0.2));

        string backupRoot = GetVanillaBackupDir(validRoot);
        string manifestPath = Path.Combine(backupRoot, "backup-manifest.json");
        string filesDir = Path.Combine(backupRoot, "files");

        if (File.Exists(manifestPath))
        {
            var existing = JsonSerializer.Deserialize<VanillaBackupManifest>(File.ReadAllText(manifestPath), JsonOpts);
            if (existing != null && existing.Files.Count >= 6 && VerifyBackupManifestFiles(filesDir, existing))
            {
                onProgress?.Invoke(PipelineStages.Make(
                    15,
                    $"تم التحقق من سلامة النسخة الاحتياطية الأصلية ({existing.Files.Count} ملفات، SHA-256 مطابق).",
                    1.0));
                return existing;
            }
        }

        // Creating initial backup for this gameRoot
        Directory.CreateDirectory(filesDir);
        var relPaths = DiscoverManagedSharedRelativePaths(validRoot);

        bool hasPreExistingAstraJson = File.Exists(Path.Combine(validRoot, "pc", "astra_cars.json"));
        Dictionary<string, string>? preConverterVanillaSources = null;
        bool hasLegacyBaseline = false;

        if (hasPreExistingAstraJson)
        {
            // Snapshot current live shared files into legacy-baseline so legacy pre-Converter car(s) can also be preserved
            // when a user installs a 2nd car and later uninstalls only the 2nd car!
            string legacyFilesDir = Path.Combine(GetLegacyBaselineDir(validRoot), "files");
            Directory.CreateDirectory(legacyFilesDir);
            foreach (string rel in relPaths)
            {
                string srcLive = Path.Combine(validRoot, rel);
                string dstLegacy = Path.Combine(legacyFilesDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dstLegacy)!);
                File.Copy(srcLive, dstLegacy, overwrite: true);
            }
            string liveJson = Path.Combine(validRoot, "pc", "astra_cars.json");
            string dstJson = Path.Combine(legacyFilesDir, "pc", "astra_cars.json");
            Directory.CreateDirectory(Path.GetDirectoryName(dstJson)!);
            File.Copy(liveJson, dstJson, overwrite: true);
            hasLegacyBaseline = true;

            preConverterVanillaSources = TryDiscoverKnownVanillaBackupFiles(validRoot, relPaths);
        }

        var manifest = new VanillaBackupManifest
        {
            GameRoot = validRoot,
            CreatedAtUtc = DateTime.UtcNow,
            ImportedFromPreConverterBackup = preConverterVanillaSources != null,
            HasLegacyBaseline = hasLegacyBaseline,
        };

        for (int i = 0; i < relPaths.Count; i++)
        {
            string rel = relPaths[i];
            string srcFile = preConverterVanillaSources != null && preConverterVanillaSources.TryGetValue(rel, out string? vSrc)
                ? vSrc
                : Path.Combine(validRoot, rel);

            if (!File.Exists(srcFile))
                throw new FileNotFoundException($"ملف اللعبة المطلوب للنسخ الاحتياطي غير موجود: {srcFile}");

            string dstFile = Path.Combine(filesDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            File.Copy(srcFile, dstFile, overwrite: true);

            string sha = RpfExtractor.ComputeFileSha256(dstFile);
            long len = new FileInfo(dstFile).Length;
            manifest.Files.Add(new BackupFileEntry
            {
                RelPath = rel,
                Sha256 = sha,
                Size = len,
            });
        }

        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, JsonOpts), new UTF8Encoding(false));

        if (!VerifyBackupManifestFiles(filesDir, manifest))
            throw new InvalidDataException("فشل التحقق من بصمات SHA-256 للنسخة الاحتياطية بعد إنشائها.");

        onProgress?.Invoke(PipelineStages.Make(
            15,
            $"تم إنشاء النسخة الاحتياطية الأصلية والتحقق من سلامتها ({manifest.Files.Count} ملفات).",
            1.0));

        return manifest;
    }

    public static bool VerifyBackupManifestFiles(string filesDir, VanillaBackupManifest manifest)
    {
        foreach (var f in manifest.Files)
        {
            if (string.IsNullOrWhiteSpace(f.RelPath) || f.RelPath.Contains(".."))
                return false;
            string p = Path.Combine(filesDir, f.RelPath);
            if (!File.Exists(p))
                return false;
            var fi = new FileInfo(p);
            if (fi.Length != f.Size)
                return false;
            if (!RpfExtractor.ComputeFileSha256(p).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }

    public static bool CanImportPreConverterVanillaBackup(string gameRoot)
    {
        var relPaths = DiscoverManagedSharedRelativePaths(gameRoot);
        return TryDiscoverKnownVanillaBackupFiles(gameRoot, relPaths) != null;
    }

    private static Dictionary<string, string>? TryDiscoverKnownVanillaBackupFiles(
        string gameRoot,
        IReadOnlyList<string> relPaths)
    {
        // Search relative to executable / workspace for earlier ASTRA R3 vanilla backups (sport5 + sport10)
        var rootsToCheck = new List<string>();
        string baseDir = AppContext.BaseDirectory;
        DirectoryInfo? cur = new DirectoryInfo(baseDir);
        for (int d = 0; d < 8 && cur != null; d++, cur = cur.Parent)
        {
            string workCandidate = Path.Combine(cur.FullName, "work");
            if (Directory.Exists(workCandidate))
                rootsToCheck.Add(workCandidate);
        }

        foreach (string workDir in rootsToCheck.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string b5 = Path.Combine(workDir, "main-game-backup-r3-sport5", "files");
            string b10 = Path.Combine(workDir, "main-game-backup-r3-sport10", "files");
            if (!Directory.Exists(b5) || !Directory.Exists(b10))
                continue;

            var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            bool allPresent = true;
            foreach (string rel in relPaths)
            {
                if (rel.Equals(@"pc\sds\cars\houston_wasp_pha.sds", StringComparison.OrdinalIgnoreCase))
                {
                    string sw = Path.Combine(gameRoot, rel);
                    if (File.Exists(sw)) { found[rel] = sw; continue; }
                }

                string c5 = Path.Combine(b5, rel);
                string c10 = Path.Combine(b10, rel);
                if (File.Exists(c5)) found[rel] = c5;
                else if (File.Exists(c10)) found[rel] = c10;
                else { allPresent = false; break; }
            }
            if (allPresent)
                return found;
        }
        return null;
    }

    // ---------- Installed Cars Registry & pc\astra_cars.json Sync ----------

    public static List<InstalledCarRecord> LoadInstalledCars(string gameRoot)
    {
        var records = new List<InstalledCarRecord>();
        string regPath = GetInstalledRegistryPath(gameRoot);
        if (File.Exists(regPath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<List<InstalledCarRecord>>(File.ReadAllText(regPath), JsonOpts);
                if (loaded != null) records.AddRange(loaded);
            }
            catch
            {
                // Fall back to scanning pc\astra_cars.json
            }
        }

        // Reconcile with live <gameRoot>\pc\astra_cars.json and actual SDS files on disk
        string liveJsonPath = Path.Combine(gameRoot, "pc", "astra_cars.json");
        var liveModels = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(liveJsonPath))
        {
            try
            {
                var rootNode = JsonNode.Parse(File.ReadAllText(liveJsonPath))?.AsObject();
                var carsArr = rootNode?["cars"]?.AsArray();
                if (carsArr != null)
                {
                    foreach (var item in carsArr)
                    {
                        if (item is JsonObject obj)
                        {
                            string? model = (string?)obj["model"];
                            if (!string.IsNullOrWhiteSpace(model))
                                liveModels[model] = obj;
                        }
                    }
                }
            }
            catch
            {
                // Ignore malformed live json
            }
        }

        // Filter out records whose SDS file no longer exists on disk
        records.RemoveAll(r =>
        {
            string sdsFile = string.IsNullOrWhiteSpace(r.CarSdsFileName)
                ? r.AstraModelName.ToLowerInvariant() + ".sds"
                : r.CarSdsFileName;
            return !File.Exists(Path.Combine(gameRoot, "pc", "sds", "cars", sdsFile));
        });

        // Import any live car in pc\astra_cars.json not yet tracked in installed-cars.json (e.g. R3-Sport11 Astra_Esc15)
        foreach (var (model, obj) in liveModels)
        {
            string sdsName = model.ToLowerInvariant() + ".sds";
            string sdsFull = Path.Combine(gameRoot, "pc", "sds", "cars", sdsName);
            if (!File.Exists(sdsFull))
                continue;

            var existing = records.FirstOrDefault(r => r.AstraModelName.Equals(model, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                // Keep VehicleId/TextId synced with live json if present
                if (obj["id"] != null) existing.VehicleId = (int)obj["id"]!;
                if (obj["textId"] != null) existing.TextId = (int)obj["textId"]!;
                // Auto-heal stale legacy WheelProtoName (e.g. "wheel_ast15" -> actual "wheel_sport" in SDS) so stock slots never collide
                if (string.IsNullOrWhiteSpace(existing.WheelProtoName) ||
                    !WheelAndPhysicsConverter.SafeStockWheelSlots.Contains(existing.WheelProtoName, StringComparer.OrdinalIgnoreCase))
                {
                    string detected = DetectWheelProtoFromSds(sdsFull, existing.CarSlug);
                    if (WheelAndPhysicsConverter.SafeStockWheelSlots.Contains(detected, StringComparer.OrdinalIgnoreCase))
                        existing.WheelProtoName = detected;
                }
                continue;
            }

            int id = (int?)obj["id"] ?? 0;
            int textId = (int?)obj["textId"] ?? (60001000 + id);
            string title = (string?)obj["title"] ?? model;
            string slug = model.StartsWith("Astra_", StringComparison.OrdinalIgnoreCase)
                ? model[6..].ToLowerInvariant()
                : model.ToLowerInvariant();

            var cockpit = new ComputedCockpitSpec();
            if (obj["cockpit"] is JsonObject ck)
            {
                cockpit.EyeX = (float?)ck["eyeX"] ?? -0.45f;
                cockpit.EyeY = (float?)ck["eyeY"] ?? 0.02f;
                cockpit.EyeZ = (float?)ck["eyeZ"] ?? 1.40f;
                cockpit.Fov = (float?)ck["fov"] ?? 76.0f;
                cockpit.Slope = (float?)ck["slope"] ?? -3.5f;
            }
            if (obj["hood"] is JsonObject hd)
            {
                cockpit.HoodTop = (float?)hd["hoodTop"] ?? 0.34f;
                cockpit.HoodFront = (float?)hd["hoodFront"] ?? -0.35f;
            }

            float[] seat = ReadFloat3(obj["seat_dside_f"]) ?? [-0.45f, 0.0f, 0.16f];
            float[] steer = ReadFloat3(obj["steeringwheel"]) ?? [-0.45f, 0.34f, 0.48f];
            float originZ = (float?)obj["originZ"] ?? 0.60f;
            var fi = new FileInfo(sdsFull);

            records.Add(new InstalledCarRecord
            {
                CarSlug = slug,
                VehicleId = id,
                TextId = textId,
                AstraModelName = model,
                CarSdsFileName = sdsName,
                CarSdsBytes = fi.Length,
                CarSdsSha256 = RpfExtractor.ComputeFileSha256(sdsFull),
                AssetPrefix = slug.Equals("esc15", StringComparison.OrdinalIgnoreCase) ? "ast15" : slug,
                WheelProtoName = DetectWheelProtoFromSds(sdsFull, slug),
                DisplayTitle = title,
                VehicleClass = "Imported ASTRA Vehicle",
                Drivetrain = "AWD/RWD",
                InstalledAtUtc = fi.LastWriteTimeUtc,
                SeatDriver = seat,
                SteeringWheel = steer,
                OriginZ = originZ,
                Cockpit = cockpit,
                IsLegacyImported = !Directory.Exists(GetCarPackageDir(gameRoot, slug)),
            });
        }

        records = records.OrderBy(r => r.VehicleId).ToList();
        SaveInstalledCars(gameRoot, records);
        return records;
    }

    private static string DetectWheelProtoFromSds(string carSdsPath, string slug)
    {
        try
        {
            var arc = Illusion.Formats.Archive.SdsArchive.Open(carSdsPath);
            var edsEntry = arc.Entries.FirstOrDefault(e => arc.ResourceTypes[e.TypeId].Name == "EntityDataStorage");
            if (edsEntry?.Data != null)
            {
                string ascii = Encoding.ASCII.GetString(edsEntry.Data);
                foreach (string slot in WheelAndPhysicsConverter.SafeStockWheelSlots)
                {
                    if (ascii.Contains(slot, StringComparison.Ordinal))
                        return slot;
                }
            }
        }
        catch { }
        return slug.Equals("esc15", StringComparison.OrdinalIgnoreCase) ? "wheel_sport" : "wheel_" + slug;
    }

    private static float[]? ReadFloat3(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count < 3) return null;
        return [(float?)arr[0] ?? 0f, (float?)arr[1] ?? 0f, (float?)arr[2] ?? 0f];
    }

    public static void SaveInstalledCars(string gameRoot, IReadOnlyList<InstalledCarRecord> cars)
    {
        string regPath = GetInstalledRegistryPath(gameRoot);
        File.WriteAllText(regPath, JsonSerializer.Serialize(cars, JsonOpts), new UTF8Encoding(false));
    }

    public static string BuildAstraCarsJson(IEnumerable<InstalledCarRecord> cars)
    {
        var carsArray = new JsonArray();
        foreach (var c in cars.OrderBy(x => x.VehicleId))
        {
            var seatArr = new JsonArray(
                Math.Round(c.SeatDriver.ElementAtOrDefault(0), 6),
                Math.Round(c.SeatDriver.ElementAtOrDefault(1), 6),
                Math.Round(c.SeatDriver.ElementAtOrDefault(2), 6));
            var steerArr = new JsonArray(
                Math.Round(c.SteeringWheel.ElementAtOrDefault(0), 6),
                Math.Round(c.SteeringWheel.ElementAtOrDefault(1), 6),
                Math.Round(c.SteeringWheel.ElementAtOrDefault(2), 6));

            var ckObj = new JsonObject
            {
                ["eyeX"] = Math.Round(c.Cockpit.EyeX, 4),
                ["eyeY"] = Math.Round(c.Cockpit.EyeY, 4),
                ["eyeZ"] = Math.Round(c.Cockpit.EyeZ, 4),
                ["fov"] = Math.Round(c.Cockpit.Fov, 2),
                ["slope"] = Math.Round(c.Cockpit.Slope, 2),
            };
            var hoodObj = new JsonObject
            {
                ["fov"] = Math.Round(c.Cockpit.Fov, 2),
                ["slope"] = -3.5,
                ["hoodTop"] = Math.Round(c.Cockpit.HoodTop, 3),
                ["hoodFront"] = Math.Round(c.Cockpit.HoodFront, 3),
            };

            var carObj = new JsonObject
            {
                ["id"] = c.VehicleId,
                ["model"] = c.AstraModelName,
                ["title"] = c.DisplayTitle,
                ["textId"] = c.TextId,
                ["seat_dside_f"] = seatArr,
                ["steeringwheel"] = steerArr,
                ["originZ"] = Math.Round(c.OriginZ, 6),
                ["cockpit"] = ckObj,
                ["hood"] = hoodObj,
            };
            carsArray.Add(carObj);
        }

        var root = new JsonObject
        {
            ["schema"] = "astra-cars-v2",
            ["cars"] = carsArray,
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    // ---------- Per-Car Registration Package (enables clean O(1) single-car Uninstall in multi-car setups) ----------

    public static string SaveCarRegistrationPackage(
        string gameRoot,
        InstalledCarRecord record,
        IReadOnlyList<Material_v57> createdMaterials,
        MeshObjectPayload rimPayload,
        MeshObjectPayload tirePayload,
        IReadOnlyCollection<string> wheelTextureFiles,
        string ddsSourceDir)
    {
        string pkgDir = GetCarPackageDir(gameRoot, record.CarSlug);
        if (Directory.Exists(pkgDir))
            Directory.Delete(pkgDir, recursive: true);
        Directory.CreateDirectory(pkgDir);

        File.WriteAllText(
            Path.Combine(pkgDir, "record.json"),
            JsonSerializer.Serialize(record, JsonOpts),
            new UTF8Encoding(false));

        var miniLib = new MaterialLibrary(MaterialVersion.V_57);
        var matDict = new Dictionary<ulong, IMaterial>();
        foreach (var m in createdMaterials)
            matDict[m.GetMaterialHash()] = m;
        miniLib.Materials = matDict;
        miniLib.WriteMatFile(Path.Combine(pkgDir, "car-materials.mtl"));

        using (var fs = File.Create(Path.Combine(pkgDir, "wheel-payloads.bin")))
        using (var bw = new BinaryWriter(fs, Encoding.UTF8, leaveOpen: false))
        {
            WriteWheelPayload(bw, rimPayload);
            WriteWheelPayload(bw, tirePayload);
        }

        string wheelDdsDir = Path.Combine(pkgDir, "wheel-dds");
        Directory.CreateDirectory(wheelDdsDir);
        foreach (string wf in wheelTextureFiles)
        {
            string srcDds = Path.Combine(ddsSourceDir, wf);
            if (File.Exists(srcDds))
            {
                File.Copy(srcDds, Path.Combine(wheelDdsDir, wf), overwrite: true);
                if (File.Exists(srcDds + ".top"))
                    File.Copy(srcDds + ".top", Path.Combine(wheelDdsDir, wf + ".top"), overwrite: true);
            }
        }

        return pkgDir;
    }

    public static (List<Material_v57> Materials, MeshObjectPayload Rim, MeshObjectPayload Tire, string WheelDdsDir)
        LoadCarRegistrationPackage(string gameRoot, string carSlug)
    {
        string pkgDir = GetCarPackageDir(gameRoot, carSlug);
        string mtlPath = Path.Combine(pkgDir, "car-materials.mtl");
        string wheelBin = Path.Combine(pkgDir, "wheel-payloads.bin");
        string wheelDdsDir = Path.Combine(pkgDir, "wheel-dds");

        if (!File.Exists(mtlPath) || !File.Exists(wheelBin))
            throw new FileNotFoundException($"حزمة بيانات التسجيل للسيارة '{carSlug}' غير موجودة.", pkgDir);

        var lib = new MaterialLibrary(MaterialVersion.V_57);
        lib.ReadMatFile(mtlPath);
        var mats = lib.Materials.Values.OfType<Material_v57>().ToList();

        using var fs = File.OpenRead(wheelBin);
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);
        var rim = ReadWheelPayload(br);
        var tire = ReadWheelPayload(br);

        return (mats, rim, tire, wheelDdsDir);
    }

    private static void WriteWheelPayload(BinaryWriter bw, MeshObjectPayload p)
    {
        bw.Write(p.Id ?? "");
        bw.Write(p.Name ?? "");
        bw.Write(p.ParentId ?? "");
        WriteMatrix(bw, p.World);
        WriteMatrix(bw, p.Local);

        var pos = p.Positions ?? [];
        bw.Write(pos.Length);
        foreach (var v in pos) { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); }

        var idx = p.LoopVertexIndices ?? [];
        bw.Write(idx.Length);
        foreach (uint u in idx) bw.Write(u);

        var nrm = p.LoopNormals ?? [];
        bw.Write(nrm.Length);
        foreach (var v in nrm) { bw.Write(v.X); bw.Write(v.Y); bw.Write(v.Z); }

        var uvs = p.LoopUvs ?? [];
        bw.Write(uvs.Length);
        foreach (var uv in uvs) { bw.Write(uv.X); bw.Write(uv.Y); }

        var orig = p.LoopOrigIndex ?? [];
        bw.Write(orig.Length);
        foreach (int o in orig) bw.Write(o);

        var fm = p.FaceMaterials ?? [];
        bw.Write(fm.Length);
        foreach (ushort f in fm) bw.Write(f);

        var mats = p.Materials ?? [];
        bw.Write(mats.Count);
        foreach (var m in mats)
        {
            bw.Write(m.Hash ?? "");
            bw.Write(m.Name ?? "");
            bw.Write(m.StartIndex);
            bw.Write(m.NumFaces);
            bw.Write(m.Authored);
        }
    }

    private static MeshObjectPayload ReadWheelPayload(BinaryReader br)
    {
        var p = new MeshObjectPayload
        {
            Id = br.ReadString(),
            Name = br.ReadString(),
            ParentId = br.ReadString(),
            World = ReadMatrix(br),
            Local = ReadMatrix(br),
        };

        int nPos = br.ReadInt32();
        p.Positions = new Vector3[nPos];
        for (int i = 0; i < nPos; i++) p.Positions[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

        int nIdx = br.ReadInt32();
        p.LoopVertexIndices = new uint[nIdx];
        for (int i = 0; i < nIdx; i++) p.LoopVertexIndices[i] = br.ReadUInt32();

        int nNrm = br.ReadInt32();
        p.LoopNormals = new Vector3[nNrm];
        for (int i = 0; i < nNrm; i++) p.LoopNormals[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

        int nUv = br.ReadInt32();
        p.LoopUvs = new Vector2[nUv];
        for (int i = 0; i < nUv; i++) p.LoopUvs[i] = new Vector2(br.ReadSingle(), br.ReadSingle());

        int nOrig = br.ReadInt32();
        p.LoopOrigIndex = new int[nOrig];
        for (int i = 0; i < nOrig; i++) p.LoopOrigIndex[i] = br.ReadInt32();

        int nFm = br.ReadInt32();
        p.FaceMaterials = new ushort[nFm];
        for (int i = 0; i < nFm; i++) p.FaceMaterials[i] = br.ReadUInt16();

        int nMats = br.ReadInt32();
        p.Materials = new List<MeshMaterialInfo>(nMats);
        for (int i = 0; i < nMats; i++)
        {
            p.Materials.Add(new MeshMaterialInfo
            {
                Hash = br.ReadString(),
                Name = br.ReadString(),
                StartIndex = br.ReadInt32(),
                NumFaces = br.ReadInt32(),
                Authored = br.ReadBoolean(),
            });
        }
        return p;
    }

    private static void WriteMatrix(BinaryWriter bw, Matrix4x4 m)
    {
        bw.Write(m.M11); bw.Write(m.M12); bw.Write(m.M13); bw.Write(m.M14);
        bw.Write(m.M21); bw.Write(m.M22); bw.Write(m.M23); bw.Write(m.M24);
        bw.Write(m.M31); bw.Write(m.M32); bw.Write(m.M33); bw.Write(m.M34);
        bw.Write(m.M41); bw.Write(m.M42); bw.Write(m.M43); bw.Write(m.M44);
    }

    private static Matrix4x4 ReadMatrix(BinaryReader br) => new(
        br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
        br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
        br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle(),
        br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());

    // ---------- Atomic Deployment Transaction Engine (UAC-Aware + Automatic Rollback) ----------

    public static bool CanWriteDirectlyToDirectory(string dirPath)
    {
        try
        {
            string probe = Path.Combine(dirPath, $".astra-write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, [0x41]);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static DeploymentTransactionResult ApplyTransaction(
        DeploymentTransactionPlan plan,
        bool allowUacElevation = true)
    {
        MafiaGameLocator.AssertGameNotRunning();
        MafiaGameLocator.AssertPathHasNoReparsePoints(plan.GameRoot);

        // Pre-verify all source files before attempting write or UAC prompt
        foreach (var w in plan.Writes)
        {
            if (string.IsNullOrWhiteSpace(w.RelPath) || w.RelPath.Contains(".."))
                throw new InvalidOperationException($"Invalid transaction target path: {w.RelPath}");
            if (!File.Exists(w.SourcePath))
                throw new FileNotFoundException($"Missing staged transaction file: {w.SourcePath}");
            string actualSha = RpfExtractor.ComputeFileSha256(w.SourcePath);
            if (!actualSha.Equals(w.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Staged checksum mismatch for {w.RelPath}");
        }

        string pcDir = Path.Combine(plan.GameRoot, "pc");
        if (CanWriteDirectlyToDirectory(pcDir))
        {
            var res = ExecuteTransactionCore(plan);
            if (!res.Success)
                throw new InvalidOperationException(res.ErrorMessage);
            return res;
        }

        if (!allowUacElevation)
        {
            throw new UnauthorizedAccessException(
                $"يتطلب تعديل مجلد اللعبة ({plan.GameRoot}) صلاحيات مسؤول Windows (UAC).");
        }

        string txDir = Path.Combine(MafiaGameLocator.GetAppDataRoot(), "tx");
        Directory.CreateDirectory(txDir);
        string txId = Guid.NewGuid().ToString("N");
        string planPath = Path.Combine(txDir, $"plan-{txId}.json");
        string resPath = Path.Combine(txDir, $"result-{txId}.json");

        try
        {
            File.WriteAllText(planPath, JsonSerializer.Serialize(plan, JsonOpts), new UTF8Encoding(false));
            string exePath = Environment.ProcessPath
                ?? throw new InvalidOperationException("Unable to determine ASTRA-Converter executable path for elevation.");

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = $"--elevated-apply \"{planPath}\" --result \"{resPath}\"",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            Process? proc;
            try
            {
                proc = Process.Start(psi);
            }
            catch (System.ComponentModel.Win32Exception w32) when (w32.NativeErrorCode == 1223)
            {
                throw new OperationCanceledException("تم إلغاء نافذة صلاحيات المسؤول (UAC) من قبل المستخدم؛ لم يتم تعديل أي ملف في اللعبة.");
            }

            if (proc == null)
                throw new InvalidOperationException("تعذر بدء عملية التثبيت بصلاحيات المسؤول.");

            proc.WaitForExit();

            DeploymentTransactionResult? txRes = null;
            if (File.Exists(resPath))
            {
                txRes = JsonSerializer.Deserialize<DeploymentTransactionResult>(File.ReadAllText(resPath), JsonOpts);
            }

            if (proc.ExitCode != 0 || txRes == null || !txRes.Success)
            {
                string msg = txRes?.ErrorMessage ?? $"فشل التثبيت بصلاحيات المسؤول (رمز الخروج {proc.ExitCode}).";
                throw new InvalidOperationException(msg);
            }

            // Independently verify all target SHA-256 digests from the caller side
            VerifyPostTransactionState(plan);
            return txRes;
        }
        finally
        {
            try { if (File.Exists(planPath)) File.Delete(planPath); } catch { }
            try { if (File.Exists(resPath)) File.Delete(resPath); } catch { }
        }
    }

    public static int RunElevatedCliWorker(string planPath, string resultPath)
    {
        DeploymentTransactionResult res;
        try
        {
            var plan = JsonSerializer.Deserialize<DeploymentTransactionPlan>(File.ReadAllText(planPath), JsonOpts)
                ?? throw new InvalidDataException("Invalid transaction plan JSON");
            res = ExecuteTransactionCore(plan);
        }
        catch (Exception ex)
        {
            res = new DeploymentTransactionResult
            {
                Success = false,
                RolledBack = false,
                ErrorMessage = ex.Message,
            };
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(resultPath)!);
            File.WriteAllText(resultPath, JsonSerializer.Serialize(res, JsonOpts), new UTF8Encoding(false));
        }
        catch
        {
            // Ignore write failure on result report
        }
        return res.Success ? 0 : 1;
    }

    public static DeploymentTransactionResult ExecuteTransactionCore(DeploymentTransactionPlan plan)
    {
        MafiaGameLocator.AssertGameNotRunning();
        MafiaGameLocator.AssertPathHasNoReparsePoints(plan.GameRoot);

        string rid = Guid.NewGuid().ToString("N")[..12];
        string rollbackDir = Path.Combine(Path.GetTempPath(), $"astra-rb-{rid}");
        Directory.CreateDirectory(rollbackDir);

        var preSnapshots = new Dictionary<string, (bool ExistedBefore, string? SnapshotPath, string? PrevSha)>(StringComparer.OrdinalIgnoreCase);
        var stagedTemps = new List<string>();
        var touchedRelPaths = new List<string>();

        string? vfsCacheLive = null;
        string? vfsCacheSnap = null;
        bool vfsMoved = false;

        try
        {
            // 1. Snapshot every target file (both writes and deletes) before touching a single byte in gameRoot
            foreach (string rel in plan.Writes.Select(w => w.RelPath).Concat(plan.Deletes).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(rel) || rel.Contains(".."))
                    throw new InvalidOperationException($"Unsafe relative path in transaction: {rel}");

                string livePath = Path.Combine(plan.GameRoot, rel);
                if (File.Exists(livePath))
                {
                    MafiaGameLocator.AssertPathHasNoReparsePoints(livePath);
                    string snapPath = Path.Combine(rollbackDir, "files", rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(snapPath)!);
                    File.Copy(livePath, snapPath, overwrite: true);
                    string prevSha = RpfExtractor.ComputeFileSha256(snapPath);
                    preSnapshots[rel] = (true, snapPath, prevSha);
                }
                else
                {
                    preSnapshots[rel] = (false, null, null);
                }
            }

            // 2. Stage all new files onto target volume and verify SHA-256 before swapping
            var stagedPairs = new List<(TransactionWriteItem Item, string LivePath, string StagePath)>(plan.Writes.Count);
            foreach (var w in plan.Writes)
            {
                string livePath = Path.Combine(plan.GameRoot, w.RelPath);
                Directory.CreateDirectory(Path.GetDirectoryName(livePath)!);
                MafiaGameLocator.AssertPathHasNoReparsePoints(Path.GetDirectoryName(livePath)!);

                string stagePath = $"{livePath}.astra-stage-{rid}";
                File.Copy(w.SourcePath, stagePath, overwrite: true);
                stagedTemps.Add(stagePath);

                string stageSha = RpfExtractor.ComputeFileSha256(stagePath);
                if (!stageSha.Equals(w.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Target-volume staged SHA-256 mismatch on {w.RelPath}");

                stagedPairs.Add((w, livePath, stagePath));
            }

            // 3. Optionally invalidate Mafia II Data\vfs.bin VFS index cache (NEVER touches Saves\!)
            if (plan.InvalidateMainGameVfsCache)
            {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localApp))
                {
                    string candidateVfs = Path.Combine(localApp, "2K Games", "Mafia II", "Data", "vfs.bin");
                    if (File.Exists(candidateVfs))
                    {
                        MafiaGameLocator.AssertPathHasNoReparsePoints(candidateVfs);
                        vfsCacheLive = candidateVfs;
                        vfsCacheSnap = Path.Combine(rollbackDir, "vfs.bin");
                        File.Move(vfsCacheLive, vfsCacheSnap, overwrite: true);
                        vfsMoved = true;
                    }
                }
            }

            // 4. Re-check game closed right before atomic swap loop
            MafiaGameLocator.AssertGameNotRunning();

            int writtenCount = 0;
            foreach (var (item, livePath, stagePath) in stagedPairs)
            {
                if (plan.SimulateFailureAfterWriteCount >= 0 && writtenCount >= plan.SimulateFailureAfterWriteCount)
                {
                    throw new IOException($"Simulated deployment fault after {writtenCount} swapped file(s).");
                }

                touchedRelPaths.Add(item.RelPath);
                if (File.Exists(livePath))
                {
                    File.Replace(stagePath, livePath, destinationBackupFileName: null);
                }
                else
                {
                    File.Move(stagePath, livePath);
                }
                writtenCount++;
            }

            int deletedCount = 0;
            foreach (string delRel in plan.Deletes)
            {
                string livePath = Path.Combine(plan.GameRoot, delRel);
                if (File.Exists(livePath))
                {
                    touchedRelPaths.Add(delRel);
                    File.Delete(livePath);
                    deletedCount++;
                }
            }

            // 5. Verify post-transaction SHA-256 digests on every live file
            VerifyPostTransactionState(plan);

            return new DeploymentTransactionResult
            {
                Success = true,
                RolledBack = false,
                FilesWritten = writtenCount,
                FilesDeleted = deletedCount,
            };
        }
        catch (Exception ex)
        {
            bool rollbackOk = true;
            try
            {
                if (!MafiaGameLocator.IsMafia2Running())
                {
                    foreach (string rel in touchedRelPaths.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        if (!preSnapshots.TryGetValue(rel, out var snap)) continue;
                        string livePath = Path.Combine(plan.GameRoot, rel);
                        try
                        {
                            if (snap.ExistedBefore && snap.SnapshotPath != null && File.Exists(snap.SnapshotPath))
                            {
                                string rbStage = $"{livePath}.astra-rb-{rid}";
                                File.Copy(snap.SnapshotPath, rbStage, overwrite: true);
                                if (File.Exists(livePath))
                                    File.Replace(rbStage, livePath, null);
                                else
                                    File.Move(rbStage, livePath);
                            }
                            else if (!snap.ExistedBefore && File.Exists(livePath))
                            {
                                File.Delete(livePath);
                            }
                        }
                        catch
                        {
                            rollbackOk = false;
                        }
                    }

                    if (vfsMoved && vfsCacheLive != null && vfsCacheSnap != null && File.Exists(vfsCacheSnap) && !File.Exists(vfsCacheLive))
                    {
                        try { File.Move(vfsCacheSnap, vfsCacheLive); } catch { }
                    }
                }
            }
            catch
            {
                rollbackOk = false;
            }

            return new DeploymentTransactionResult
            {
                Success = false,
                RolledBack = rollbackOk,
                ErrorMessage = rollbackOk
                    ? $"فشل التثبيت وتمت الاستعادة التلقائية لجميع ملفات اللعبة بنجاح: {ex.Message}"
                    : $"فشل التثبيت وتعذرت استعادة بعض الملفات تلقائيًا: {ex.Message}",
            };
        }
        finally
        {
            foreach (string st in stagedTemps)
            {
                try { if (File.Exists(st)) File.Delete(st); } catch { }
            }
            try { if (Directory.Exists(rollbackDir)) Directory.Delete(rollbackDir, recursive: true); } catch { }
        }
    }

    public static void VerifyPostTransactionState(DeploymentTransactionPlan plan)
    {
        foreach (var w in plan.Writes)
        {
            string livePath = Path.Combine(plan.GameRoot, w.RelPath);
            if (!File.Exists(livePath))
                throw new FileNotFoundException($"Verification failed after deploy: missing {livePath}");
            string sha = RpfExtractor.ComputeFileSha256(livePath);
            if (!sha.Equals(w.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Post-deploy checksum mismatch on {w.RelPath}");
        }
        foreach (string delRel in plan.Deletes)
        {
            string livePath = Path.Combine(plan.GameRoot, delRel);
            if (File.Exists(livePath))
                throw new InvalidDataException($"Post-deploy delete verification failed: {livePath} still exists");
        }
    }
}
