#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using CodeWalker.GameFiles;
using Illusion.Assets;
using Illusion.Assets.Sds;
using Illusion.Domain;
using Illusion.Formats.Archive;
using Illusion.Formats.Frames;
using Illusion.Formats.Frames.ObjectTypes;
using Illusion.Formats.Materials;
using Illusion.Formats.Materials.Versions;

namespace AstraConverter.Engine;

public static class ConversionPipeline
{
    private static readonly object IllusionEnvLock = new();

    private static bool IsMainProgramFilesGame(string gameRoot)
    {
        string full = Path.GetFullPath(gameRoot);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return (!string.IsNullOrEmpty(pf86) && full.StartsWith(pf86, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(pf64) && full.StartsWith(pf64, StringComparison.OrdinalIgnoreCase));
    }

    public static (string Dinput8DllPath, string AstraMenuLuaPath) LocateRuntimePayloadFiles()
    {
        string baseDir = AppContext.BaseDirectory;
        var candidates = new List<(string Dll, string Lua)>
        {
            (Path.Combine(baseDir, "payload", "dinput8.dll"), Path.Combine(baseDir, "payload", "astra_menu.lua")),
            (Path.Combine(baseDir, "dinput8.dll"), Path.Combine(baseDir, "astra_menu.lua")),
        };

        DirectoryInfo? cur = new DirectoryInfo(baseDir);
        for (int i = 0; i < 5 && cur != null; i++, cur = cur.Parent)
        {
            candidates.Add((
                Path.Combine(cur.FullName, "obj", "dinput8.dll"),
                Path.Combine(cur.FullName, "src", "Runtime", "astra_menu.lua")));
        }

        foreach (var (dll, lua) in candidates)
        {
            if (File.Exists(dll) && File.Exists(lua))
                return (dll, lua);
        }

        throw new FileNotFoundException(
            "ملفات التشغيل الداخلية (payload\\dinput8.dll أو payload\\astra_menu.lua) غير موجودة بجانب البرنامج.");
    }

    public static void ReloadMafiaMaterialsCache()
    {
        var matsType = typeof(MafiaMaterials);
        matsType.GetField("_materials", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
        MafiaMaterials.EnsureLoaded();
    }

    public static void ResetAndBindIllusionStage(string stageRoot)
    {
        string fullStage = Path.GetFullPath(stageRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string stagePc = Path.Combine(fullStage, "pc");

        var envType = typeof(MafiaEnvironment);
        envType.GetField("_initialized", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, false);
        envType.GetField("<PcFolder>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
        envType.GetField("<GameRoot>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);
        envType.GetField("<StreamMapPath>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);

        var matsType = typeof(MafiaMaterials);
        matsType.GetField("_materials", BindingFlags.Static | BindingFlags.NonPublic)?.SetValue(null, null);

        if (!MafiaEnvironment.TryInitialize(stagePc, out string? reason))
            throw new InvalidOperationException($"فشل تهيئة بيئة التحويل المرحلية (MafiaEnvironment): {reason}");

        string boundRoot = Path.GetFullPath(MafiaEnvironment.GameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!boundRoot.Equals(fullStage, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"عدم تطابق مجلد التحويل المرحلي: {boundRoot} != {fullStage}");
    }

    private static void AssertSufficientTempDiskSpace(long minFreeBytes = 260L * 1024L * 1024L)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetTempPath());
            if (!string.IsNullOrWhiteSpace(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady && di.AvailableFreeSpace < minFreeBytes)
                {
                    throw new IOException(
                        $"المساحة الحرة على القرص ({di.AvailableFreeSpace / 1048576} MB) غير كافية لإتمام التحويل بأمان (يتطلب 260 MB على الأقل).");
                }
            }
        }
        catch (IOException)
        {
            throw;
        }
        catch
        {
            // Ignore drive query failure on custom UNC paths
        }
    }

    private static FrameResource ExtractFrameResource(ISceneDocument doc)
    {
        return (FrameResource)(doc.GetType()
            .GetProperty("Frame", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(doc)
            ?? throw new InvalidOperationException("Unable to access FrameResource from ISceneDocument"));
    }

    private static (string CarSlug, string AstraModelName, string CarSdsFileName, string AssetPrefix, string WheelProtoName, bool OwnsWheelSlot, InstalledCarRecord? ReplacingCar)
        ChooseVehicleIdentifiers(
            ExtractedModData mod,
            IReadOnlyList<InstalledCarRecord> existingCars,
            string stageMtlPath)
    {
        // Clean alphanumeric slug from GTA V model key (CarCloner.MaxNameLength == 31, "Astra_" + 24 == 30)
        string rawAlpha = Regex.Replace(mod.ModelKey ?? "", "[^A-Za-z0-9]", "");
        if (string.IsNullOrWhiteSpace(rawAlpha))
            rawAlpha = "car" + mod.SourceRpfSha256[..4].ToLowerInvariant();
        if (rawAlpha.Length > 24)
            rawAlpha = rawAlpha[..24];

        string baseSlug = rawAlpha.ToLowerInvariant();
        static string ToAstraModel(string s) => $"Astra_{char.ToUpperInvariant(s[0])}{(s.Length > 1 ? s[1..] : "")}";

        string baseModelName = ToAstraModel(baseSlug);

        // Match in-place replacement strictly when it is the same mod (matching RPF SHA-256, or same modelKey & title)
        InstalledCarRecord? replacing = existingCars.FirstOrDefault(c =>
            (!string.IsNullOrWhiteSpace(c.SourceRpfSha256) &&
             c.SourceRpfSha256.Equals(mod.SourceRpfSha256, StringComparison.OrdinalIgnoreCase) &&
             !c.IsLegacyImported) ||
            (c.AstraModelName.Equals(baseModelName, StringComparison.OrdinalIgnoreCase) &&
             (string.IsNullOrWhiteSpace(c.SourceModelKey) || c.SourceModelKey.Equals(mod.ModelKey, StringComparison.OrdinalIgnoreCase)) &&
             (string.IsNullOrWhiteSpace(c.SourceRpfSha256) ||
              c.SourceRpfSha256.Equals(mod.SourceRpfSha256, StringComparison.OrdinalIgnoreCase) ||
              c.DisplayTitle.Equals(mod.DisplayTitle, StringComparison.OrdinalIgnoreCase))));

        string slug = baseSlug;
        string astraModelName = baseModelName;
        string carSdsFileName = astraModelName.ToLowerInvariant() + ".sds";

        if (replacing != null)
        {
            slug = replacing.CarSlug;
            astraModelName = replacing.AstraModelName;
            carSdsFileName = replacing.CarSdsFileName;
        }
        else
        {
            var takenModels = new HashSet<string>(existingCars.Select(c => c.AstraModelName), StringComparer.OrdinalIgnoreCase);
            if (takenModels.Contains(astraModelName))
            {
                string trimBase = baseSlug.Length > 21 ? baseSlug[..21] : baseSlug;
                for (int n = 2; n < 100; n++)
                {
                    string candSlug = $"{trimBase}_{n}";
                    string candModel = ToAstraModel(candSlug);
                    if (!takenModels.Contains(candModel))
                    {
                        slug = candSlug;
                        astraModelName = candModel;
                        carSdsFileName = candModel.ToLowerInvariant() + ".sds";
                        break;
                    }
                }
            }
        }

        // Load existing material names from stage default.mtl to guarantee 0 collisions across multiple cars
        var usedMaterialNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(stageMtlPath))
        {
            var checkLib = new MaterialLibrary(MaterialVersion.V_57);
            checkLib.ReadMatFile(stageMtlPath);
            foreach (var m in checkLib.Materials.Values)
            {
                string? mn = m.GetMaterialName();
                if (!string.IsNullOrEmpty(mn))
                    usedMaterialNames.Add(mn);
            }
        }

        var usedPrefixes = new HashSet<string>(
            existingCars
                .Where(c => replacing == null || !c.AstraModelName.Equals(replacing.AstraModelName, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.AssetPrefix),
            StringComparer.OrdinalIgnoreCase);

        string baseCore = Regex.Replace(slug, "[^a-z0-9]", "");
        if (baseCore.Length < 4)
            baseCore = (baseCore + mod.SourceRpfSha256.ToLowerInvariant())[..4];

        string chosenPrefix = "";
        for (int attempt = 0; attempt < 100; attempt++)
        {
            string candidate = attempt == 0
                ? "a" + baseCore[..Math.Min(4, baseCore.Length)]
                : $"a{baseCore[..Math.Min(2, baseCore.Length)]}{attempt:D2}";

            bool collidesInMtl = usedMaterialNames.Any(mn => mn.StartsWith(candidate + "m", StringComparison.OrdinalIgnoreCase));
            if (!usedPrefixes.Contains(candidate) && !collidesInMtl)
            {
                chosenPrefix = candidate;
                break;
            }
        }

        if (string.IsNullOrEmpty(chosenPrefix))
            throw new InvalidOperationException("تعذر تخصيص بادئة مواد فريدة للسيارة.");

        // Allocate an unused pre-registered stock Mafia II wheel slot (0 PREFAB/FrameNameTable/SlotRam risk!)
        var usedWheelSlots = new HashSet<string>(
            existingCars
                .Where(c => replacing == null || !c.AstraModelName.Equals(replacing.AstraModelName, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.WheelProtoName ?? ""),
            StringComparer.OrdinalIgnoreCase);

        string wheelProtoName;
        bool ownsWheelSlot = true;
        if (replacing != null &&
            !string.IsNullOrWhiteSpace(replacing.WheelProtoName) &&
            WheelAndPhysicsConverter.SafeStockWheelSlots.Contains(replacing.WheelProtoName, StringComparer.OrdinalIgnoreCase) &&
            !usedWheelSlots.Contains(replacing.WheelProtoName))
        {
            wheelProtoName = replacing.WheelProtoName;
        }
        else
        {
            string? freeSlot = WheelAndPhysicsConverter.SafeStockWheelSlots
                .FirstOrDefault(s => !usedWheelSlots.Contains(s));
            if (freeSlot != null)
            {
                wheelProtoName = freeSlot;
            }
            else
            {
                // All 7 dedicated unused stock slots are occupied -> share an existing custom wheel slot cleanly without touching PREFAB
                wheelProtoName = WheelAndPhysicsConverter.SafeStockWheelSlots[usedWheelSlots.Count % WheelAndPhysicsConverter.SafeStockWheelSlots.Length];
                ownsWheelSlot = false;
            }
        }

        return (slug, astraModelName, carSdsFileName, chosenPrefix, wheelProtoName, ownsWheelSlot, replacing);
    }

    // ---------- Main 20-Stage Automatic Conversion & Installation Pipeline ----------

    public static ConversionJobResult ConvertAndInstall(
        string inputPath,
        string? gameRootOverride = null,
        bool allowUacElevation = true,
        Action<StageProgress>? onProgress = null,
        Action<ExtractedModData>? onModDetected = null)
    {
        // Monotonic progress guard so stage number & overall percentage never regress
        int highestStage = 0;
        double highestPct = 0.0;
        void Report(StageProgress sp)
        {
            int st = Math.Max(highestStage, sp.StageNumber);
            double pct = Math.Max(highestPct, sp.OverallPercent);
            highestStage = st;
            highestPct = pct;
            var def = PipelineStages.Definitions[Math.Clamp(st, 1, PipelineStages.Total) - 1];
            onProgress?.Invoke(sp with
            {
                StageNumber = st,
                StageTitleAr = def.Ar,
                StageTitleEn = def.En,
                OverallPercent = pct,
            });
        }

        AssertSufficientTempDiskSpace();
        var (dinput8DllPath, astraMenuLuaPath) = LocateRuntimePayloadFiles();

        // Pre-validate Mafia II target & ensure mafia2.exe is closed before doing heavy 3D/DDS work
        string gameRoot = MafiaGameLocator.DetectGameRoot(gameRootOverride);
        MafiaGameLocator.AssertGameNotRunning();

        string jobId = Guid.NewGuid().ToString("N")[..10];
        string tempJobDir = Path.Combine(Path.GetTempPath(), $"astra-job-{jobId}");
        string rpfTempDir = Path.Combine(tempJobDir, "rpf");
        string ddsDir = Path.Combine(tempJobDir, "dds");
        string stageRoot = Path.Combine(tempJobDir, "stage");

        Directory.CreateDirectory(rpfTempDir);
        Directory.CreateDirectory(ddsDir);
        Directory.CreateDirectory(stageRoot);

        try
        {
            // Stages 1..4: Identify mod, open RPF, extract YFT/YTD/META, analyze 3D geometry & collect decoded RGBA textures
            Report(PipelineStages.Make(1, "فحص المدخلات والتعرف على حزمة مود GTA V...", 0.05));
            var (resolvedRpfPath, _, originHint) = RpfExtractor.ResolveInputToRpf(inputPath, rpfTempDir);

            var streamedRawTextures = new List<(Texture Tex, byte[] Rgba)>();
            ExtractedModData mod = RpfExtractor.ExtractAndAnalyze(
                resolvedRpfPath,
                originHint,
                sp => Report(sp),
                (tex, rgba) => streamedRawTextures.Add((tex, rgba)));

            onModDetected?.Invoke(mod);

            // Ensure vanilla backup silently now so we have verified vanilla sdsconfig.bin & donor template for staging
            VanillaBackupManifest vanillaManifest = BackupAndTransactionManager.EnsureVanillaBackup(gameRoot, onProgress: null);
            string vanillaFilesDir = Path.Combine(BackupAndTransactionManager.GetVanillaBackupDir(gameRoot), "files");
            List<InstalledCarRecord> existingCars = BackupAndTransactionManager.LoadInstalledCars(gameRoot);

            lock (IllusionEnvLock)
            {
                // Determine collision-free identifiers & whether we are updating an existing car in-place
                string liveMtlCheck = Path.Combine(gameRoot, "edit", "materials", "default.mtl");
                var (carSlug, astraModelName, carSdsFileName, assetPrefix, wheelProtoName, ownsWheelSlot, replacingCar) =
                    ChooseVehicleIdentifiers(mod, existingCars, liveMtlCheck);

                var otherCars = existingCars
                    .Where(c => replacingCar == null || !c.AstraModelName.Equals(replacingCar.AstraModelName, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                // Seed stageRoot cleanly — if live cars_universal.sds was modified by older broken PREFAB append (>31 entries), rebuild from clean baseline!
                bool liveUnivNeedsCleanRebuild = false;
                try
                {
                    string liveUniv = Path.Combine(gameRoot, "pc", "sds", "cars", "cars_universal.sds");
                    if (File.Exists(liveUniv))
                    {
                        var lu = SdsArchive.Open(liveUniv);
                        var pfEntry = lu.Entries.FirstOrDefault(e => lu.ResourceTypes[e.TypeId].Name == "PREFAB");
                        if (pfEntry?.Data != null && pfEntry.Data.Length >= 8 && BitConverter.ToInt32(pfEntry.Data, 4) > 31)
                            liveUnivNeedsCleanRebuild = true;
                    }
                }
                catch { }

                if (replacingCar == null && !liveUnivNeedsCleanRebuild)
                {
                    SeedStageFromLiveGame(stageRoot, gameRoot, vanillaFilesDir);
                }
                else
                {
                    RebuildSharedBaselineInStage(stageRoot, gameRoot, vanillaManifest, otherCars);
                    // Ensure donor template is present in stageRoot
                    string donorDst = Path.Combine(stageRoot, "pc", "sds", "cars", MafiaGameLocator.DonorCarStem + ".sds");
                    File.Copy(Path.Combine(vanillaFilesDir, "pc", "sds", "cars", MafiaGameLocator.DonorCarStem + ".sds"), donorDst, overwrite: true);
                }

                // Re-verify prefix & wheel slot against seeded stage default.mtl when replacingCar != null
                if (replacingCar != null)
                {
                    (carSlug, astraModelName, carSdsFileName, assetPrefix, wheelProtoName, ownsWheelSlot, _) =
                        ChooseVehicleIdentifiers(mod, otherCars, Path.Combine(stageRoot, "edit", "materials", "default.mtl"));
                }

                ResetAndBindIllusionStage(stageRoot);

                // Clone donor car in stageRoot to allocate (or preserve on in-place update) independent VehicleId & TextId
                var (vehicleId, textId) = SdsBuilderAndVerifier.CloneDonorInStage(
                    stageRoot,
                    MafiaGameLocator.DonorCarStem,
                    astraModelName,
                    mod.DisplayTitle,
                    desiredVehicleId: replacingCar is { VehicleId: > 0 } ? replacingCar.VehicleId : null,
                    desiredTextId: replacingCar is { TextId: > 0 } ? replacingCar.TextId : null);

                var targetCarFile = new FileInfo(Path.Combine(stageRoot, "pc", "sds", "cars", carSdsFileName));
                var carHier = SdsMeshLoader.LoadHierarchy(targetCarFile, null, 0);
                string extractedCarDir = MafiaEnvironment.ExtractedDir(targetCarFile);
                ISceneDocument carDoc = carHier.Item3;
                FrameResource carFr = ExtractFrameResource(carDoc);
                FrameObjectModel rootModel = carFr.FrameObjects.Values.OfType<FrameObjectModel>()
                    .FirstOrDefault(m => m.Name.String == "Root")
                    ?? throw new InvalidDataException("Donor Root FrameObjectModel missing after clone");

                string donorEdsPath = SdsManifest.Load(extractedCarDir).GetFiles("EntityDataStorage").FirstOrDefault()
                    ?? throw new InvalidDataException("Donor EntityDataStorage missing in extracted car SDS");
                string vanillaUnivPath = Path.Combine(vanillaFilesDir, "pc", "sds", "cars", "cars_universal.sds");

                // Pre-compute full vehicle spatial, suspension, cockpit & physics spec (100% general, zero hardcoded car values)
                ComputedVehicleSpec spec = WheelAndPhysicsConverter.ComputeSpec(
                    mod,
                    carSlug,
                    astraModelName,
                    carSdsFileName,
                    assetPrefix,
                    wheelProtoName,
                    vehicleId,
                    textId,
                    rootModel,
                    donorEdsPath,
                    vanillaUnivPath,
                    onProgress: null);

                // Stage 5: Convert Exterior & Interior 3D Body
                Report(PipelineStages.Make(5, "تحضير الخامات وبناء شبكات الهيكل الخارجي والداخلي...", 0.1));

                var (onTex, finalizeBundle) = TextureAndMaterialConverter.CreateStreamingEncoder(
                    ddsDir, assetPrefix, mod.DefaultPaintRgb, onProgress: null);
                foreach (var (tx, rgba) in streamedRawTextures)
                    onTex(tx, rgba);
                streamedRawTextures.Clear();

                TextureBundleManifest texBundle = finalizeBundle(mod);

                string stageMtlPath = Path.Combine(stageRoot, "edit", "materials", "default.mtl");
                var matLib = new MaterialLibrary(MaterialVersion.V_57);
                matLib.ReadMatFile(stageMtlPath);
                MaterialBuildOutput matOut = TextureAndMaterialConverter.BuildVehicleMaterials(
                    matLib, mod, texBundle, assetPrefix, onProgress: null);

                GeometryBuildSummary geoSummary = GeometryAndRigConverter.BuildBodyAndMovingParts(
                    carDoc, carFr, mod, spec, matOut.BodyMaterials, sp => Report(sp));

                // Stage 6: Commit converted DDS textures, glass, reflections & dynamic paint bindings
                Report(PipelineStages.Make(6, $"كتابة {texBundle.EncodedDdsCount} خامة DDS وتسجيل المواد والزجاج والطلاء الديناميكي...", 0.35));
                var updatedMats = new Dictionary<ulong, IMaterial>(matLib.Materials);
                foreach (var cm in matOut.CreatedMaterials)
                    updatedMats[cm.GetMaterialHash()] = cm;
                matLib.Materials = updatedMats;
                matLib.WriteMatFile(stageMtlPath);
                ReloadMafiaMaterialsCache();

                string stageUnivPath = Path.Combine(stageRoot, "pc", "sds", "cars", "cars_universal.sds");
                SdsBuilderAndVerifier.WriteBodyTexturesToCarSds(
                    extractedCarDir, stageUnivPath, matOut.NeededBodyTextures, ddsDir);
                TextureAndMaterialConverter.AdoptDynamicPaintInPrefab(extractedCarDir, matOut.DynamicPaintHashes);
                Report(PipelineStages.Make(
                    6,
                    $"اكتمل تحويل {texBundle.EncodedDdsCount} خامة و{matOut.CreatedMaterials.Count} مادة أصلية (طلاء، زجاج، كروم، مقصورة).",
                    1.0));

                // Stage 7: Convert Tires, Rims & Align Axles
                Report(PipelineStages.Make(7, "تحويل الإطارات والجنوط وضبط محاور التعليق الأمامية والخلفية...", 0.25));
                var (rimPayload, tirePayload, rimTris, tireTris) = WheelAndPhysicsConverter.BuildWheelPayloads(
                    mod, matOut.WheelMaterials, spec.WheelRadius);
                WheelAndPhysicsConverter.ApplyAxlesPrefabAndPhysics(rootModel, carFr, extractedCarDir, spec);
                Report(PipelineStages.Make(
                    7,
                    $"تمت معايرة العجلات ({rimTris:N0} جنط + {tireTris:N0} إطار، قطر {spec.EffectiveWheelRadius * 2f:F2}m) بزاوية ميل 0.00°.",
                    1.0));

                // Stages 8 & 9: Doors, Hinges, Moving Parts, Seats, Driver & Steering Wheel
                GeometryAndRigConverter.AlignDoorsSeatsAndSteering(
                    mod, spec, rootModel, carFr, extractedCarDir, sp => Report(sp));

                // Stage 10: Calibrate First-Person Cockpit View
                Report(PipelineStages.Make(
                    10,
                    $"معايرة منظور المقصورة الداخلي للسائق: عين السائق ({spec.Cockpit.EyeX:F3}, {spec.Cockpit.EyeY:F3}, {spec.Cockpit.EyeZ:F3})، FOV={spec.Cockpit.Fov:F0}°.",
                    1.0));

                // Stage 11: Translate handling.meta Physics into Mafia II 6-Table EntityDataStorage
                Report(PipelineStages.Make(11, "كتابة جداول فيزياء القيادة والمحرك وعلبة التروس في EntityDataStorage...", 0.3));
                WheelAndPhysicsConverter.WritePrefabAxlesAndEdsPhysics(extractedCarDir, spec);
                Report(PipelineStages.Make(
                    11,
                    $"تم تحويل الفيزياء: {spec.Physics.MassKg:F0} kg، {spec.Physics.PowerKw:F0} kW، {spec.Physics.DrivetrainLabel}، {spec.Physics.ForwardGears} سرعات.",
                    1.0));

                // Stage 12: Pack Native Mafia II SDS Archives, Split Buffer Pools <= 1 MiB / 20 MiB & Patch sdsconfig.bin
                Report(PipelineStages.Make(12, $"حزم أرشيف {spec.CarSdsFileName} وتسجيل العجلات في cars_universal.sds...", 0.25));
                carDoc.SaveWorkingCopy();
                SdsWriter.PackSds(targetCarFile, createBackup: false, DateTime.Now);
                SdsWriter.DeleteExtracted(extractedCarDir);

                var stageUnivFile = new FileInfo(stageUnivPath);
                if (ownsWheelSlot)
                {
                    WheelAndPhysicsConverter.RegisterWheelInCarsUniversal(
                        stageUnivFile,
                        spec.WheelProtoName,
                        rimPayload,
                        tirePayload,
                        matOut.NeededWheelTextures,
                        ddsDir);
                }

                int carIbpPools = SdsBuilderAndVerifier.EnsureBufferPoolsWithinEngineCaps(targetCarFile.FullName);
                string donorCarRefPath = Path.Combine(vanillaFilesDir, "pc", "sds", "cars", MafiaGameLocator.DonorCarStem + ".sds");
                SdsBuilderAndVerifier.EnsureShippedCarMemoryRequirements(targetCarFile.FullName, donorCarRefPath);
                SdsBuilderAndVerifier.EnsureBufferPoolsWithinEngineCaps(stageUnivFile.FullName);

                uint newCarVram = SdsArchive.Open(targetCarFile.FullName).SlotVramRequired;
                uint univVram = SdsArchive.Open(stageUnivFile.FullName).SlotVramRequired;
                long maxSingleCarVram = newCarVram;
                foreach (var oc in otherCars)
                {
                    string ocSds = Path.Combine(gameRoot, "pc", "sds", "cars", oc.CarSdsFileName);
                    if (File.Exists(ocSds))
                    {
                        uint v = SdsArchive.Open(ocSds).SlotVramRequired;
                        if (v > maxSingleCarVram) maxSingleCarVram = v;
                    }
                }

                byte[] vanillaCfgBytes = File.ReadAllBytes(Path.Combine(vanillaFilesDir, "edit", "sdsconfig.bin"));
                byte[] patchedCfgBytes = SdsBuilderAndVerifier.BuildPatchedSdsConfig(vanillaCfgBytes, univVram, maxSingleCarVram);
                string stageCfgPath = Path.Combine(stageRoot, "edit", "sdsconfig.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(stageCfgPath)!);
                File.WriteAllBytes(stageCfgPath, patchedCfgBytes);

                Report(PipelineStages.Make(
                    12,
                    $"اكتمل إنشاء ملفات SDS الأصلية ({carIbpPools} مخازن فهارس <= 1 MiB، VRAM={newCarVram / 1048576.0:F1} MiB).",
                    1.0));

                // Stage 13: Verify Output Archive & Table Integrity
                VerificationSummary verification = SdsBuilderAndVerifier.VerifyStageOutputs(
                    stageRoot,
                    spec,
                    geoSummary,
                    rimTris,
                    tireTris,
                    matOut.CreatedMaterials.Count,
                    sp => Report(sp));

                // Stage 14: Confirm Auto-Detected Mafia II Installation & Closed Process
                MafiaGameLocator.AssertGameNotRunning();
                Report(PipelineStages.Make(14, $"مسار تثبيت Mafia II المؤكد: {gameRoot}", 1.0));

                // Stage 15: Verify / Ensure Game Backup Checksums
                BackupAndTransactionManager.EnsureVanillaBackup(gameRoot, sp => Report(sp));

                // Prepare InstalledCarRecord
                Vector3 seatDrv = mod.Anchors.TryGetValue("seat_dside_f", out var sd) ? sd : new Vector3(-0.42f, 0.05f, 0.16f);
                Vector3 steer = mod.Anchors.TryGetValue("steeringwheel", out var sw) ? sw : new Vector3(seatDrv.X, seatDrv.Y + 0.35f, seatDrv.Z + 0.32f);
                string finalCarSha = RpfExtractor.ComputeFileSha256(targetCarFile.FullName);
                long finalCarBytes = new FileInfo(targetCarFile.FullName).Length;

                var newCarRecord = new InstalledCarRecord
                {
                    CarSlug = spec.CarSlug,
                    VehicleId = spec.AssignedVehicleId,
                    TextId = spec.AssignedTextId,
                    AstraModelName = spec.AstraModelName,
                    CarSdsFileName = spec.CarSdsFileName,
                    CarSdsSha256 = finalCarSha,
                    CarSdsBytes = finalCarBytes,
                    AssetPrefix = spec.AssetPrefix,
                    WheelProtoName = spec.WheelProtoName,
                    DisplayTitle = spec.DisplayTitle,
                    VehicleClass = mod.VehicleClass,
                    Drivetrain = spec.Physics.DrivetrainLabel,
                    MassKg = spec.Physics.MassKg,
                    PowerKw = spec.Physics.PowerKw,
                    BodyTriangles = verification.BodyTriangles,
                    WheelTriangles = (rimTris + tireTris) * 4,
                    TextureCount = texBundle.EncodedDdsCount,
                    SourceModelKey = mod.ModelKey,
                    SourceRpfPath = mod.SourceRpfPath,
                    SourceRpfSha256 = mod.SourceRpfSha256,
                    InstalledAtUtc = DateTime.UtcNow,
                    SeatDriver = [seatDrv.X, seatDrv.Y, seatDrv.Z],
                    SteeringWheel = [steer.X, steer.Y, steer.Z],
                    OriginZ = spec.OriginZ,
                    Cockpit = spec.Cockpit,
                    MaterialNames = matOut.CreatedMaterials.Select(m => m.GetMaterialName() ?? "").Where(s => s.Length > 0).ToList(),
                    WheelTextureFiles = matOut.NeededWheelTextures.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList(),
                    IsLegacyImported = false,
                };

                var finalInstalledList = otherCars.Append(newCarRecord).OrderBy(c => c.VehicleId).ToList();

                // Stage 16: Prepare Vehicle Archive Deployment Plan
                Report(PipelineStages.Make(16, $"تجهيز تثبيت أرشيف السيارة {spec.CarSdsFileName} وخاماتها...", 0.5));
                var txPlan = new DeploymentTransactionPlan
                {
                    GameRoot = gameRoot,
                    InvalidateMainGameVfsCache = IsMainProgramFilesGame(gameRoot),
                };

                void AddStagedWrite(string relPath, string srcPath)
                {
                    txPlan.Writes.Add(new TransactionWriteItem
                    {
                        RelPath = relPath,
                        SourcePath = srcPath,
                        ExpectedSha256 = RpfExtractor.ComputeFileSha256(srcPath),
                    });
                }

                AddStagedWrite(Path.Combine("pc", "sds", "cars", spec.CarSdsFileName), targetCarFile.FullName);
                AddStagedWrite(@"pc\sds\cars\cars_universal.sds", stageUnivFile.FullName);
                AddStagedWrite(@"edit\materials\default.mtl", stageMtlPath);
                AddStagedWrite(@"edit\sdsconfig.bin", stageCfgPath);
                Report(PipelineStages.Make(16, "اكتمل تجهيز ملفات السيارة للنقل الذري الآمن.", 1.0));

                // Stage 17: Independent Vehicle ID Table Registration
                AddStagedWrite(@"pc\sds\tables\tables.sds", Path.Combine(stageRoot, "pc", "sds", "tables", "tables.sds"));
                AddStagedWrite(@"pc\sds\tables\ingame.sds", Path.Combine(stageRoot, "pc", "sds", "tables", "ingame.sds"));
                foreach (string sdsLangDir in Directory.GetDirectories(Path.Combine(stageRoot, "pc"), "sds_*"))
                {
                    string langName = Path.GetFileName(sdsLangDir);
                    string stageTextSds = Path.Combine(sdsLangDir, "text", "text_default.sds");
                    if (File.Exists(stageTextSds))
                        AddStagedWrite(Path.Combine("pc", langName, "text", "text_default.sds"), stageTextSds);
                }
                Report(PipelineStages.Make(
                    17,
                    $"تم تسجيل السيارة بمعرف مستقل ID={spec.AssignedVehicleId} والنص TextID={spec.AssignedTextId} دون المساس بالسيارات الأصلية.",
                    1.0));

                // Stage 18: Configure Automatic Session Garage Registration
                string stageCarsJsonPath = Path.Combine(stageRoot, "pc", "astra_cars.json");
                File.WriteAllText(
                    stageCarsJsonPath,
                    BackupAndTransactionManager.BuildAstraCarsJson(finalInstalledList),
                    new UTF8Encoding(false));
                AddStagedWrite(@"pc\astra_cars.json", stageCarsJsonPath);
                AddStagedWrite(@"pc\astra_menu.lua", astraMenuLuaPath);
                Report(PipelineStages.Make(
                    18,
                    $"تم إعداد الإضافة التلقائية إلى الكراج ({finalInstalledList.Count} سيارة مسجلة في astra_cars.json).",
                    1.0));

                // Stage 19: Configure Stability-Gated F5 Menu Hook & Execute Atomic Deployment
                AddStagedWrite(@"pc\dinput8.dll", dinput8DllPath);
                Report(PipelineStages.Make(19, "تثبيت الملفات ذريًا داخل اللعبة وتفعيل قائمة F5 المحمية بفحص الاستقرار...", 0.5));

                BackupAndTransactionManager.ApplyTransaction(txPlan, allowUacElevation);

                // Persist per-car package & updated installed registry only AFTER live game transaction succeeds!
                string savedPkgDir = BackupAndTransactionManager.SaveCarRegistrationPackage(
                    gameRoot,
                    newCarRecord,
                    matOut.CreatedMaterials,
                    rimPayload,
                    tirePayload,
                    matOut.NeededWheelTextures,
                    ddsDir);
                BackupAndTransactionManager.SaveInstalledCars(gameRoot, finalInstalledList);

                Report(PipelineStages.Make(19, "تم التحقق من استقرار الأرشيف وتفعيل قائمة السيارات F5 بنجاح.", 1.0));

                // Stage 20: Conversion & Installation Complete!
                Report(PipelineStages.Make(
                    20,
                    $"تم تحويل وتثبيت {spec.DisplayTitle} بنجاح في Mafia II (ID #{spec.AssignedVehicleId})!",
                    1.0));

                return new ConversionJobResult
                {
                    Car = newCarRecord,
                    Verification = verification,
                    GameRoot = gameRoot,
                    PackageDir = savedPkgDir,
                    StageDeployDir = "",
                };
            }
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempJobDir))
                    Directory.Delete(tempJobDir, recursive: true);
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }
    }

    // ---------- Uninstall Single Car (Preserving All Other Custom & Vanilla Cars!) ----------

    public static List<InstalledCarRecord> UninstallCar(
        string gameRoot,
        string carSlugOrModel,
        bool allowUacElevation = true)
    {
        if (!MafiaGameLocator.TryNormalizeAndValidateGameRoot(gameRoot, out string validRoot, out string err))
            throw new InvalidOperationException($"مسار اللعبة غير صالح: {err}");

        MafiaGameLocator.AssertGameNotRunning();
        VanillaBackupManifest vanillaManifest = BackupAndTransactionManager.EnsureVanillaBackup(validRoot);
        List<InstalledCarRecord> installed = BackupAndTransactionManager.LoadInstalledCars(validRoot);

        InstalledCarRecord? target = installed.FirstOrDefault(c =>
            c.CarSlug.Equals(carSlugOrModel, StringComparison.OrdinalIgnoreCase) ||
            c.AstraModelName.Equals(carSlugOrModel, StringComparison.OrdinalIgnoreCase));

        if (target == null)
            throw new InvalidOperationException($"السيارة المحددة ({carSlugOrModel}) غير مثبتة حاليًا.");

        var remaining = installed
            .Where(c => !c.AstraModelName.Equals(target.AstraModelName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (remaining.Count == 0)
        {
            // Last custom car removed -> restore 100% vanilla shared files and remove runtime hook cleanly
            RestoreVanillaBackup(validRoot, allowUacElevation);
            return [];
        }

        string tempStage = Path.Combine(Path.GetTempPath(), $"astra-uninst-{Guid.NewGuid():N}"[..23]);
        Directory.CreateDirectory(tempStage);
        try
        {
            lock (IllusionEnvLock)
            {
                RebuildSharedBaselineInStage(tempStage, validRoot, vanillaManifest, remaining);

                string stageJson = Path.Combine(tempStage, "pc", "astra_cars.json");
                File.WriteAllText(
                    stageJson,
                    BackupAndTransactionManager.BuildAstraCarsJson(remaining),
                    new UTF8Encoding(false));

                var plan = new DeploymentTransactionPlan
                {
                    GameRoot = validRoot,
                    InvalidateMainGameVfsCache = IsMainProgramFilesGame(validRoot),
                };

                void AddWrite(string rel)
                {
                    string src = Path.Combine(tempStage, rel);
                    plan.Writes.Add(new TransactionWriteItem
                    {
                        RelPath = rel,
                        SourcePath = src,
                        ExpectedSha256 = RpfExtractor.ComputeFileSha256(src),
                    });
                }

                AddWrite(@"pc\sds\cars\cars_universal.sds");
                AddWrite(@"edit\materials\default.mtl");
                AddWrite(@"edit\sdsconfig.bin");
                AddWrite(@"pc\sds\tables\tables.sds");
                AddWrite(@"pc\sds\tables\ingame.sds");
                foreach (string sdsLangDir in Directory.GetDirectories(Path.Combine(tempStage, "pc"), "sds_*"))
                {
                    string langName = Path.GetFileName(sdsLangDir);
                    string relText = Path.Combine("pc", langName, "text", "text_default.sds");
                    if (File.Exists(Path.Combine(tempStage, relText)))
                        AddWrite(relText);
                }
                AddWrite(@"pc\astra_cars.json");

                plan.Deletes.Add(Path.Combine("pc", "sds", "cars", target.CarSdsFileName));

                BackupAndTransactionManager.ApplyTransaction(plan, allowUacElevation);

                string pkgDir = BackupAndTransactionManager.GetCarPackageDir(validRoot, target.CarSlug);
                if (Directory.Exists(pkgDir))
                    Directory.Delete(pkgDir, recursive: true);

                BackupAndTransactionManager.SaveInstalledCars(validRoot, remaining);
                return remaining;
            }
        }
        finally
        {
            try { if (Directory.Exists(tempStage)) Directory.Delete(tempStage, recursive: true); } catch { }
        }
    }

    // ---------- Restore 100% Vanilla Backup ----------

    public static void RestoreVanillaBackup(string gameRoot, bool allowUacElevation = true)
    {
        if (!MafiaGameLocator.TryNormalizeAndValidateGameRoot(gameRoot, out string validRoot, out string err))
            throw new InvalidOperationException($"مسار اللعبة غير صالح: {err}");

        MafiaGameLocator.AssertGameNotRunning();

        string backupRoot = BackupAndTransactionManager.GetVanillaBackupDir(validRoot);
        string manifestPath = Path.Combine(backupRoot, "backup-manifest.json");
        string filesDir = Path.Combine(backupRoot, "files");

        if (!File.Exists(manifestPath))
        {
            bool hasCustomFiles = File.Exists(Path.Combine(validRoot, "pc", "astra_cars.json")) ||
                                  (Directory.Exists(Path.Combine(validRoot, "pc", "sds", "cars")) &&
                                   Directory.GetFiles(Path.Combine(validRoot, "pc", "sds", "cars"), "astra_*.sds").Length > 0);
            if (hasCustomFiles && !BackupAndTransactionManager.CanImportPreConverterVanillaBackup(validRoot))
            {
                throw new InvalidOperationException(
                    "لا توجد نسخة احتياطية أصلية مسجلة قبل تعديل ملفات هذا التثبيت من Mafia II.");
            }
        }

        VanillaBackupManifest manifest = BackupAndTransactionManager.EnsureVanillaBackup(validRoot);

        var installed = BackupAndTransactionManager.LoadInstalledCars(validRoot);
        var plan = new DeploymentTransactionPlan
        {
            GameRoot = validRoot,
            InvalidateMainGameVfsCache = IsMainProgramFilesGame(validRoot),
        };

        foreach (var entry in manifest.Files)
        {
            string src = Path.Combine(filesDir, entry.RelPath);
            string live = Path.Combine(validRoot, entry.RelPath);
            // Skip copying untouched smith_wagon_pha.sds if live already matches SHA-256
            if (File.Exists(live) && RpfExtractor.ComputeFileSha256(live).Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                continue;

            plan.Writes.Add(new TransactionWriteItem
            {
                RelPath = entry.RelPath,
                SourcePath = src,
                ExpectedSha256 = entry.Sha256,
            });
        }

        var toDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"pc\dinput8.dll",
            @"pc\astra_menu.lua",
            @"pc\astra_cars.json",
        };
        foreach (var car in installed)
        {
            if (!string.IsNullOrWhiteSpace(car.CarSdsFileName))
                toDelete.Add(Path.Combine("pc", "sds", "cars", car.CarSdsFileName));
        }
        string carsDir = Path.Combine(validRoot, "pc", "sds", "cars");
        if (Directory.Exists(carsDir))
        {
            foreach (string sds in Directory.GetFiles(carsDir, "astra_*.sds"))
                toDelete.Add(Path.Combine("pc", "sds", "cars", Path.GetFileName(sds)));
        }

        plan.Deletes.AddRange(toDelete);

        BackupAndTransactionManager.ApplyTransaction(plan, allowUacElevation);

        // Clear installed registry & cached converter car packages
        BackupAndTransactionManager.SaveInstalledCars(validRoot, []);
        string pkgsDir = BackupAndTransactionManager.GetPackagesDir(validRoot);
        if (Directory.Exists(pkgsDir))
        {
            try { Directory.Delete(pkgsDir, recursive: true); } catch { }
        }
    }

    // ---------- Staging & Clean Multi-Car Shared File Reconstruction Helpers ----------

    private static void SeedStageFromLiveGame(string stageRoot, string gameRoot, string vanillaFilesDir)
    {
        foreach (string rel in BackupAndTransactionManager.DiscoverManagedSharedRelativePaths(gameRoot))
        {
            string src = rel.Equals(@"pc\sds\cars\houston_wasp_pha.sds", StringComparison.OrdinalIgnoreCase)
                ? Path.Combine(vanillaFilesDir, rel)
                : Path.Combine(gameRoot, rel);
            string dst = Path.Combine(stageRoot, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
        }
    }

    private static void RebuildSharedBaselineInStage(
        string stageRoot,
        string gameRoot,
        VanillaBackupManifest vanillaManifest,
        List<InstalledCarRecord> remainingCars)
    {
        string vanillaFilesDir = Path.Combine(BackupAndTransactionManager.GetVanillaBackupDir(gameRoot), "files");
        string legacyFilesDir = Path.Combine(BackupAndTransactionManager.GetLegacyBaselineDir(gameRoot), "files");

        bool hasLegacyRemaining = remainingCars.Any(c => c.IsLegacyImported);
        string seedDir = (hasLegacyRemaining && vanillaManifest.HasLegacyBaseline && Directory.Exists(legacyFilesDir))
            ? legacyFilesDir
            : vanillaFilesDir;

        foreach (var entry in vanillaManifest.Files)
        {
            string src = Path.Combine(seedDir, entry.RelPath);
            if (!File.Exists(src))
                src = Path.Combine(vanillaFilesDir, entry.RelPath);
            string dst = Path.Combine(stageRoot, entry.RelPath);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            File.Copy(src, dst, overwrite: true);
        }

        // Always ensure unmodified donor template is in stageRoot for CarCloner
        string donorRel = @"pc\sds\cars\houston_wasp_pha.sds";
        File.Copy(Path.Combine(vanillaFilesDir, donorRel), Path.Combine(stageRoot, donorRel), overwrite: true);

        ResetAndBindIllusionStage(stageRoot);

        string stageMtlPath = Path.Combine(stageRoot, "edit", "materials", "default.mtl");
        var matLib = new MaterialLibrary(MaterialVersion.V_57);
        matLib.ReadMatFile(stageMtlPath);
        var mergedMats = new Dictionary<ulong, IMaterial>(matLib.Materials);

        var stageUnivFile = new FileInfo(Path.Combine(stageRoot, "pc", "sds", "cars", "cars_universal.sds"));

        // Replay each non-legacy remaining car's registration package onto the clean baseline, preserving its exact VehicleId & TextId
        foreach (var rc in remainingCars.Where(c => !c.IsLegacyImported).OrderBy(c => c.VehicleId))
        {
            var (newVehId, newTxtId) = SdsBuilderAndVerifier.CloneDonorInStage(
                stageRoot,
                MafiaGameLocator.DonorCarStem,
                rc.AstraModelName,
                rc.DisplayTitle,
                desiredVehicleId: rc.VehicleId > 0 ? rc.VehicleId : null,
                desiredTextId: rc.TextId > 0 ? rc.TextId : null);

            rc.VehicleId = newVehId;
            rc.TextId = newTxtId;

            // Remove dummy cloned car SDS from stage (the real converted car SDS already lives in gameRoot!)
            string dummyCloneSds = Path.Combine(stageRoot, "pc", "sds", "cars", rc.CarSdsFileName);
            if (File.Exists(dummyCloneSds))
                File.Delete(dummyCloneSds);

            var (pkgMats, rimPayload, tirePayload, wheelDdsDir) =
                BackupAndTransactionManager.LoadCarRegistrationPackage(gameRoot, rc.CarSlug);

            foreach (var m in pkgMats)
                mergedMats[m.GetMaterialHash()] = m;

            matLib.Materials = mergedMats;
            matLib.WriteMatFile(stageMtlPath);
            ReloadMafiaMaterialsCache();

            if (WheelAndPhysicsConverter.SafeStockWheelSlots.Contains(rc.WheelProtoName, StringComparer.OrdinalIgnoreCase))
            {
                WheelAndPhysicsConverter.RegisterWheelInCarsUniversal(
                    stageUnivFile,
                    rc.WheelProtoName,
                    rimPayload,
                    tirePayload,
                    rc.WheelTextureFiles,
                    wheelDdsDir);
            }
        }

        matLib.Materials = mergedMats;
        matLib.WriteMatFile(stageMtlPath);
        ReloadMafiaMaterialsCache();

        SdsBuilderAndVerifier.EnsureBufferPoolsWithinEngineCaps(stageUnivFile.FullName);

        uint univVram = SdsArchive.Open(stageUnivFile.FullName).SlotVramRequired;
        long maxCarVram = 24L * 1024L * 1024L;
        foreach (var rc in remainingCars)
        {
            string liveCarSds = Path.Combine(gameRoot, "pc", "sds", "cars", rc.CarSdsFileName);
            if (File.Exists(liveCarSds))
            {
                uint cv = SdsArchive.Open(liveCarSds).SlotVramRequired;
                if (cv > maxCarVram) maxCarVram = cv;
            }
        }

        byte[] vanillaCfgBytes = File.ReadAllBytes(Path.Combine(vanillaFilesDir, "edit", "sdsconfig.bin"));
        byte[] patchedCfg = SdsBuilderAndVerifier.BuildPatchedSdsConfig(vanillaCfgBytes, univVram, maxCarVram);
        File.WriteAllBytes(Path.Combine(stageRoot, "edit", "sdsconfig.bin"), patchedCfg);
    }

    // ---------- In-Place Repair of Already-Installed Cars (Fixes 0x014B0710 Crash Without Re-Dropping RPFs!) ----------

    public static List<InstalledCarRecord> RepairInstalledCars(
        string gameRoot,
        bool allowUacElevation = true,
        Action<string>? onLog = null)
    {
        if (!MafiaGameLocator.TryNormalizeAndValidateGameRoot(gameRoot, out string validRoot, out string err))
            throw new InvalidOperationException($"مسار اللعبة غير صالح: {err}");

        MafiaGameLocator.AssertGameNotRunning();
        var (dinput8DllPath, astraMenuLuaPath) = LocateRuntimePayloadFiles();
        VanillaBackupManifest vanillaManifest = BackupAndTransactionManager.EnsureVanillaBackup(validRoot);
        string vanillaFilesDir = Path.Combine(BackupAndTransactionManager.GetVanillaBackupDir(validRoot), "files");
        string donorCarRefPath = Path.Combine(vanillaFilesDir, "pc", "sds", "cars", MafiaGameLocator.DonorCarStem + ".sds");
        List<InstalledCarRecord> installed = BackupAndTransactionManager.LoadInstalledCars(validRoot);

        if (installed.Count == 0)
            return installed;

        // Assign collision-free unused stock Mafia II wheel slots to every non-legacy car
        var usedSlots = new HashSet<string>(
            installed.Where(c => c.IsLegacyImported && !string.IsNullOrWhiteSpace(c.WheelProtoName))
                     .Select(c => c.WheelProtoName),
            StringComparer.OrdinalIgnoreCase);

        foreach (var car in installed.Where(c => !c.IsLegacyImported).OrderBy(c => c.VehicleId))
        {
            if (string.IsNullOrWhiteSpace(car.WheelProtoName) ||
                !WheelAndPhysicsConverter.SafeStockWheelSlots.Contains(car.WheelProtoName, StringComparer.OrdinalIgnoreCase) ||
                usedSlots.Contains(car.WheelProtoName))
            {
                string? free = WheelAndPhysicsConverter.SafeStockWheelSlots.FirstOrDefault(s => !usedSlots.Contains(s));
                car.WheelProtoName = free ?? WheelAndPhysicsConverter.SafeStockWheelSlots[usedSlots.Count % WheelAndPhysicsConverter.SafeStockWheelSlots.Length];
            }
            usedSlots.Add(car.WheelProtoName);
        }

        string tempStage = Path.Combine(Path.GetTempPath(), $"astra-repair-{Guid.NewGuid():N}"[..23]);
        Directory.CreateDirectory(tempStage);
        try
        {
            lock (IllusionEnvLock)
            {
                onLog?.Invoke($"Rebuilding clean cars_universal.sds & shared tables for {installed.Count} installed car(s)...");
                RebuildSharedBaselineInStage(tempStage, validRoot, vanillaManifest, installed);

                var plan = new DeploymentTransactionPlan
                {
                    GameRoot = validRoot,
                    InvalidateMainGameVfsCache = IsMainProgramFilesGame(validRoot),
                };

                void AddWrite(string rel, string src)
                {
                    plan.Writes.Add(new TransactionWriteItem
                    {
                        RelPath = rel,
                        SourcePath = src,
                        ExpectedSha256 = RpfExtractor.ComputeFileSha256(src),
                    });
                }

                // Repair each non-legacy car's .sds in tempStage:
                //  1. Rekey Root VB/IB hashes from colliding Root_VB_0/Root_IB_0 -> unique <prefix>_Root_VB_0/IB_0
                //  2. Update EntityDataStorage Wheel0/Wheel1 -> assigned SafeStockWheelSlot (e.g. wheel_civ11, wheel_civ11_hot)
                //  3. Ensure <= 1 MiB IndexBufferPools & shipped SlotRamRequired / OtherRamRequired
                long maxCarVram = 24L * 1024L * 1024L;
                foreach (var car in installed)
                {
                    string liveCarPath = Path.Combine(validRoot, "pc", "sds", "cars", car.CarSdsFileName);
                    if (!File.Exists(liveCarPath)) continue;

                    if (car.IsLegacyImported)
                    {
                        if (!CarSdsNeedsInPlaceRepair(liveCarPath))
                        {
                            uint v = SdsArchive.Open(liveCarPath).SlotVramRequired;
                            if (v > maxCarVram) maxCarVram = v;
                            continue;
                        }
                    }

                    string stageCarPath = Path.Combine(tempStage, "pc", "sds", "cars", car.CarSdsFileName);
                    Directory.CreateDirectory(Path.GetDirectoryName(stageCarPath)!);
                    File.Copy(liveCarPath, stageCarPath, overwrite: true);

                    RepairSingleCarSdsInPlace(stageCarPath, donorCarRefPath, car.AssetPrefix, car.WheelProtoName, onLog);

                    car.CarSdsSha256 = RpfExtractor.ComputeFileSha256(stageCarPath);
                    car.CarSdsBytes = new FileInfo(stageCarPath).Length;
                    uint repairedVram = SdsArchive.Open(stageCarPath).SlotVramRequired;
                    if (repairedVram > maxCarVram) maxCarVram = repairedVram;

                    AddWrite(Path.Combine("pc", "sds", "cars", car.CarSdsFileName), stageCarPath);
                }

                string stageUnivPath = Path.Combine(tempStage, "pc", "sds", "cars", "cars_universal.sds");
                uint univVram = SdsArchive.Open(stageUnivPath).SlotVramRequired;
                byte[] vanillaCfgBytes = File.ReadAllBytes(Path.Combine(vanillaFilesDir, "edit", "sdsconfig.bin"));
                byte[] patchedCfg = SdsBuilderAndVerifier.BuildPatchedSdsConfig(vanillaCfgBytes, univVram, maxCarVram);
                string stageCfgPath = Path.Combine(tempStage, "edit", "sdsconfig.bin");
                File.WriteAllBytes(stageCfgPath, patchedCfg);

                string stageJson = Path.Combine(tempStage, "pc", "astra_cars.json");
                File.WriteAllText(stageJson, BackupAndTransactionManager.BuildAstraCarsJson(installed), new UTF8Encoding(false));

                AddWrite(@"pc\sds\cars\cars_universal.sds", stageUnivPath);
                AddWrite(@"edit\materials\default.mtl", Path.Combine(tempStage, "edit", "materials", "default.mtl"));
                AddWrite(@"edit\sdsconfig.bin", stageCfgPath);
                AddWrite(@"pc\sds\tables\tables.sds", Path.Combine(tempStage, "pc", "sds", "tables", "tables.sds"));
                AddWrite(@"pc\sds\tables\ingame.sds", Path.Combine(tempStage, "pc", "sds", "tables", "ingame.sds"));
                foreach (string sdsLangDir in Directory.GetDirectories(Path.Combine(tempStage, "pc"), "sds_*"))
                {
                    string langName = Path.GetFileName(sdsLangDir);
                    string relText = Path.Combine("pc", langName, "text", "text_default.sds");
                    string fullText = Path.Combine(tempStage, relText);
                    if (File.Exists(fullText))
                        AddWrite(relText, fullText);
                }
                AddWrite(@"pc\astra_cars.json", stageJson);
                AddWrite(@"pc\astra_menu.lua", astraMenuLuaPath);
                AddWrite(@"pc\dinput8.dll", dinput8DllPath);

                onLog?.Invoke($"Applying atomic repair transaction ({plan.Writes.Count} files) to {validRoot}...");
                BackupAndTransactionManager.ApplyTransaction(plan, allowUacElevation);
                BackupAndTransactionManager.SaveInstalledCars(validRoot, installed);
                onLog?.Invoke("Repair complete!");
                return installed;
            }
        }
        finally
        {
            try { if (Directory.Exists(tempStage)) Directory.Delete(tempStage, recursive: true); } catch { }
        }
    }

    private static bool CarSdsNeedsInPlaceRepair(string carSdsPath)
    {
        try
        {
            var arc = SdsArchive.Open(carSdsPath);
            if (arc.OtherRamRequired == 0 || arc.SlotRamRequired > 292096u) return true;
            var frEntry = arc.Entries.FirstOrDefault(e => arc.ResourceTypes[e.TypeId].Name == "FrameResource");
            if (frEntry?.Data == null) return false;
            var fr = new FrameResource();
            fr.ReadFromFile(new MemoryStream(frEntry.Data, false));
            foreach (var m in fr.FrameObjects.Values.OfType<FrameObjectModel>())
            {
                if (m.UnkFlags != GeometryAndRigConverter.SkinnedBodyUnkFlags || m.DeformPartIndex != 255)
                    return true;
                if (m.SplitBlockSizeStored != m.ComputeSplitBlockSize())
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    private static void RepairSingleCarSdsInPlace(
        string carSdsPath,
        string donorCarRefPath,
        string assetPrefix,
        string newWheelSlot,
        Action<string>? onLog)
    {
        var arc = SdsArchive.Open(carSdsPath);
        const ulong legacyRootVb = 0xD938EF39A9440DF9UL; // Fnv64("Root_VB_0")
        const ulong legacyRootIb = 0xC4CC423A2F2E1770UL; // Fnv64("Root_IB_0")

        var newVbRef = new Illusion.Formats.Hashing.HashName(); newVbRef.Set($"{assetPrefix}_Root_VB_0");
        var newIbRef = new Illusion.Formats.Hashing.HashName(); newIbRef.Set($"{assetPrefix}_Root_IB_0");

        // 1. Rekey Root VB/IB + repair FrameObjectModel.UnkFlags (0x80000003 required by mafia2.exe 0x0068B33C)
        var frEntry = arc.Entries.Single(e => arc.ResourceTypes[e.TypeId].Name == "FrameResource");
        var fr = new FrameResource();
        fr.ReadFromFile(new MemoryStream(frEntry.Data!, false));

        bool rekeyedRoot = false;
        int fixedUnkFlags = 0;
        bool frDirty = false;
        foreach (var m in fr.FrameObjects.Values.OfType<FrameObjectModel>())
        {
            if (m.UnkFlags != GeometryAndRigConverter.SkinnedBodyUnkFlags)
            {
                m.UnkFlags = GeometryAndRigConverter.SkinnedBodyUnkFlags;
                fixedUnkFlags++;
                frDirty = true;
            }
            if (m.DeformPartIndex != 255)
            {
                m.DeformPartIndex = 255;
                frDirty = true;
            }
            if (m.SplitBlockSizeStored != m.ComputeSplitBlockSize())
            {
                m.RecomputeSplitCounters();
                frDirty = true;
            }
            if (m.Name.String == "Root" && m.Geometry?.LOD != null)
            {
                foreach (var lod in m.Geometry.LOD)
                {
                    if (lod.VertexBufferRef.Hash == legacyRootVb)
                    {
                        lod.VertexBufferRef = newVbRef;
                        rekeyedRoot = true;
                        frDirty = true;
                    }
                    if (lod.IndexBufferRef.Hash == legacyRootIb)
                    {
                        lod.IndexBufferRef = newIbRef;
                        rekeyedRoot = true;
                        frDirty = true;
                    }
                }
            }
        }
        if (frDirty)
        {
            frEntry.Data = fr.WriteToStream();
        }
        if (rekeyedRoot)
        {
            foreach (var e in arc.Entries.Where(x => arc.ResourceTypes[x.TypeId].Name == "VertexBufferPool"))
            {
                var pool = new Illusion.Formats.Geometry.VertexBufferPool(new MemoryStream(e.Data!, false));
                if (pool.Buffers.TryGetValue(legacyRootVb, out var oldVb))
                {
                    pool.Buffers.Remove(legacyRootVb);
                    pool.Buffers[newVbRef.Hash] = new Illusion.Formats.Geometry.VertexBuffer(newVbRef.Hash) { Data = oldVb.Data };
                    using var ms = new MemoryStream();
                    pool.WriteToFile(ms);
                    e.Data = ms.ToArray();
                }
            }
            foreach (var e in arc.Entries.Where(x => arc.ResourceTypes[x.TypeId].Name == "IndexBufferPool"))
            {
                var pool = new Illusion.Formats.Geometry.IndexBufferPool(new MemoryStream(e.Data!, false));
                if (pool.Buffers.TryGetValue(legacyRootIb, out var oldIb))
                {
                    pool.Buffers.Remove(legacyRootIb);
                    var nb = new Illusion.Formats.Geometry.IndexBuffer(newIbRef.Hash);
                    nb.SetFormat(oldIb.IndexFormat);
                    nb.SetData(oldIb.GetData());
                    pool.Buffers[newIbRef.Hash] = nb;
                    using var ms = new MemoryStream();
                    pool.WriteToFile(ms);
                    e.Data = ms.ToArray();
                }
            }
        }

        // 2. Update EntityDataStorage Wheel0.WheelModel & Wheel1.WheelModel -> assigned SafeStockWheelSlot
        var edsEntry = arc.Entries.Single(e => arc.ResourceTypes[e.TypeId].Name == "EntityDataStorage");
        string tmpEds = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(tmpEds, edsEntry.Data!);
            var eds = Illusion.Formats.EntityData.EntityDataStorageFile.Load(tmpEds);
            foreach (var table in eds.Tables)
            {
                foreach (var f in table.Fields)
                {
                    if (f.Name is "Wheel0.WheelModel" or "Wheel1.WheelModel")
                        f.Text = newWheelSlot;
                }
            }
            edsEntry.Data = eds.ToBytes();
        }
        finally
        {
            try { if (File.Exists(tmpEds)) File.Delete(tmpEds); } catch { }
        }

        using (var fs = File.Create(carSdsPath))
            arc.Save(fs, new Illusion.Formats.SdsWriteOptions());

        // 3. Enforce <= 1 MiB IndexBufferPools + shipped SlotRamRequired / OtherRamRequired
        int ibpCount = SdsBuilderAndVerifier.EnsureBufferPoolsWithinEngineCaps(carSdsPath);
        SdsBuilderAndVerifier.EnsureShippedCarMemoryRequirements(carSdsPath, donorCarRefPath);

        var finalArc = SdsArchive.Open(carSdsPath);
        onLog?.Invoke($"Repaired {Path.GetFileName(carSdsPath)}: wheel={newWheelSlot}, rootRekeyed={rekeyedRoot}, fixedUnkFlags={fixedUnkFlags}, IBP={ibpCount}, SR={finalArc.SlotRamRequired}, OR={finalArc.OtherRamRequired}, SV={finalArc.SlotVramRequired / 1048576.0:F1} MiB.");
    }
}
