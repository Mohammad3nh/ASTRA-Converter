#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using CodeWalker.GameFiles;
using CodeWalker.Utils;

namespace AstraConverter.Engine;

public static class RpfExtractor
{
    [DllImport("Bc7Reader.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DecodeBc7(byte[] src, int n, int w, int h, [Out] byte[] dst, int cap);

    private static readonly Dictionary<uint, string> KnownShaders = BuildShaderTable();

    private static readonly HashSet<string> WantedVectorParams = new(StringComparer.OrdinalIgnoreCase)
    {
        "matDiffuseColor", "reflectivePower", "emissiveMultiplier",
        "specularIntensityMult", "specularFalloffMult", "specularFresnel",
        "bumpiness", "envEffScale", "specMapIntMask", "HardAlphaBlend",
        "specular2Color_DirLerp", "dirtColor", "LicensePlateFontTint"
    };

    // Only unambiguous 1-to-1 real-world GTA V make codes; multi-brand fictional lore codes stay in FictionalGtaMakes
    private static readonly Dictionary<string, string> UnambiguousRealMakes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["BENEFAC"] = "Mercedes-Benz",
        ["UBERMACH"] = "BMW",
        ["OBEY"] = "Audi",
        ["EMPEROR"] = "Lexus",
        ["PFISTER"] = "Porsche",
        ["TRUFFADE"] = "Bugatti",
    };

    private static readonly HashSet<string> FictionalGtaMakes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ALBANY", "ANNIS", "BF", "BOLLOKAN", "BRAVADO", "BRUTE", "BUCKING", "CANIS", "CHARIOT",
        "CHEVAL", "CLASSIQUE", "COIL", "DECLASSE", "DEWBAUCH", "DINKA", "DUDE", "ENUS", "FATHOM",
        "GALIVAN", "GROTTI", "HIJAK", "HVY", "IMPONTE", "INVETERO", "JACKSHEE", "KARIN", "LAMPADA",
        "MAIBATSU", "MAMMOTH", "MTL", "NAGASAKI", "OCELOT", "OVERFLOD", "PEGASSI", "PRINCIPE",
        "PROGEN", "SCHYSTER", "SHITZU", "STANLEY", "VAPID", "VULCAR", "WEENY", "WILLARD", "ZIRCONIU"
    };

    private static readonly HashSet<string> GenericFolderHints = new(StringComparer.OrdinalIgnoreCase)
    {
        "content", "dlcpacks", "x64", "dlc", "vehicles", "addon", "add-on", "addon method",
        "replace", "replace method", "files", "data", "levels", "gta5", "mods", "update",
        "desktop", "downloads", "temp", "tmp", "extracted_dlc"
    };

    private static readonly HashSet<string> ArchiveNoiseTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "addon", "replace", "fivem", "gtav", "gta5", "rpf", "oiv", "mod", "mods", "pack",
        "unlocked", "els", "sp", "dl", "dlc", "car", "vehicle", "final", "update", "fix"
    };

    public static uint Joaat(string s)
    {
        uint h = 0;
        foreach (char ch in s.ToLowerInvariant())
        {
            h += (byte)ch;
            h += h << 10;
            h ^= h >> 6;
        }
        h += h << 3;
        h ^= h >> 11;
        h += h << 15;
        return h;
    }

    private static Dictionary<uint, string> BuildShaderTable()
    {
        string[] names =
        [
            "vehicle_paint1", "vehicle_paint1_enveff", "vehicle_paint1_siren",
            "vehicle_paint2", "vehicle_paint2_enveff",
            "vehicle_paint3", "vehicle_paint3_enveff", "vehicle_paint3_livery", "vehicle_paint3_siren",
            "vehicle_paint4", "vehicle_paint4_enveff",
            "vehicle_paint5_enveff", "vehicle_paint6", "vehicle_paint6_enveff",
            "vehicle_paint7", "vehicle_paint8", "vehicle_paint9",
            "vehicle_vehglass", "vehicle_vehglass_inner", "vehicle_vehglass_crack", "vehicle_glass",
            "vehicle_mesh", "vehicle_mesh_enveff", "vehicle_mesh2_enveff", "vehicle_mesh3_enveff", "vehicle_mesh_siren",
            "vehicle_interior", "vehicle_interior2", "vehicle_interior2_enveff", "vehicle_interior_enveff",
            "vehicle_tire", "vehicle_tire_emissive", "vehicle_tire_siren", "vehicle_tyre",
            "vehicle_lightsemissive", "vehicle_lightsemissive_siren", "vehicle_lights", "vehicle_emissive_opaque",
            "vehicle_dash_emissive", "vehicle_dash_emissive_opaque", "vehicle_dash_emissive_opaque_alpha",
            "vehicle_licenseplate", "vehicle_badges", "vehicle_badges_enveff", "vehicle_decal", "vehicle_decal2",
            "vehicle_shuts", "vehicle_detail", "vehicle_detail2", "vehicle_basic", "vehicle_generic",
            "vehicle_chrome", "vehicle_chrome_enveff", "vehicle_rims1", "vehicle_rims2", "vehicle_rims3",
            "vehicle_track", "vehicle_track2", "vehicle_track_siren", "vehicle_cloth", "vehicle_cloth2",
            "vehicle_blurredrotor_emissive", "vehicle_nosmoke", "vehicle_metallic", "vehicle_metallic_enveff",
            "vehicle_subsurf", "vehicle_rubber", "vehicle_carbon",
            "spec", "normal_spec", "normal", "default", "emissive", "emissive_speclum", "decal", "decal_normal_only"
        ];
        var map = new Dictionary<uint, string>();
        foreach (string n in names)
        {
            map[Joaat(n)] = n;
            map[Joaat(n + ".sps")] = n + ".sps";
        }
        return map;
    }

    private static string ResolveShaderHash(uint h) =>
        KnownShaders.TryGetValue(h, out string? name) ? name : $"hash_{h:X8}";

    public static string ComputeFileSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    /// <summary>
    /// Resolves dropped path (file, directory containing dlc.rpf, or .zip containing dlc.rpf)
    /// to an actual dlc.rpf path on disk.
    /// </summary>
    public static (string RpfPath, string? ExtractedTempFile, string OriginHintName) ResolveInputToRpf(
        string inputPath, string tempWorkDir)
    {
        if (string.IsNullOrWhiteSpace(inputPath))
            throw new UnsupportedModException("لم يتم تحديد أي ملف مود.", "Empty input path");

        inputPath = inputPath.Trim().Trim('"');
        if (Directory.Exists(inputPath))
        {
            var candidates = Directory.GetFiles(inputPath, "*.rpf", SearchOption.AllDirectories)
                .OrderBy(p => Path.GetFileName(p).Equals("dlc.rpf", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ToList();
            if (candidates.Count == 0)
            {
                throw new UnsupportedModException(
                    "المجلد المختار لا يحتوي على أي ملف dlc.rpf خاص بمود سيارة GTA V.",
                    $"No .rpf found inside directory '{inputPath}'");
            }
            string picked = candidates[0];
            string folderHint = Path.GetFileName(Path.GetDirectoryName(picked) ?? inputPath);
            return (picked, null, folderHint);
        }

        if (!File.Exists(inputPath))
        {
            throw new UnsupportedModException(
                "الملف المحدد غير موجود أو تعذر الوصول إليه.",
                $"File not found: '{inputPath}'");
        }

        string ext = Path.GetExtension(inputPath).ToLowerInvariant();
        if (ext is ".zip" or ".oiv")
        {
            Directory.CreateDirectory(tempWorkDir);
            using var zip = ZipFile.OpenRead(inputPath);
            var rpfEntry = zip.Entries
                .Where(e => e.Name.EndsWith(".rpf", StringComparison.OrdinalIgnoreCase) && e.Length > 32)
                .OrderBy(e => e.Name.Equals("dlc.rpf", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .FirstOrDefault();
            if (rpfEntry == null)
            {
                throw new UnsupportedModException(
                    "ملف ZIP لا يحتوي على أرشيف dlc.rpf بداخل حزمة المود (قد يكون مود استبدال ملفات مفكوكة أو غير مدعوم).",
                    $"ZIP '{Path.GetFileName(inputPath)}' contains no .rpf entry");
            }
            if (rpfEntry.Length > 536_870_912L)
            {
                throw new UnsupportedModException(
                    "حجم ملف dlc.rpf داخل الأرشيف يتجاوز الحد الآمن المدعوم (512 ميغابايت).",
                    $"Entry '{rpfEntry.FullName}' is {rpfEntry.Length} bytes");
            }
            string entryDirHint = Path.GetFileName(Path.GetDirectoryName(rpfEntry.FullName.Replace('/', '\\')) ?? "");
            if (GenericFolderHints.Contains(entryDirHint))
                entryDirHint = "";

            string? oivNameHint = null;
            var asmEntry = zip.Entries.FirstOrDefault(e => e.Name.Equals("assembly.xml", StringComparison.OrdinalIgnoreCase) && e.Length is > 10 and < 500_000);
            if (asmEntry != null)
            {
                try
                {
                    using var sr = new StreamReader(asmEntry.Open(), Encoding.UTF8);
                    var xdoc = XDocument.Parse(sr.ReadToEnd());
                    string? pkgName = (string?)xdoc.Root?.Element("metadata")?.Element("name");
                    if (!string.IsNullOrWhiteSpace(pkgName) && !GenericFolderHints.Contains(pkgName.Trim()))
                        oivNameHint = pkgName.Trim();
                }
                catch { }
            }

            string archiveStemHint = CleanArchiveTitleHint(Path.GetFileNameWithoutExtension(inputPath));
            string hint = !string.IsNullOrWhiteSpace(archiveStemHint) && archiveStemHint.Contains(' ')
                ? archiveStemHint
                : (!string.IsNullOrWhiteSpace(oivNameHint) ? oivNameHint : (!string.IsNullOrWhiteSpace(entryDirHint) ? entryDirHint : archiveStemHint));

            string outRpf = Path.Combine(tempWorkDir, "extracted_dlc.rpf");
            rpfEntry.ExtractToFile(outRpf, overwrite: true);
            return (outRpf, outRpf, hint);
        }

        if (ext is ".rar" or ".7z")
        {
            throw new UnsupportedModException(
                $"الملف مضغوط بصيغة {ext.ToUpperInvariant()}؛ يرجى فك الضغط وسحب ملف dlc.rpf (أو أرشيف ZIP) مباشرة إلى البرنامج.",
                $"Archive format '{ext}' requires extraction to dlc.rpf");
        }

        string parentHint = Path.GetFileName(Path.GetDirectoryName(inputPath) ?? "");
        if (string.IsNullOrWhiteSpace(parentHint) || GenericFolderHints.Contains(parentHint))
        {
            parentHint = CleanArchiveTitleHint(Path.GetFileNameWithoutExtension(inputPath));
        }
        return (Path.GetFullPath(inputPath), null, parentHint);
    }

    private static IEnumerable<RpfFile> WalkRpfTree(RpfFile file, int depth)
    {
        if (depth > 7)
        {
            throw new UnsupportedModException(
                "أرشيف RPF متداخل بعمق غير صالح أو تالف.",
                "Nested RPF depth exceeded 7");
        }
        yield return file;
        if (file.Children != null)
        {
            foreach (var child in file.Children)
            {
                foreach (var sub in WalkRpfTree(child, depth + 1))
                    yield return sub;
            }
        }
    }

    private static XDocument ParseSafeXmlMeta(RpfFileEntry entry)
    {
        byte[]? bytes = entry.File.ExtractFile(entry);
        if (bytes == null || bytes.Length == 0 || bytes.Length > 12_000_000)
        {
            throw new UnsupportedModException(
                $"ملف البيانات الوصفية ({entry.Name}) فارغ أو يتجاوز الحجم المسموح.",
                $"Invalid meta size for {entry.Path}");
        }
        try
        {
            // Strip UTF-8 BOM or leading whitespace/nulls cleanly
            string text = Encoding.UTF8.GetString(bytes).Trim('\0', '\uFEFF', ' ', '\t', '\r', '\n');
            using var sr = new StringReader(text);
            using var xr = XmlReader.Create(sr, new XmlReaderSettings
            {
                XmlResolver = null,
                DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = 12_000_000,
                IgnoreComments = true,
            });
            return XDocument.Load(xr);
        }
        catch (Exception ex)
        {
            throw new UnsupportedModException(
                $"تعذر قراءة ملف البيانات ({entry.Name}) داخل المود بسبب صيغة XML تالفة أو مشفرة.",
                $"{entry.Name}: {ex.Message}");
        }
    }

    private static Dictionary<uint, string> ParseGxt2Strings(IEnumerable<RpfFileEntry> entries)
    {
        var map = new Dictionary<uint, string>();
        foreach (var e in entries.Where(x => x.NameLower.EndsWith(".gxt2", StringComparison.Ordinal)))
        {
            try
            {
                byte[]? data = e.File.ExtractFile(e);
                if (data == null || data.Length < 12) continue;
                if (data[0] != (byte)'2' || data[1] != (byte)'T' || data[2] != (byte)'X' || data[3] != (byte)'G')
                    continue;
                uint count = BitConverter.ToUInt32(data, 4);
                if (count > 200_000 || 8 + count * 8 > data.Length) continue;
                for (uint i = 0; i < count; i++)
                {
                    int rec = (int)(8 + i * 8);
                    uint hash = BitConverter.ToUInt32(data, rec);
                    uint off = BitConverter.ToUInt32(data, rec + 4);
                    if (off >= data.Length) continue;
                    int end = (int)off;
                    while (end < data.Length && data[end] != 0) end++;
                    string val = Encoding.UTF8.GetString(data, (int)off, end - (int)off).Trim();
                    if (!string.IsNullOrWhiteSpace(val) && !map.ContainsKey(hash))
                        map[hash] = val;
                }
            }
            catch
            {
                // Ignore malformed optional localization files
            }
        }
        return map;
    }

    private static string StrElem(XElement parent, string name) =>
        ((string?)parent.Element(name) ?? "").Trim();

    private static string ClassifyVehicleType(XElement vehItem, string layout)
    {
        string rawType = StrElem(vehItem, "type").ToUpperInvariant();
        if (rawType.Contains("BIKE") && !rawType.Contains("QUAD"))
        {
            throw new UnsupportedModException(
                "هذا المود خاص بدراجة نارية (Motorcycle/Bike)، ويدعم ASTRA Converter السيارات رباعية العجلات فقط.",
                $"Unsupported vehicles.meta type='{rawType}'");
        }
        if (rawType.Contains("BOAT") || rawType.Contains("SUBMARINE"))
        {
            throw new UnsupportedModException(
                "هذا المود خاص بقارب أو غواصة (Boat)، ويدعم ASTRA Converter السيارات رباعية العجلات فقط.",
                $"Unsupported vehicles.meta type='{rawType}'");
        }
        if (rawType.Contains("HELI") || rawType.Contains("PLANE") || rawType.Contains("BLIMP"))
        {
            throw new UnsupportedModException(
                "هذا المود خاص بطائرة أو مروحية (Aircraft)، ويدعم ASTRA Converter السيارات رباعية العجلات فقط.",
                $"Unsupported vehicles.meta type='{rawType}'");
        }
        if (rawType.Contains("TRAIN") || rawType.Contains("TRAILER"))
        {
            throw new UnsupportedModException(
                "هذا المود خاص بقطار أو مقطورة (Train/Trailer) غير مدعومة كسيارة قيادة مستقلة.",
                $"Unsupported vehicles.meta type='{rawType}'");
        }

        string vClass = StrElem(vehItem, "vehicleClass").ToUpperInvariant();
        return vClass switch
        {
            var s when s.Contains("SUV") => "SUV",
            var s when s.Contains("SEDAN") => "Sedan",
            var s when s.Contains("COUPE") => "Coupe",
            var s when s.Contains("SUPER") => "Supercar",
            var s when s.Contains("SPORT") => "Sports",
            var s when s.Contains("MUSCLE") => "Muscle",
            var s when s.Contains("OFF_ROAD") || s.Contains("OFFROAD") => "Off-Road / 4x4",
            var s when s.Contains("COMPACT") => "Compact",
            var s when s.Contains("VAN") => "Van",
            var s when s.Contains("COMMERCIAL") || s.Contains("UTILITY") => "Truck / Utility",
            _ => layout.ToUpperInvariant().Contains("RANGER") || layout.ToUpperInvariant().Contains("HIGHWINDOW") || layout.ToUpperInvariant().Contains("STRETCH")
                ? "SUV / Crossover"
                : "Passenger Vehicle"
        };
    }

    private static string NormalizeAlnum(string? s) =>
        string.IsNullOrWhiteSpace(s) ? "" : Regex.Replace(s, "[^A-Za-z0-9]", "").ToLowerInvariant();

    private static string CleanArchiveTitleHint(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = Regex.Replace(raw, @"\badd[-_ ]?on\b", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"\[[^\]]*\]|\([^\)]*\)", " ");
        bool hasMercedesBenz = Regex.IsMatch(s, @"mercedes[-_ ]+benz", RegexOptions.IgnoreCase);
        var parts = Regex.Split(s, @"[-_\s\.]+")
            .Where(t => !string.IsNullOrWhiteSpace(t) &&
                        !ArchiveNoiseTokens.Contains(t) &&
                        !Regex.IsMatch(t, @"^v?\d+(\.\d+)+$", RegexOptions.IgnoreCase))
            .ToList();
        if (parts.Count == 0) return "";
        string humanized = HumanizeToken(string.Join(" ", parts));
        if (hasMercedesBenz)
            humanized = Regex.Replace(humanized, @"\bMercedes Benz\b", "Mercedes-Benz", RegexOptions.IgnoreCase);
        return humanized;
    }

    private static string BuildCleanDisplayTitle(
        string modelKey, string makeRaw, string gameNameRaw, string hintName, Dictionary<uint, string> gxt2)
    {
        string? gxtMake = !string.IsNullOrWhiteSpace(makeRaw) && gxt2.TryGetValue(Joaat(makeRaw), out var mk) ? mk : null;
        string? gxtModel = !string.IsNullOrWhiteSpace(gameNameRaw) && gxt2.TryGetValue(Joaat(gameNameRaw), out var gm) ? gm : null;
        if (gxtModel == null && gxt2.TryGetValue(Joaat(modelKey), out var km))
            gxtModel = km;

        // 1. Author-supplied .gxt2 vehicle localization takes top priority
        if (!string.IsNullOrWhiteSpace(gxtModel))
        {
            string locMake = gxtMake ?? (UnambiguousRealMakes.TryGetValue(makeRaw, out var rm0) ? rm0 : (!FictionalGtaMakes.Contains(makeRaw) ? HumanizeToken(makeRaw) : ""));
            string locCombined = string.IsNullOrWhiteSpace(locMake) || gxtModel.StartsWith(locMake, StringComparison.OrdinalIgnoreCase)
                ? gxtModel
                : $"{locMake} {gxtModel}";
            return SanitizeMafiaTitle(locCombined);
        }

        // 2. Multi-word explicit title authored in vehicleMakeName (e.g. "Cadillac Escalade 2015")
        if (!string.IsNullOrWhiteSpace(makeRaw) && makeRaw.Contains(' ') && makeRaw.Length >= 6)
        {
            return SanitizeMafiaTitle(makeRaw);
        }

        // 3. Descriptive multi-word package/folder title (e.g. "Mercedes-Benz 500E W124", "Toyota RAV4 XA20")
        string cleanHint = CleanArchiveTitleHint(hintName);
        if (!string.IsNullOrWhiteSpace(cleanHint) && cleanHint.Contains(' ') && !GenericFolderHints.Contains(cleanHint))
        {
            return SanitizeMafiaTitle(cleanHint);
        }

        // 4. Unlocalized vehicles.meta: ignore leftover vanilla GTA V template <gameName> (GLENDALE, SCHAFTER, RADI, etc.)
        //    unless <gameName> actually corresponds to <modelName>
        string normModel = NormalizeAlnum(modelKey);
        string normGame = NormalizeAlnum(gameNameRaw);
        bool gameMatchesModel = normGame.Length >= 2 && normModel.Length >= 2 &&
                                (normGame.Contains(normModel, StringComparison.Ordinal) || normModel.Contains(normGame, StringComparison.Ordinal));
        string modelClean = HumanizeToken(gameMatchesModel ? gameNameRaw : modelKey);

        string makeClean = gxtMake
            ?? (UnambiguousRealMakes.TryGetValue(makeRaw, out var mapped) ? mapped
                : (!FictionalGtaMakes.Contains(makeRaw) ? HumanizeToken(makeRaw) : ""));

        string combined = string.IsNullOrWhiteSpace(makeClean) ||
                          modelClean.StartsWith(makeClean, StringComparison.OrdinalIgnoreCase) ||
                          modelClean.Equals(makeClean, StringComparison.OrdinalIgnoreCase)
            ? modelClean
            : $"{makeClean} {modelClean}";

        if (string.IsNullOrWhiteSpace(combined) && !string.IsNullOrWhiteSpace(cleanHint))
            combined = cleanHint;
        if (string.IsNullOrWhiteSpace(combined))
            combined = HumanizeToken(modelKey);

        return SanitizeMafiaTitle(combined);
    }

    private static string HumanizeToken(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw.Replace('_', ' ').Replace('-', ' ').Trim();
        s = Regex.Replace(s, @"\s+", " ");
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < words.Length; i++)
        {
            string w = words[i];
            if (w.Length <= 4 && w.Any(char.IsDigit))
                words[i] = w.ToUpperInvariant();
            else if (w.All(char.IsUpper) && w.Length > 4)
                words[i] = char.ToUpperInvariant(w[0]) + w[1..].ToLowerInvariant();
            else if (w.Length > 0)
                words[i] = char.ToUpperInvariant(w[0]) + w[1..];
        }
        return string.Join(" ", words);
    }

    private static string SanitizeMafiaTitle(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Replace(':', '-'))
        {
            if (!char.IsControl(c))
                sb.Append(c);
        }
        string res = Regex.Replace(sb.ToString().Trim(), @"\s+", " ");
        if (res.Length > 46)
            res = res[..46].Trim();
        return string.IsNullOrWhiteSpace(res) ? "ASTRA Custom Vehicle" : res;
    }

    // ---------- Pixel format decoders (BC7, BC5/ATI2, BC4/ATI1, A8, L8, DXT1/3/5, RGBA) ----------

    private static byte DecodeBc4Val(byte e0, byte e1, uint idx)
    {
        if (idx == 0) return e0;
        if (idx == 1) return e1;
        if (e0 > e1) return (byte)(((8 - idx) * e0 + (idx - 1) * e1) / 7);
        if (idx == 6) return 0;
        if (idx == 7) return 255;
        return (byte)(((6 - idx) * e0 + (idx - 1) * e1) / 5);
    }

    private static byte[]? DecodeBc5Rgba(byte[] src, int w, int h)
    {
        int bx = Math.Max(1, (w + 3) / 4), by = Math.Max(1, (h + 3) / 4);
        if (src.Length < bx * by * 16) return null;
        byte[] dst = new byte[4 * w * h];
        int off = 0;
        for (int ty = 0; ty < by; ty++)
        {
            for (int tx = 0; tx < bx; tx++)
            {
                byte r0 = src[off], r1 = src[off + 1];
                ulong rm = 0;
                for (int k = 0; k < 6; k++) rm |= ((ulong)src[off + 2 + k]) << (8 * k);
                byte g0 = src[off + 8], g1 = src[off + 9];
                ulong gm = 0;
                for (int k = 0; k < 6; k++) gm |= ((ulong)src[off + 10 + k]) << (8 * k);
                off += 16;
                for (int py = 0; py < 4; py++)
                {
                    int y = (ty << 2) + py;
                    if (y >= h) continue;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = (tx << 2) + px;
                        if (x >= w) continue;
                        int bit = 3 * (4 * py + px);
                        byte r = DecodeBc4Val(r0, r1, (uint)((rm >> bit) & 7));
                        byte g = DecodeBc4Val(g0, g1, (uint)((gm >> bit) & 7));
                        double nx = r / 127.5 - 1.0, ny = g / 127.5 - 1.0;
                        double nz = Math.Sqrt(Math.Max(0.0, 1.0 - nx * nx - ny * ny));
                        byte b = (byte)Math.Clamp((int)Math.Round((nz * 0.5 + 0.5) * 255.0), 0, 255);
                        int p = (y * w + x) * 4;
                        dst[p] = r;
                        dst[p + 1] = g;
                        dst[p + 2] = b;
                        dst[p + 3] = 255;
                    }
                }
            }
        }
        return dst;
    }

    public static byte[]? DecodeTextureToRgba8(Texture t)
    {
        if (t.Data?.FullData == null || t.Width < 1 || t.Height < 1 || t.Width > 8192 || t.Height > 8192)
            return null;

        string fmt = t.Format.ToString();
        int w = t.Width, h = t.Height;
        byte[] data = t.Data.FullData;

        if (fmt == "D3DFMT_BC7")
        {
            if (w > 4096 || h > 4096) return null;
            byte[] dst = new byte[4 * w * h];
            int hr = DecodeBc7(data, data.Length, w, h, dst, dst.Length);
            return hr == 0 ? dst : null;
        }
        if (fmt == "D3DFMT_A8")
        {
            if (data.Length < w * h) return null;
            int pitch = (t.Stride >= w && t.Stride * h <= data.Length) ? t.Stride : w;
            byte[] dst = new byte[4 * w * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * pitch;
                for (int x = 0; x < w; x++)
                {
                    int o = (y * w + x) * 4;
                    dst[o + 3] = data[row + x];
                }
            }
            return dst;
        }
        if (fmt == "D3DFMT_L8")
        {
            if (data.Length < w * h) return null;
            int pitch = (t.Stride >= w && t.Stride * h <= data.Length) ? t.Stride : w;
            byte[] dst = new byte[4 * w * h];
            for (int y = 0; y < h; y++)
            {
                int row = y * pitch;
                for (int x = 0; x < w; x++)
                {
                    byte l = data[row + x];
                    int o = (y * w + x) * 4;
                    dst[o] = l;
                    dst[o + 1] = l;
                    dst[o + 2] = l;
                    dst[o + 3] = 255;
                }
            }
            return dst;
        }
        if (fmt == "D3DFMT_ATI2")
        {
            return DecodeBc5Rgba(data, w, h);
        }

        byte[]? px = DDSIO.GetPixels(t, 0);
        if (px == null || px.Length != 4 * w * h) return null;

        for (int i = 0; i < px.Length; i += 4)
        {
            (px[i], px[i + 2]) = (px[i + 2], px[i]);
        }
        if (fmt == "D3DFMT_ATI1")
        {
            for (int i = 0; i < px.Length; i += 4)
            {
                byte r = px[i];
                px[i + 1] = r;
                px[i + 2] = r;
                px[i + 3] = 255;
            }
        }
        else if (fmt == "D3DFMT_X8R8G8B8")
        {
            for (int i = 3; i < px.Length; i += 4) px[i] = 255;
        }
        return px;
    }

    // ---------- Main RPF Extraction & 3D Analysis Entry Point (Stages 1..4 + Texture Streaming) ----------

    public static ExtractedModData ExtractAndAnalyze(
        string rpfPath,
        string originHintName,
        Action<StageProgress>? onProgress,
        Action<Texture, byte[]>? onDecodedTexture)
    {
        rpfPath = Path.GetFullPath(rpfPath);
        var fi = new FileInfo(rpfPath);
        if (!fi.Exists)
            throw new UnsupportedModException("ملف dlc.rpf غير موجود.", rpfPath);
        if (fi.Length < 32)
            throw new UnsupportedModException("الملف صغير جدًا أو فارغ ولا يمثل أرشيف مود سيارة.", $"Length={fi.Length}");
        if (fi.Length > 536_870_912L)
            throw new UnsupportedModException("حجم أرشيف RPF يتجاوز الحد الأقصى المدعوم (512 ميغابايت).", $"Length={fi.Length}");

        onProgress?.Invoke(PipelineStages.Make(1, $"فحص ترويسة الملف {fi.Name} ({fi.Length / 1048576.0:F1} MB)...", 0.15));

        using (var fs = File.OpenRead(rpfPath))
        using (var br = new BinaryReader(fs))
        {
            uint magic = br.ReadUInt32();
            uint entryCount = br.ReadUInt32();
            uint namesLen = br.ReadUInt32();
            uint encFlag = br.ReadUInt32();

            if (magic != 0x52504637u)
            {
                throw new UnsupportedModException(
                    "الملف المختار ليس أرشيف GTA V بصيغة RPF7 صالحة. يرجى سحب ملف dlc.rpf الخاص بمود السيارة.",
                    $"Header magic=0x{magic:X8} (expected 0x52504637 'RPF7')");
            }
            if (encFlag != 0x4E45504Fu)
            {
                throw new UnsupportedModException(
                    "أرشيف RPF مشفر بمفاتيح GTA V (NG/AES) وغير مفتوح (OPEN). يدعم البرنامج مودات السيارات المفتوحة OPEN RPF7.",
                    $"Encryption flag=0x{encFlag:X8} (expected 0x4E45504F 'OPEN')");
            }
            if (entryCount == 0 || entryCount > 100_000 || namesLen > 12_000_000)
            {
                throw new UnsupportedModException(
                    "فهرس أرشيف RPF تالف أو خارج النطاق المسموح.",
                    $"entries={entryCount}, namesLen={namesLen}");
            }
        }

        string sha256 = ComputeFileSha256(rpfPath);

        // Stage 2: Open RPF & discover nested archives and files
        onProgress?.Invoke(PipelineStages.Make(2, "فتح شجرة أرشيف RPF7 واكتشاف الملفات الداخلية...", 0.2));
        var archive = new RpfFile(rpfPath, Path.GetFileName(rpfPath));
        var scanErrors = new List<string>();
        archive.ScanStructure(_ => { }, err => scanErrors.Add(err));
        if (scanErrors.Count > 0)
        {
            throw new UnsupportedModException(
                "بنية أرشيف RPF تالفة أو غير مكتملة.",
                scanErrors[0]);
        }

        var entries = WalkRpfTree(archive, 0)
            .SelectMany(r => r.AllEntries ?? Enumerable.Empty<RpfEntry>())
            .OfType<RpfFileEntry>()
            .ToList();

        if (entries.Count == 0)
        {
            throw new UnsupportedModException(
                "أرشيف RPF فارغ ولا يحتوي على أي ملفات.",
                "0 file entries in RPF tree");
        }

        var vehMetaEntries = entries.Where(e => e.NameLower == "vehicles.meta").ToList();
        if (vehMetaEntries.Count == 0)
        {
            bool hasYmap = entries.Any(e => e.NameLower.EndsWith(".ymap") || e.NameLower.EndsWith(".ybn"));
            bool hasPed = entries.Any(e => e.NameLower.EndsWith(".ydd") && !e.NameLower.EndsWith(".yft"));
            string hint = hasYmap
                ? "يبدو أن هذا المود خاص بخريطة/مبانٍ (YMAP) وليس مود سيارة."
                : hasPed
                    ? "يبدو أن هذا المود خاص بشخصية/ملابس (YDD) وليس مود سيارة."
                    : "الأرشيف لا يحتوي على ملف تعريف المركبة vehicles.meta.";
            throw new UnsupportedModException(hint, "vehicles.meta missing in RPF");
        }

        var gxt2Strings = ParseGxt2Strings(entries);
        var handlingDocs = entries.Where(e => e.NameLower == "handling.meta").Select(ParseSafeXmlMeta).ToList();
        var parsedVehMetas = vehMetaEntries.Select(ParseSafeXmlMeta).ToList();

        // Parse <txdRelationships> parent -> child texture dictionary chain across vehicles.meta
        var txdParents = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vmDoc in parsedVehMetas)
        {
            foreach (var rel in vmDoc.Descendants("txdRelationships").Elements("Item"))
            {
                string parentTxd = StrElem(rel, "parent").ToLowerInvariant();
                string childTxd = StrElem(rel, "child").ToLowerInvariant();
                if (!string.IsNullOrWhiteSpace(parentTxd) && !string.IsNullOrWhiteSpace(childTxd))
                    txdParents[childTxd] = parentTxd;
            }
        }

        // Find the first valid vehicle entry in vehicles.meta that also has matching .yft and .ytd in the RPF
        XElement? chosenItem = null;
        RpfFileEntry? baseYftEntry = null;
        RpfFileEntry? hiYftEntry = null;
        RpfFileEntry? ytdEntry = null;
        string modelKey = "";
        string txdName = "";
        string firstFailureDetail = "";

        foreach (var vmDoc in parsedVehMetas)
        {
            foreach (var item in vmDoc.Descendants("Item").Where(x => x.Element("modelName") != null))
            {
                string candKey = StrElem(item, "modelName").ToLowerInvariant();
                if (!Regex.IsMatch(candKey, @"^[a-z0-9_-]{1,64}$"))
                    continue;

                string candTxd = StrElem(item, "txdName").ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(candTxd))
                    candTxd = candKey;

                var candYft = entries.FirstOrDefault(e => e.NameLower == candKey + ".yft");
                var candHi = entries.FirstOrDefault(e => e.NameLower == candKey + "_hi.yft");
                var candYtd = entries.FirstOrDefault(e => e.NameLower == candTxd + ".ytd")
                           ?? entries.FirstOrDefault(e => e.NameLower == candKey + ".ytd")
                           ?? entries.FirstOrDefault(e => e.NameLower == candTxd + "+hi.ytd")
                           ?? entries.FirstOrDefault(e => e.NameLower == candKey + "+hi.ytd");

                if (candYft == null && candHi == null)
                {
                    firstFailureDetail = $"لم يتم العثور على مجسم {candKey}.yft داخل الأرشيف.";
                    continue;
                }
                if (candYtd == null)
                {
                    firstFailureDetail = $"لم يتم العثور على أرشيف الخامات {candTxd}.ytd داخل المود.";
                    continue;
                }

                chosenItem = item;
                modelKey = candKey;
                txdName = candTxd;
                baseYftEntry = candYft ?? candHi;
                hiYftEntry = candHi;
                ytdEntry = candYtd;
                break;
            }
            if (chosenItem != null) break;
        }

        if (chosenItem == null || baseYftEntry == null || ytdEntry == null)
        {
            string reason = string.IsNullOrWhiteSpace(firstFailureDetail)
                ? "لم يتم العثور على تعريف سيارة صالح مرتبط بملفات المجسم (YFT) والخامات (YTD) داخل الأرشيف."
                : firstFailureDetail;
            throw new UnsupportedModException(reason, "No complete (vehicles.meta + .yft + .ytd) vehicle tuple found");
        }

        string makeRaw = StrElem(chosenItem, "vehicleMakeName");
        string gameNameRaw = StrElem(chosenItem, "gameName");
        string layout = StrElem(chosenItem, "layout");
        string handlingId = StrElem(chosenItem, "handlingId");
        if (string.IsNullOrWhiteSpace(handlingId))
            handlingId = modelKey;

        string vehicleClass = ClassifyVehicleType(chosenItem, layout);
        string displayTitle = BuildCleanDisplayTitle(modelKey, makeRaw, gameNameRaw, originHintName, gxt2Strings);

        onProgress?.Invoke(PipelineStages.Make(1, $"تم التعرف على السيارة: {displayTitle} ({vehicleClass})", 1.0));
        onProgress?.Invoke(PipelineStages.Make(2, $"تم اكتشاف {entries.Count} ملفًا داخل الأرشيف ({baseYftEntry.Name}, {ytdEntry.Name})", 1.0));

        // Stage 3: Extract YFT, YTD, and META files
        onProgress?.Invoke(PipelineStages.Make(3, $"استخراج المجسم {baseYftEntry.Name} والخامات {ytdEntry.Name} وبيانات handling.meta...", 0.3));

        YftFile baseYft;
        YftFile? hiYft = null;
        YtdFile ytdFile;
        try
        {
            baseYft = RpfFile.GetFile<YftFile>(baseYftEntry);
            if (hiYftEntry != null && !ReferenceEquals(hiYftEntry, baseYftEntry))
                hiYft = RpfFile.GetFile<YftFile>(hiYftEntry);
            ytdFile = RpfFile.GetFile<YtdFile>(ytdEntry);
        }
        catch (Exception ex)
        {
            throw new UnsupportedModException(
                "تعذر فك ضغط ملفات YFT أو YTD من الأرشيف (قد تكون تالفة أو مشفرة بصيغة غير متوافقة).",
                ex.Message);
        }

        if (baseYft?.Fragment?.Drawable?.DrawableModels?.High == null || baseYft.Fragment.Drawable.Skeleton?.Bones?.Items == null)
        {
            throw new UnsupportedModException(
                "مجسم السيارة (YFT) لا يحتوي على هيكل عظمي (Skeleton) أو نموذج ثلاثي الأبعاد صالح.",
                "Missing Fragment.Drawable.DrawableModels.High or Skeleton");
        }
        if (ytdFile?.TextureDict?.Textures?.data_items == null || ytdFile.TextureDict.Textures.data_items.Length == 0)
        {
            throw new UnsupportedModException(
                "ملف الخامات (YTD) فارغ ولا يحتوي على أي خامات للسيارة.",
                "Empty TextureDict in YTD");
        }

        // Parse handling.meta values
        var handling = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        Vector3? comOffset = null;
        int driveGears = 5;

        var hNode = handlingDocs
            .SelectMany(d => d.Descendants("Item"))
            .FirstOrDefault(x => string.Equals(StrElem(x, "handlingName"), handlingId, StringComparison.OrdinalIgnoreCase))
            ?? handlingDocs.SelectMany(d => d.Descendants("Item")).FirstOrDefault(x => x.Element("fMass") != null);

        if (hNode != null)
        {
            string[] floatFields =
            [
                "fMass", "fInitialDragCoeff", "fDriveBiasFront", "fInitialDriveForce",
                "fDriveInertia", "fInitialDriveMaxFlatVel", "fBrakeForce", "fBrakeBiasFront",
                "fHandBrakeForce", "fSteeringLock", "fTractionCurveMax", "fTractionCurveMin",
                "fSuspensionForce", "fSuspensionCompDamp", "fSuspensionReboundDamp",
                "fSuspensionUpperLimit", "fSuspensionLowerLimit", "fSuspensionBiasFront",
                "fAntiRollBarForce", "fAntiRollBarBiasFront"
            ];
            foreach (string fn in floatFields)
            {
                var el = hNode.Element(fn);
                if (el != null &&
                    float.TryParse((string?)el.Attribute("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out float fv) &&
                    float.IsFinite(fv))
                {
                    handling[fn] = fv;
                }
            }
            var gearsEl = hNode.Element("nInitialDriveGears");
            if (gearsEl != null && int.TryParse((string?)gearsEl.Attribute("value"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int ng))
                driveGears = Math.Clamp(ng, 3, 8);

            var comEl = hNode.Element("vecCentreOfMassOffset");
            if (comEl != null &&
                float.TryParse((string?)comEl.Attribute("x"), NumberStyles.Float, CultureInfo.InvariantCulture, out float cx) &&
                float.TryParse((string?)comEl.Attribute("y"), NumberStyles.Float, CultureInfo.InvariantCulture, out float cy) &&
                float.TryParse((string?)comEl.Attribute("z"), NumberStyles.Float, CultureInfo.InvariantCulture, out float cz) &&
                float.IsFinite(cx + cy + cz))
            {
                comOffset = new Vector3(cx, cy, cz);
            }
        }

        // Choose between base .yft and _hi.yft for maximum exterior/interior detail
        int baseTris = CountHighTriangles(baseYft);
        int hiTris = hiYft != null ? CountHighTriangles(hiYft) : 0;
        bool hiHasSkel = hiYft?.Fragment?.Drawable?.Skeleton?.Bones?.Items != null;
        int baseShaderCnt = baseYft.Fragment.Drawable.ShaderGroup?.Shaders?.data_items?.Length ?? 0;
        int hiShaderCnt = hiYft?.Fragment?.Drawable?.ShaderGroup?.Shaders?.data_items?.Length ?? 0;

        bool useHi = hiYft != null && hiHasSkel && (hiTris > baseTris || (hiTris == baseTris && hiShaderCnt > baseShaderCnt));
        YftFile chosenYft = useHi ? hiYft! : baseYft;

        onProgress?.Invoke(PipelineStages.Make(3, $"تم استخراج المجسم ({(useHi ? hiYftEntry!.Name : baseYftEntry.Name)}) و{ytdFile.TextureDict.Textures.data_items.Length} خامة.", 1.0));

        // Stage 4: Analyze 3D mesh, skeleton bones, wheel drawable, anchors, and build 3D preview
        onProgress?.Invoke(PipelineStages.Make(4, "تحليل الهيكل العظمي والمجسم ثلاثي الأبعاد واكتشاف العجلات...", 0.25));

        var drawable = chosenYft.Fragment.Drawable;
        var cwBones = drawable.Skeleton.Bones.Items;
        var bones = new BoneInfo[cwBones.Length];
        var anchors = new Dictionary<string, Vector3>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < cwBones.Length; i++)
        {
            var b = cwBones[i];
            string bName = b.Name ?? $"bone_{i}";
            var tr = new Vector3(b.Translation.X, b.Translation.Y, b.Translation.Z);
            bones[i] = new BoneInfo
            {
                Index = i,
                Name = bName,
                ParentIndex = b.ParentIndex,
                Tag = b.Tag,
                Translation = tr,
            };

            string lo = bName.ToLowerInvariant();
            if (lo.StartsWith("wheel_") || lo.StartsWith("door_") || lo.StartsWith("seat_") ||
                lo is "steeringwheel" or "bonnet" or "boot" or "bumper_f" or "bumper_r" or "exhaust")
            {
                anchors[lo] = tr;
            }
        }

        // If chosen _hi.yft missed any bone anchor present on baseYft, merge missing anchors from baseYft
        if (useHi && baseYft.Fragment?.Drawable?.Skeleton?.Bones?.Items != null)
        {
            foreach (var b in baseYft.Fragment.Drawable.Skeleton.Bones.Items)
            {
                string lo = (b.Name ?? "").ToLowerInvariant();
                if (!anchors.ContainsKey(lo) &&
                    (lo.StartsWith("wheel_") || lo.StartsWith("door_") || lo.StartsWith("seat_") ||
                     lo is "steeringwheel" or "bonnet" or "boot" or "bumper_f" or "bumper_r" or "exhaust"))
                {
                    anchors[lo] = new Vector3(b.Translation.X, b.Translation.Y, b.Translation.Z);
                }
            }
        }

        EnsureFourWheelAnchors(anchors, bones);

        // Extract Shader table from chosenYft
        var shaders = ExtractShaders(drawable);
        var baseShaders = useHi ? ExtractShaders(baseYft.Fragment.Drawable) : shaders;

        // 3-tier Wheel Drawable discovery:
        //  1) chosenYft PhysicsLOD1.Children
        //  2) baseYft PhysicsLOD1.Children (with shader remap if shader list differs)
        //  3) wheel_lf-skinned geometries inside DrawableModels.High
        DrawableBase? wheelDrawable = FindPhysicsWheelDrawable(chosenYft, cwBones);
        bool wheelFromBaseYft = false;
        if (wheelDrawable == null && useHi)
        {
            wheelDrawable = FindPhysicsWheelDrawable(baseYft, baseYft.Fragment.Drawable.Skeleton.Bones.Items);
            wheelFromBaseYft = wheelDrawable != null;
        }

        var wheelBoneIndexSet = new HashSet<int>();
        for (int i = 0; i < bones.Length; i++)
        {
            string bn = bones[i].Name.ToLowerInvariant();
            if (bn is "wheel_lf" or "wheel_rf" or "wheel_lr" or "wheel_rr" or
                      "wheelmesh_lf" or "wheelmesh_rf" or "wheelmesh_lr" or "wheelmesh_rr")
            {
                wheelBoneIndexSet.Add(i);
            }
        }
        // Also include descendants of wheel_* bones
        bool addedChild = true;
        while (addedChild)
        {
            addedChild = false;
            for (int i = 0; i < bones.Length; i++)
            {
                if (!wheelBoneIndexSet.Contains(i) && bones[i].ParentIndex >= 0 && wheelBoneIndexSet.Contains(bones[i].ParentIndex))
                {
                    wheelBoneIndexSet.Add(i);
                    addedChild = true;
                }
            }
        }

        int wheelLfBoneIdx = Array.FindIndex(bones, b => b.Name.Equals("wheel_lf", StringComparison.OrdinalIgnoreCase));
        if (wheelLfBoneIdx < 0)
            wheelLfBoneIdx = Array.FindIndex(bones, b => b.Name.Equals("wheelmesh_lf", StringComparison.OrdinalIgnoreCase));

        var bodyGeos = new List<ExtractedGeo>();
        var wheelGeos = new List<ExtractedGeo>();
        int geoCounter = 0;

        // Extract body geometries (separating out any wheel geometries baked directly onto wheel_* bones)
        foreach (var model in drawable.DrawableModels.High)
        {
            if (model?.Geometries == null) continue;
            foreach (var g in model.Geometries)
            {
                var eg = ExtractSingleGeometry(g, model.BoneIndex, bones, isExplicitWheel: false, $"g{geoCounter++:D3}");
                int wheelSkinnedVerts = 0;
                int wheelLfVerts = 0;
                foreach (var vx in eg.Vertices)
                {
                    if (wheelBoneIndexSet.Contains(vx.BoneIndex))
                        wheelSkinnedVerts++;
                    if (vx.BoneIndex == wheelLfBoneIdx)
                        wheelLfVerts++;
                }

                if (eg.Vertices.Length > 0 && wheelSkinnedVerts >= eg.Vertices.Length * 0.85)
                {
                    // Baked onto wheel bones — only adopt wheel_lf as wheel prototype if no PhysicsLOD wheel exists
                    if (wheelDrawable == null && wheelLfBoneIdx >= 0 && wheelLfVerts >= eg.Vertices.Length * 0.85)
                    {
                        Vector3 lfCenter = anchors["wheel_lf"];
                        var centered = new ExtractedVertex[eg.Vertices.Length];
                        Vector3 wMin = new(float.MaxValue), wMax = new(float.MinValue);
                        for (int k = 0; k < eg.Vertices.Length; k++)
                        {
                            Vector3 p = eg.Vertices[k].Position - lfCenter;
                            centered[k] = new ExtractedVertex(p, eg.Vertices[k].Normal, eg.Vertices[k].Uv, wheelLfBoneIdx);
                            wMin = Vector3.Min(wMin, p);
                            wMax = Vector3.Max(wMax, p);
                        }
                        eg.IsWheel = true;
                        eg.Vertices = centered;
                        eg.Min = wMin;
                        eg.Max = wMax;
                        wheelGeos.Add(eg);
                    }
                    continue;
                }

                bodyGeos.Add(eg);
            }
        }

        if (wheelDrawable?.DrawableModels?.High != null)
        {
            foreach (var model in wheelDrawable.DrawableModels.High)
            {
                if (model?.Geometries == null) continue;
                foreach (var g in model.Geometries)
                {
                    var wg = ExtractSingleGeometry(g, Math.Max(0, wheelLfBoneIdx), bones, isExplicitWheel: true, $"g{geoCounter++:D3}");
                    if (wheelFromBaseYft)
                    {
                        wg.ShaderId = MapShaderFromBaseToChosen(wg.ShaderId, baseShaders, shaders);
                    }
                    wheelGeos.Add(wg);
                }
            }
        }

        if (bodyGeos.Count == 0)
        {
            throw new UnsupportedModException(
                "لم يتم العثور على أي هندسة صالحة لهيكل السيارة داخل ملف YFT.",
                "0 body geometries extracted");
        }
        if (wheelGeos.Count == 0)
        {
            throw new UnsupportedModException(
                "لم يتم العثور على مجسم العجلات داخل ملف YFT الخاص بالمود.",
                "0 wheel geometries found in PhysicsLOD1 or wheel_lf bone");
        }

        Vector3 bodyMin = new(float.MaxValue), bodyMax = new(float.MinValue);
        int bodyVerts = 0, bodyTris = 0;
        foreach (var bg in bodyGeos)
        {
            bodyMin = Vector3.Min(bodyMin, bg.Min);
            bodyMax = Vector3.Max(bodyMax, bg.Max);
            bodyVerts += bg.Vertices.Length;
            bodyTris += bg.TriangleCount;
        }

        Vector3 wheelMin = new(float.MaxValue), wheelMax = new(float.MinValue);
        int wheelVerts = 0, wheelTris = 0;
        foreach (var wg in wheelGeos)
        {
            wheelMin = Vector3.Min(wheelMin, wg.Min);
            wheelMax = Vector3.Max(wheelMax, wg.Max);
            wheelVerts += wg.Vertices.Length;
            wheelTris += wg.TriangleCount;
        }

        float wheelRadCheck = (wheelMax.Z - wheelMin.Z) * 0.5f;
        if (!float.IsFinite(wheelRadCheck) || wheelRadCheck < 0.15f || wheelRadCheck > 0.95f)
        {
            throw new UnsupportedModException(
                $"أبعاد العجلة المكتشفة غير صالحة لسيارة ({wheelRadCheck:F2} متر).",
                $"Wheel radius {wheelRadCheck:F4}m outside [0.15..0.95]m");
        }

        var result = new ExtractedModData
        {
            SourceRpfPath = rpfPath,
            SourceRpfSha256 = sha256,
            SourceRpfBytes = fi.Length,
            ModelKey = modelKey,
            TxdName = txdName,
            MakeName = makeRaw,
            GameName = gameNameRaw,
            DisplayTitle = displayTitle,
            VehicleClass = vehicleClass,
            Layout = layout,
            HandlingId = handlingId,
            UsedHiYft = useHi,
            DefaultPaintRgb = [212, 218, 226],
            TotalRpfEntries = entries.Count,
            DiscoveredFiles = entries.Select(e => e.Path).Take(64).ToList(),
            Bones = bones,
            Anchors = anchors,
            Handling = handling,
            HandlingComOffset = comOffset,
            HandlingDriveGears = driveGears,
            Shaders = shaders,
            BodyGeos = bodyGeos,
            WheelGeos = wheelGeos,
            BodyMin = bodyMin,
            BodyMax = bodyMax,
            WheelMin = wheelMin,
            WheelMax = wheelMax,
            BodyVertices = bodyVerts,
            BodyTriangles = bodyTris,
            WheelVertices = wheelVerts,
            WheelTriangles = wheelTris,
        };

        // Collect merged textures across +hi.ytd, primary .ytd, and any <txdRelationships> parent .ytd inside the RPF
        var candidateYtdNames = new List<string>();
        if (useHi)
        {
            candidateYtdNames.Add(txdName + "+hi.ytd");
            candidateYtdNames.Add(txdName + "_hi.ytd");
            candidateYtdNames.Add(modelKey + "+hi.ytd");
            candidateYtdNames.Add(modelKey + "_hi.ytd");
        }
        candidateYtdNames.Add(txdName + ".ytd");
        candidateYtdNames.Add(modelKey + ".ytd");
        if (!useHi)
        {
            candidateYtdNames.Add(txdName + "+hi.ytd");
            candidateYtdNames.Add(modelKey + "+hi.ytd");
        }
        string curTxd = txdName;
        for (int depth = 0; depth < 4 && txdParents.TryGetValue(curTxd, out string? pTxd) && !string.IsNullOrWhiteSpace(pTxd); depth++)
        {
            candidateYtdNames.Add(pTxd.ToLowerInvariant() + ".ytd");
            curTxd = pTxd;
        }

        var mergedTextures = new List<Texture>();
        var seenTexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var loadedYtdPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string yName in candidateYtdNames)
        {
            var ye = entries.FirstOrDefault(e => e.NameLower == yName);
            if (ye == null || !loadedYtdPaths.Add(ye.Path)) continue;
            YtdFile? subYtd = ReferenceEquals(ye, ytdEntry) ? ytdFile : null;
            if (subYtd == null)
            {
                try { subYtd = RpfFile.GetFile<YtdFile>(ye); }
                catch { continue; }
            }
            var items = subYtd?.TextureDict?.Textures?.data_items;
            if (items == null) continue;
            foreach (var tx in items)
            {
                if (!string.IsNullOrWhiteSpace(tx?.Name) && seenTexNames.Add(tx.Name))
                    mergedTextures.Add(tx);
            }
        }

        result.Preview3D = BuildPreview3DModel(result, mergedTextures.Count);

        onProgress?.Invoke(PipelineStages.Make(
            4,
            $"اكتمل تحليل المجسم: {bodyTris:N0} مثلث للهيكل + {wheelTris:N0}×4 للعجلات، {bones.Length} عظمة، {shaders.Count} مادة.",
            1.0));

        // Stream YTD decoded RGBA textures one at a time to caller (Stage 6) so peak RAM stays minimal
        if (onDecodedTexture != null)
        {
            for (int i = 0; i < mergedTextures.Count; i++)
            {
                var tex = mergedTextures[i];
                byte[]? rgba = DecodeTextureToRgba8(tex);
                if (rgba != null)
                {
                    onDecodedTexture(tex, rgba);
                }
            }
        }

        return result;
    }

    private static int CountHighTriangles(YftFile yft)
    {
        var high = yft.Fragment?.Drawable?.DrawableModels?.High;
        if (high == null) return 0;
        int nt = 0;
        foreach (var m in high)
        {
            if (m?.Geometries == null) continue;
            foreach (var g in m.Geometries)
            {
                if (g?.IndexBuffer?.Indices == null || g.VertexData == null) continue;
                int nv = g.VertexData.VertexCount;
                var idx = g.IndexBuffer.Indices;
                if (idx.Length % 3 != 0 || idx.Any(x => x >= nv))
                    throw new UnsupportedModException("بيانات فهارس المثلثات في ملف YFT تالفة.", "Out-of-range triangle index in YFT");
                nt += idx.Length / 3;
            }
        }
        return nt;
    }

    private static List<GtaShaderInfo> ExtractShaders(DrawableBase d)
    {
        var listOut = new List<GtaShaderInfo>();
        var items = d.ShaderGroup?.Shaders?.data_items;
        if (items == null) return listOut;

        for (int sIdx = 0; sIdx < items.Length; sIdx++)
        {
            var shader = items[sIdx];
            var bindings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var vecParams = new Dictionary<string, float[]>(StringComparer.OrdinalIgnoreCase);
            var pList = shader.ParametersList;
            if (pList?.Parameters != null && pList.Hashes != null)
            {
                int n = Math.Min(pList.Parameters.Length, pList.Hashes.Length);
                for (int i = 0; i < n; i++)
                {
                    string key = pList.Hashes[i].ToString();
                    object? val = pList.Parameters[i].Data;
                    if (val is TextureBase tx && !string.IsNullOrWhiteSpace(tx.Name))
                    {
                        bindings[key] = tx.Name;
                    }
                    else if (val is SharpDX.Vector4 v4 && WantedVectorParams.Contains(key))
                    {
                        vecParams[key] = [v4.X, v4.Y, v4.Z, v4.W];
                    }
                }
            }

            uint nh = (uint)shader.Name;
            uint fh = (uint)shader.FileName;
            listOut.Add(new GtaShaderInfo
            {
                Id = sIdx,
                HashHex = nh.ToString("X8"),
                ShaderName = ResolveShaderHash(nh),
                FileName = ResolveShaderHash(fh),
                RenderBucket = shader.RenderBucket,
                Bindings = bindings,
                VectorParams = vecParams,
            });
        }
        return listOut;
    }

    private static int MapShaderFromBaseToChosen(int baseShaderId, List<GtaShaderInfo> baseShaders, List<GtaShaderInfo> chosenShaders)
    {
        if (baseShaderId < 0 || baseShaderId >= baseShaders.Count) return 0;
        var bs = baseShaders[baseShaderId];
        bs.Bindings.TryGetValue("diffusesampler", out string? bDiff);

        // Exact match on shaderName + diffuse sampler
        int exact = chosenShaders.FindIndex(cs =>
            cs.ShaderName.Equals(bs.ShaderName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(cs.Bindings.GetValueOrDefault("diffusesampler"), bDiff, StringComparison.OrdinalIgnoreCase));
        if (exact >= 0) return exact;

        // Append base wheel shader into chosenShaders so wheel keeps its exact textures!
        int newId = chosenShaders.Count;
        chosenShaders.Add(new GtaShaderInfo
        {
            Id = newId,
            HashHex = bs.HashHex,
            ShaderName = bs.ShaderName,
            FileName = bs.FileName,
            RenderBucket = bs.RenderBucket,
            Bindings = new Dictionary<string, string>(bs.Bindings, StringComparer.OrdinalIgnoreCase),
            VectorParams = new Dictionary<string, float[]>(bs.VectorParams, StringComparer.OrdinalIgnoreCase),
        });
        return newId;
    }

    private static DrawableBase? FindPhysicsWheelDrawable(YftFile yft, Bone[]? cwBones)
    {
        var children = yft.Fragment?.PhysicsLODGroup?.PhysicsLOD1?.Children?.data_items;
        if (children == null || children.Length == 0) return null;

        ushort wheelLfTag = 27922;
        var wheelTags = new HashSet<ushort> { 27922 };
        if (cwBones != null)
        {
            var lf = cwBones.FirstOrDefault(b => string.Equals(b.Name, "wheel_lf", StringComparison.OrdinalIgnoreCase))
                  ?? cwBones.FirstOrDefault(b => string.Equals(b.Name, "wheelmesh_lf", StringComparison.OrdinalIgnoreCase));
            if (lf != null) wheelLfTag = lf.Tag;
            foreach (var b in cwBones)
            {
                if (b.Name != null && b.Name.StartsWith("wheel", StringComparison.OrdinalIgnoreCase))
                    wheelTags.Add(b.Tag);
            }
        }

        var match = children.FirstOrDefault(c => c.BoneTag == wheelLfTag && c.Drawable1?.DrawableModels?.High != null)
                 ?? children.FirstOrDefault(c => c.BoneTag == 27922 && c.Drawable1?.DrawableModels?.High != null)
                 ?? children.FirstOrDefault(c => wheelTags.Contains(c.BoneTag) && c.Drawable1?.DrawableModels?.High != null);
        return match?.Drawable1;
    }

    private static ExtractedGeo ExtractSingleGeometry(
        DrawableGeometry g, int defaultBoneIdx, BoneInfo[] bones, bool isExplicitWheel, string geoId)
    {
        var v = g.VertexData;
        ushort[] indices = g.IndexBuffer.Indices;
        bool hasUv = (v.Info.Flags & 64) != 0;

        var verts = new ExtractedVertex[v.VertexCount];
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        Vector3 lo = new(float.MaxValue), hi = new(float.MinValue);

        for (int j = 0; j < v.VertexCount; j++)
        {
            var cp = v.GetVector3(j, 0);
            var cn = (v.Info.Flags & 8) != 0 ? v.GetVector3(j, 3) : new SharpDX.Vector3(0, 0, 1);
            var cuv = hasUv ? v.GetVector2(j, 6) : new SharpDX.Vector2(0, 0);

            int bi = defaultBoneIdx;
            if (!isExplicitWheel && (v.Info.Flags & 6) == 6)
            {
                var wgt = v.GetUByte4(j, 1);
                var ids = v.GetUByte4(j, 2);
                int maxW = wgt.R;
                bi = ids.R;
                if (wgt.G > maxW) { maxW = wgt.G; bi = ids.G; }
                if (wgt.B > maxW) { maxW = wgt.B; bi = ids.B; }
                if (wgt.A > maxW) { bi = ids.A; }
                if (g.BoneIds != null && g.BoneIds.Length > 0 && bi >= 0 && bi < g.BoneIds.Length)
                    bi = g.BoneIds[bi];
            }
            if (bi < 0 || bi >= bones.Length) bi = 0;

            string bName = bones[bi].Name;
            counts[bName] = counts.GetValueOrDefault(bName) + 1;

            var pos = new Vector3(cp.X, cp.Y, cp.Z);
            var norm = new Vector3(cn.X, cn.Y, cn.Z);
            var uv = new Vector2(
                float.IsFinite(cuv.X) ? cuv.X : 0f,
                float.IsFinite(cuv.Y) ? cuv.Y : 0f);

            if (!float.IsFinite(pos.X + pos.Y + pos.Z) || pos.Length() > 25f)
            {
                throw new UnsupportedModException(
                    "إحداثيات رؤوس المجسم ثلاثي الأبعاد تالفة أو خارج نطاق أبعاد السيارات.",
                    $"Non-finite or out-of-bounds vertex in {geoId}: {pos}");
            }

            lo = Vector3.Min(lo, pos);
            hi = Vector3.Max(hi, pos);
            verts[j] = new ExtractedVertex(pos, norm, uv, bi);
        }

        return new ExtractedGeo
        {
            Id = geoId,
            IsWheel = isExplicitWheel,
            ShaderId = (int)g.ShaderID,
            Vertices = verts,
            Indices = indices.ToArray(),
            Min = lo,
            Max = hi,
            BoneVertexCounts = counts,
        };
    }

    private static void EnsureFourWheelAnchors(Dictionary<string, Vector3> anchors, BoneInfo[] bones)
    {
        // Symmetric fallback if one side exists
        if (!anchors.ContainsKey("wheel_rf") && anchors.TryGetValue("wheel_lf", out var lf0))
            anchors["wheel_rf"] = new Vector3(-lf0.X, lf0.Y, lf0.Z);
        if (!anchors.ContainsKey("wheel_lf") && anchors.TryGetValue("wheel_rf", out var rf0))
            anchors["wheel_lf"] = new Vector3(-rf0.X, rf0.Y, rf0.Z);
        if (!anchors.ContainsKey("wheel_rr") && anchors.TryGetValue("wheel_lr", out var lr0))
            anchors["wheel_rr"] = new Vector3(-lr0.X, lr0.Y, lr0.Z);
        if (!anchors.ContainsKey("wheel_lr") && anchors.TryGetValue("wheel_rr", out var rr0))
            anchors["wheel_lr"] = new Vector3(-rr0.X, rr0.Y, rr0.Z);

        string[] req = ["wheel_lf", "wheel_rf", "wheel_lr", "wheel_rr"];
        int present = req.Count(anchors.ContainsKey);
        if (present < 4)
        {
            int anyWheelBones = bones.Count(b => b.Name.StartsWith("wheel", StringComparison.OrdinalIgnoreCase));
            throw new UnsupportedModException(
                $"هذا المود لا يحتوي على محاور العجلات الأربع القياسية للسيارة (تم العثور على {anyWheelBones} عظمة عجلة). المركبات ثنائية/ثلاثية العجلات غير مدعومة.",
                $"Missing required 4-wheel anchors: found [{string.Join(", ", anchors.Keys.Where(k => k.StartsWith("wheel")))}]");
        }

        float wb = 0.5f * (anchors["wheel_lf"].Y + anchors["wheel_rf"].Y)
                 - 0.5f * (anchors["wheel_lr"].Y + anchors["wheel_rr"].Y);
        float track = MathF.Abs(anchors["wheel_lf"].X) + MathF.Abs(anchors["wheel_rf"].X);
        if (!float.IsFinite(wb) || wb < 1.3f || wb > 7.0f || !float.IsFinite(track) || track < 0.8f || track > 3.5f)
        {
            throw new UnsupportedModException(
                $"أبعاد قاعدة العجلات ({wb:F2}m) أو عرض المحور ({track:F2}m) خارج نطاق السيارات المدعومة في Mafia II.",
                $"Wheelbase={wb:F3}m, Track={track:F3}m");
        }
    }

    // ---------- Hardware-friendly 3D Preview Mesh Builder (Body + 4 Positioned Wheels) ----------

    private static PreviewSurfaceKind ClassifyPreviewSurface(GtaShaderInfo? sh, bool isWheel, float geoRadius, float wheelRadius)
    {
        if (isWheel)
            return geoRadius > wheelRadius * 0.91f ? PreviewSurfaceKind.WheelTire : PreviewSurfaceKind.WheelRim;
        if (sh == null)
            return PreviewSurfaceKind.DarkTrim;

        string n = sh.ShaderName.ToLowerInvariant();
        sh.Bindings.TryGetValue("diffusesampler", out string? diff);
        string dl = (diff ?? "").ToLowerInvariant();

        if (n.StartsWith("vehicle_paint"))
            return PreviewSurfaceKind.Paint;
        if (n.StartsWith("vehicle_vehglass") || dl.Contains("glass") || dl.Contains("window") || dl.Contains("ventanas"))
            return PreviewSurfaceKind.Glass;
        if (n.StartsWith("vehicle_lightsemissive") || n.StartsWith("vehicle_lights") || n.StartsWith("vehicle_dash_emissive"))
            return PreviewSurfaceKind.LightEmissive;
        if (n.StartsWith("vehicle_chrome") || dl.Contains("chrome") || dl.Contains("silver") || dl.Contains("metall"))
            return PreviewSurfaceKind.Chrome;
        if (n.StartsWith("vehicle_interior") || dl.Contains("leather") || dl.Contains("seat") || dl.Contains("dash"))
            return PreviewSurfaceKind.Interior;
        return PreviewSurfaceKind.DarkTrim;
    }

    private static Preview3DModel BuildPreview3DModel(ExtractedModData data, int texCount)
    {
        // Keep exterior visual surfaces (Paint, Glass, Chrome, Lights, Rims, Tires) 100% watertight (step=1)
        // so the 3D preview never has Swiss-cheese triangle holes; only thin out hidden Interior/DarkTrim on ultra-heavy (>350k tri) mods.
        int totalInputTris = data.BodyTriangles + 4 * data.WheelTriangles;
        int heavyInteriorStep = totalInputTris > 380_000 ? Math.Max(1, totalInputTris / 260_000) : 1;

        var builders = new Dictionary<PreviewSurfaceKind, (List<float> Pos, List<float> Norm, List<int> Idx)>();
        float wheelRad = (data.WheelMax.Z - data.WheelMin.Z) * 0.5f;

        void AddGeoInstance(ExtractedGeo g, PreviewSurfaceKind kind, Vector3 offset, bool flipRightSide, int step)
        {
            if (!builders.TryGetValue(kind, out var b))
            {
                b = (new List<float>(4096), new List<float>(4096), new List<int>(4096));
                builders[kind] = b;
            }

            var localMap = new Dictionary<int, int>();
            int nTris = g.TriangleCount;
            int effStep = (kind is PreviewSurfaceKind.Interior && nTris > 8000) ? step : 1;

            for (int t = 0; t < nTris; t += effStep)
            {
                int i0 = g.Indices[t * 3];
                int i1 = g.Indices[t * 3 + 1];
                int i2 = g.Indices[t * 3 + 2];

                int m0 = MapVert(i0);
                int m1 = MapVert(i1);
                int m2 = MapVert(i2);
                if (flipRightSide)
                {
                    b.Idx.Add(m0);
                    b.Idx.Add(m2);
                    b.Idx.Add(m1);
                }
                else
                {
                    b.Idx.Add(m0);
                    b.Idx.Add(m1);
                    b.Idx.Add(m2);
                }
            }

            int MapVert(int srcIdx)
            {
                if (localMap.TryGetValue(srcIdx, out int existing))
                    return existing;
                int next = b.Pos.Count / 3;
                var vx = g.Vertices[srcIdx];
                Vector3 p = vx.Position;
                Vector3 n = vx.Normal.LengthSquared() > 1e-8f ? Vector3.Normalize(vx.Normal) : Vector3.UnitZ;
                if (flipRightSide)
                {
                    p = new Vector3(-p.X, -p.Y, p.Z);
                    n = new Vector3(-n.X, -n.Y, n.Z);
                }
                p += offset;
                b.Pos.Add(p.X); b.Pos.Add(p.Y); b.Pos.Add(p.Z);
                b.Norm.Add(n.X); b.Norm.Add(n.Y); b.Norm.Add(n.Z);
                localMap[srcIdx] = next;
                return next;
            }
        }

        foreach (var bg in data.BodyGeos)
        {
            GtaShaderInfo? sh = bg.ShaderId >= 0 && bg.ShaderId < data.Shaders.Count ? data.Shaders[bg.ShaderId] : null;
            var kind = ClassifyPreviewSurface(sh, isWheel: false, 0f, wheelRad);
            AddGeoInstance(bg, kind, Vector3.Zero, flipRightSide: false, heavyInteriorStep);
        }

        (string AnchorName, bool RightSide)[] wheelPlacements =
        [
            ("wheel_lf", false),
            ("wheel_rf", true),
            ("wheel_lr", false),
            ("wheel_rr", true),
        ];

        foreach (var wp in wheelPlacements)
        {
            if (!data.Anchors.TryGetValue(wp.AnchorName, out Vector3 wAnchor)) continue;
            foreach (var wg in data.WheelGeos)
            {
                float gRad = (wg.Max.Z - wg.Min.Z) * 0.5f;
                var kind = ClassifyPreviewSurface(null, isWheel: true, gRad, wheelRad);
                AddGeoInstance(wg, kind, wAnchor, wp.RightSide, 1);
            }
        }

        Vector3 fullMin = Vector3.Min(data.BodyMin, data.Anchors["wheel_lr"] - new Vector3(0.15f, wheelRad, wheelRad));
        Vector3 fullMax = Vector3.Max(data.BodyMax, data.Anchors["wheel_rf"] + new Vector3(0.15f, wheelRad, wheelRad));
        Vector3 size = fullMax - fullMin;

        var model = new Preview3DModel
        {
            Title = data.DisplayTitle,
            PaintRgb = data.DefaultPaintRgb.ToArray(),
            SourceBodyTriangles = data.BodyTriangles,
            SourceWheelTriangles = data.WheelTriangles * 4,
            SourceTextures = texCount,
            WidthMeters = MathF.Round(MathF.Max(0.1f, size.X), 2),
            LengthMeters = MathF.Round(MathF.Max(0.1f, size.Y), 2),
            HeightMeters = MathF.Round(MathF.Max(0.1f, size.Z), 2),
        };

        // Order opaque submeshes first, glass last for proper WPF Viewport3D transparency rendering!
        foreach (var kv in builders.OrderBy(k => k.Key == PreviewSurfaceKind.Glass ? 1 : 0))
        {
            if (kv.Value.Idx.Count == 0) continue;
            model.Submeshes.Add(new PreviewSubmesh
            {
                Kind = kv.Key,
                Positions = kv.Value.Pos.ToArray(),
                Normals = kv.Value.Norm.ToArray(),
                Indices = kv.Value.Idx.ToArray(),
            });
        }

        return model;
    }
}
