#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.RegularExpressions;
using CodeWalker.GameFiles;
using Illusion.Assets.Textures;
using Illusion.Formats.Archive;
using Illusion.Formats.Materials;
using Illusion.Formats.Materials.Versions;
using Illusion.Formats.Prefab;

namespace AstraConverter.Engine;

public sealed class BuiltMaterialRecord
{
    public int ShaderId { get; set; }
    public string Name { get; set; } = "";
    public ulong Hash { get; set; }
    public byte Unk3 { get; set; }
    public ulong VehicleShaderId { get; set; }
    public string Family { get; set; } = "";
    public bool IsPaintPrimary { get; set; }
    public bool IsPaintSecondary { get; set; }
    public bool IsGlass { get; set; }
    public bool IsInnerGlass { get; set; }
    public bool IsAlphaNonGlass { get; set; }
    public bool IsOverlay { get; set; }
    public bool IsWheel { get; set; }
    public Dictionary<string, string> Samplers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class MaterialBuildOutput
{
    public Dictionary<int, BuiltMaterialRecord> BodyMaterials { get; } = new();
    public Dictionary<int, BuiltMaterialRecord> WheelMaterials { get; } = new();
    public List<ulong> DynamicPaintHashes { get; } = [];
    public HashSet<ulong> GlassHashes { get; } = [];
    public HashSet<string> NeededBodyTextures { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> NeededWheelTextures { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<Material_v57> CreatedMaterials { get; } = [];
}

public static class TextureAndMaterialConverter
{
    public const ulong ShaderIdPaint0 = 3338375575916975573UL;
    public const ulong ShaderIdPaint1 = 5814833773840382613UL;
    public const ulong ShaderIdUniversal = 8262983351337115690UL;
    public const ulong ShaderIdGlass = 2555366372492586584UL;
    public const ulong ShaderIdEmissive = 7675355241575115504UL;

    // Verified Unk3=0 native wheel shader hash & flags from Sport9/Sport10
    public const uint NativeWheelShaderHashUnk0 = 1624361135U;
    public const uint NativeWheelTireFlags = 6295552U;
    public const uint NativeOpaqueFlags = 31461376U;

    private static readonly HashSet<string> VanillaSharedTextures = new(StringComparer.OrdinalIgnoreCase)
    {
        "mafiaenv_car.dds", "UnivNormal.dds", "UnivKastle.dds", "UnivChrom.dds",
        "UnivAlfa.dds", "Crash_Plates.dds", "wheel_r.dds"
    };

    private static int SnapPow2(int dim, int maxDim)
    {
        if (dim <= 4) return 4;
        int clamped = Math.Min(dim, maxDim);
        int up = (int)BitOperations.RoundUpToPowerOf2((uint)clamped);
        if (up == clamped) return Math.Min(clamped, maxDim);
        int down = up >> 1;
        if (down >= 4 && clamped <= (int)Math.Round(down * 1.16))
            return Math.Min(down, maxDim);
        return Math.Min(up, maxDim);
    }

    private static byte[] ResizeRgba(byte[] rgba, int width, int height, int maxDim, out int outW, out int outH)
    {
        outW = SnapPow2(width, maxDim);
        outH = SnapPow2(height, maxDim);
        if (outW == width && outH == height) return rgba;

        var dst = new byte[outW * outH * 4];
        for (int y = 0; y < outH; y++)
        {
            double v = Math.Clamp((y + 0.5) * height / outH - 0.5, 0, height - 1);
            int j = (int)v, k = Math.Min(j + 1, height - 1);
            v -= j;
            for (int x = 0; x < outW; x++)
            {
                double u = Math.Clamp((x + 0.5) * width / outW - 0.5, 0, width - 1);
                int i = (int)u, l = Math.Min(i + 1, width - 1);
                u -= i;
                int dOff = (y * outW + x) * 4;
                int p00 = (j * width + i) * 4, p10 = (j * width + l) * 4;
                int p01 = (k * width + i) * 4, p11 = (k * width + l) * 4;
                for (int c = 0; c < 4; c++)
                {
                    dst[dOff + c] = (byte)Math.Round(
                        ((1 - u) * rgba[p00 + c] + u * rgba[p10 + c]) * (1 - v) +
                        ((1 - u) * rgba[p01 + c] + u * rgba[p11 + c]) * v);
                }
            }
        }
        return dst;
    }

    public static void EncodeDdsPair(byte[] rgba, int width, int height, string outDdsPath, bool keepAlpha, int maxDim = 2048)
    {
        byte[] resized = ResizeRgba(rgba, width, height, maxDim, out int w, out int h);
        var pair = DdsEncoder.Encode(resized, w, h, keepAlpha);
        File.WriteAllBytes(outDdsPath, pair.Texture);
        string topPath = outDdsPath + ".top";
        if (pair.TopLevel != null)
            File.WriteAllBytes(topPath, pair.TopLevel);
        else if (File.Exists(topPath))
            File.Delete(topPath);
    }

    private static byte[] MakeDxt5nm(byte[] rgba, double boost = 1.0)
    {
        var dst = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            double nx = (rgba[i] - 127.5) * boost;
            double ny = (rgba[i + 1] - 127.5) * boost;
            byte bx = (byte)Math.Clamp((int)Math.Round(127.5 + nx), 0, 255);
            byte by = (byte)Math.Clamp((int)Math.Round(127.5 + ny), 0, 255);
            dst[i] = 255;
            dst[i + 1] = by;
            dst[i + 2] = 255;
            dst[i + 3] = bx;
        }
        return dst;
    }

    private static byte[] MakeGraySpec(byte[] rgba, bool metallicBoost)
    {
        var dst = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            int r = rgba[i], g = rgba[i + 1], b = rgba[i + 2];
            int lum = metallicBoost
                ? Math.Max(r, (int)Math.Round(0.5 * r + 0.5 * g))
                : (int)Math.Round(0.65 * r + 0.30 * g + 0.05 * b);
            byte v = (byte)Math.Clamp(lum, 12, 255);
            dst[i] = v; dst[i + 1] = v; dst[i + 2] = v; dst[i + 3] = 255;
        }
        return dst;
    }

    private static byte[] MakeChromeAlbedo(byte[] rgba, double meanLum)
    {
        var dst = new byte[rgba.Length];
        if (meanLum < 35.0)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                dst[i] = (byte)Math.Clamp(45 + rgba[i] / 2, 0, 255);
                dst[i + 1] = (byte)Math.Clamp(48 + rgba[i + 1] / 2, 0, 255);
                dst[i + 2] = (byte)Math.Clamp(52 + rgba[i + 2] / 2, 0, 255);
                dst[i + 3] = 255;
            }
        }
        else
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                dst[i] = (byte)Math.Clamp((int)Math.Round(rgba[i] * 0.95 + 26), 0, 255);
                dst[i + 1] = (byte)Math.Clamp((int)Math.Round(rgba[i + 1] * 0.96 + 27), 0, 255);
                dst[i + 2] = (byte)Math.Clamp((int)Math.Round(rgba[i + 2] * 0.98 + 28), 0, 255);
                dst[i + 3] = 255;
            }
        }
        return dst;
    }

    private static byte[] MakeLiftedTrim(byte[] rgba, byte floorR, byte floorG, byte floorB, double gain = 0.90)
    {
        var dst = new byte[rgba.Length];
        for (int i = 0; i < rgba.Length; i += 4)
        {
            dst[i] = (byte)Math.Clamp((int)Math.Round(floorR + rgba[i] * gain), 0, 255);
            dst[i + 1] = (byte)Math.Clamp((int)Math.Round(floorG + rgba[i + 1] * gain), 0, 255);
            dst[i + 2] = (byte)Math.Clamp((int)Math.Round(floorB + rgba[i + 2] * gain), 0, 255);
            dst[i + 3] = 255;
        }
        return dst;
    }

    private static byte[] MakeAutomotiveGlass(byte[] rgba, double meanR, double meanG, double meanB, double meanA)
    {
        var dst = new byte[rgba.Length];
        double meanLum = 0.299 * meanR + 0.587 * meanG + 0.114 * meanB;
        bool isColoredLens = (meanR > meanG * 1.8 + 15.0) || (meanB > meanR * 1.8 + 15.0) || (meanG > meanB * 1.8 + 15.0);

        if (isColoredLens)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                dst[i] = (byte)Math.Clamp((int)Math.Round(rgba[i] * 1.30 + 10), 0, 255);
                dst[i + 1] = (byte)Math.Clamp((int)Math.Round(rgba[i + 1] * 1.20 + 12), 0, 255);
                dst[i + 2] = (byte)Math.Clamp((int)Math.Round(rgba[i + 2] * 1.20 + 12), 0, 255);
                dst[i + 3] = (byte)Math.Clamp((int)Math.Round(rgba[i + 3] * 0.90), 55, 155);
            }
        }
        else if (meanLum < 12.0 && meanA <= 100.0)
        {
            byte aOut = (byte)Math.Clamp((int)Math.Round(meanA * 0.85), 45, 80);
            for (int i = 0; i < rgba.Length; i += 4)
            {
                dst[i] = 200; dst[i + 1] = 210; dst[i + 2] = 220; dst[i + 3] = aOut;
            }
        }
        else if (meanLum < 20.0 && meanA > 160.0)
        {
            byte aOut = meanA >= 250.0 ? (byte)85 : (byte)95;
            for (int i = 0; i < rgba.Length; i += 4)
            {
                dst[i] = 28; dst[i + 1] = 36; dst[i + 2] = 42; dst[i + 3] = aOut;
            }
        }
        else
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                dst[i] = (byte)Math.Clamp(rgba[i] + 22, 0, 255);
                dst[i + 1] = (byte)Math.Clamp(rgba[i + 1] + 28, 0, 255);
                dst[i + 2] = (byte)Math.Clamp(rgba[i + 2] + 32, 0, 255);
                dst[i + 3] = (byte)Math.Clamp((int)Math.Round(rgba[i + 3] * 0.78), 40, 145);
            }
        }
        return dst;
    }

    private static byte[] MakeSolid(int w, int h, byte r, byte g, byte b, byte a = 255)
    {
        var buf = new byte[w * h * 4];
        for (int i = 0; i < buf.Length; i += 4)
        {
            buf[i] = r; buf[i + 1] = g; buf[i + 2] = b; buf[i + 3] = a;
        }
        return buf;
    }

    private static byte[] MakeDialsFallback(int w, int h)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double nx = (x + 0.5) / w, ny = (y + 0.5) / h;
                double d1 = Math.Sqrt(Math.Pow((nx - 0.30) * 2.0, 2) + Math.Pow(ny - 0.50, 2));
                double d2 = Math.Sqrt(Math.Pow((nx - 0.70) * 2.0, 2) + Math.Pow(ny - 0.50, 2));
                double d = Math.Min(d1, d2);
                byte r = 18, g = 22, b = 28;
                if (d > 0.32 && d < 0.38) { r = 175; g = 215; b = 245; }
                else if (d < 0.05) { r = 220; g = 60; b = 50; }
                else if (d < 0.32) { r = 24; g = 30; b = 38; }
                int o = (y * w + x) * 4;
                buf[o] = r; buf[o + 1] = g; buf[o + 2] = b; buf[o + 3] = 255;
            }
        }
        return buf;
    }

    private static byte[] MakePlateFallback(int w, int h)
    {
        var buf = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double nx = (x + 0.5) / w, ny = (y + 0.5) / h;
                bool outerBorder = nx < 0.03 || nx > 0.97 || ny < 0.06 || ny > 0.94;
                bool innerStripe = ny > 0.10 && ny < 0.22 && nx > 0.06 && nx < 0.94;
                double dx1 = (nx - 0.22) * 2.0, dx2 = (nx - 0.78) * 2.0, dy = ny - 0.16;
                bool rivet = Math.Sqrt(dx1 * dx1 + dy * dy) < 0.045 || Math.Sqrt(dx2 * dx2 + dy * dy) < 0.045;
                byte r = 216, g = 212, b = 200;
                if (outerBorder) { r = 42; g = 46; b = 52; }
                else if (rivet) { r = 90; g = 94; b = 100; }
                else if (innerStripe) { r = 44; g = 74; b = 128; }
                int o = (y * w + x) * 4;
                buf[o] = r; buf[o + 1] = g; buf[o + 2] = b; buf[o + 3] = 255;
            }
        }
        return buf;
    }

    /// <summary>
    /// Procedural 3D tire tread &amp; sidewall fallback for mods that reference GTA V's external
    /// vehicle_generic_tyrewallblack / vehicle_generic_tyrewall_normal without packing them in YTD.
    /// </summary>
    private static (byte[] Albedo, byte[] Dxt5nm, byte[] Spec) MakeProceduralTireSet(int w, int h)
    {
        var alb = new byte[w * h * 4];
        var nrm = new byte[w * h * 4];
        var spc = new byte[w * h * 4];

        for (int y = 0; y < h; y++)
        {
            double ny = (double)y / h;
            for (int x = 0; x < w; x++)
            {
                double nx = (double)x / w;
                // Circumferential grooves + angled tread blocks
                bool groove = (Math.Abs(nx - 0.22) < 0.025) || (Math.Abs(nx - 0.50) < 0.03) || (Math.Abs(nx - 0.78) < 0.025);
                double blockPhase = ((ny * 28.0) + (nx < 0.5 ? nx * 3.0 : (1.0 - nx) * 3.0)) % 1.0;
                bool sipe = blockPhase < 0.14;

                byte baseVal = (groove || sipe) ? (byte)20 : (byte)36;
                double dx = groove ? (nx < 0.5 ? -36.0 : 36.0) : 0.0;
                double dy = sipe ? -42.0 : 10.0;

                int o = (y * w + x) * 4;
                alb[o] = baseVal; alb[o + 1] = baseVal; alb[o + 2] = (byte)(baseVal + 2); alb[o + 3] = 255;

                nrm[o] = 255;
                nrm[o + 1] = (byte)Math.Clamp((int)Math.Round(128.0 + dy), 0, 255);
                nrm[o + 2] = 255;
                nrm[o + 3] = (byte)Math.Clamp((int)Math.Round(128.0 + dx), 0, 255);

                byte sv = (groove || sipe) ? (byte)18 : (byte)46;
                spc[o] = sv; spc[o + 1] = sv; spc[o + 2] = sv; spc[o + 3] = 255;
            }
        }
        return (alb, nrm, spc);
    }

    private static bool IsBlankNormalName(string? n)
    {
        if (string.IsNullOrWhiteSpace(n)) return true;
        string lo = n.ToLowerInvariant();
        return lo.Contains("blank_normal") || lo.Contains("flat_normal") || lo.Contains("default_normal")
            || lo is "no_bump" or "nobump" || lo.Contains("null_normal") || lo.Contains("empty_normal");
    }

    private static bool IsGlassTexName(string? n)
    {
        if (string.IsNullOrWhiteSpace(n)) return false;
        string lo = n.ToLowerInvariant();
        return lo.Contains("glass") || lo.Contains("ventanas") || lo.Contains("window");
    }

    private static bool IsSmallPlaceholderSpec(string? n) =>
        string.IsNullOrWhiteSpace(n) || n.Contains("smallspecmap", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Creates a stateful streaming texture encoder driven strictly by shader roles and measured pixel properties.
    /// </summary>
    public static (Action<Texture, byte[]> OnTexture, Func<ExtractedModData, TextureBundleManifest> FinalizeBundle)
        CreateStreamingEncoder(string ddsDir, string prefix, byte[] paintRgb, Action<StageProgress>? onProgress)
    {
        Directory.CreateDirectory(ddsDir);
        var rawQueue = new List<(string Name, string Format, int W, int H, byte[] Rgba)>();

        void OnTexture(Texture t, byte[] rgba)
        {
            rawQueue.Add((t.Name ?? $"tex_{rawQueue.Count}", t.Format.ToString(), t.Width, t.Height, rgba));
        }

        TextureBundleManifest FinalizeBundle(ExtractedModData mod)
        {
            onProgress?.Invoke(PipelineStages.Make(6, $"تحويل وضغط {rawQueue.Count} خامة إلى صيغة Mafia II DDS + Mipmaps...", 0.1));

            var wheelShaderIds = new HashSet<int>(mod.WheelGeos.Select(g => g.ShaderId));
            var bodyShaderIds = new HashSet<int>(mod.BodyGeos.Select(g => g.ShaderId));

            var needDiffuse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needAlphaDiffuse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needBadgeAlpha = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needPaintLivery = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needChrome = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needTrimLift = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needWheelDiffuse = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needWheelAny = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needGlass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needNormal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needTireNormal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needSpec = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var needSpecMetal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var s in mod.Shaders)
            {
                bool isWheelShader = wheelShaderIds.Contains(s.Id);
                string sh = s.ShaderName.ToLowerInvariant();
                s.Bindings.TryGetValue("diffusesampler", out string? diff);
                s.Bindings.TryGetValue("bumpsampler", out string? bump);
                s.Bindings.TryGetValue("detailsampler", out string? det);
                s.Bindings.TryGetValue("specsampler", out string? spec);
                s.Bindings.TryGetValue("platebgsampler", out string? plateBg);
                s.Bindings.TryGetValue("platebgbumpsampler", out string? plateBump);

                string? activeBump = !string.IsNullOrWhiteSpace(bump) ? bump : det;
                if (!IsBlankNormalName(plateBump)) needNormal.Add(plateBump!);
                if (!IsBlankNormalName(activeBump))
                {
                    needNormal.Add(activeBump!);
                    if (isWheelShader || sh.StartsWith("vehicle_tire"))
                    {
                        needTireNormal.Add(activeBump!);
                        needWheelAny.Add(activeBump!);
                    }
                }

                if (!IsSmallPlaceholderSpec(spec))
                {
                    needSpec.Add(spec!);
                    if (isWheelShader) needWheelAny.Add(spec!);
                    if (sh.StartsWith("vehicle_chrome") || sh.StartsWith("vehicle_tire") ||
                        sh.StartsWith("vehicle_mesh") || sh == "spec" ||
                        sh.StartsWith("vehicle_detail") || sh.StartsWith("vehicle_badges"))
                    {
                        needSpecMetal.Add(spec!);
                    }
                }

                if (isWheelShader && !string.IsNullOrWhiteSpace(diff))
                    needWheelAny.Add(diff);

                if (sh.StartsWith("vehicle_paint"))
                {
                    if (!string.IsNullOrWhiteSpace(diff) && !IsSmallPlaceholderSpec(diff))
                    {
                        needPaintLivery.Add(diff);
                        needDiffuse.Add(diff);
                        needTrimLift.Add(diff);
                    }
                    continue;
                }
                if (sh.StartsWith("vehicle_licenseplate"))
                {
                    if (!string.IsNullOrWhiteSpace(plateBg)) needDiffuse.Add(plateBg);
                    continue;
                }
                if (sh.StartsWith("vehicle_badges") || sh.StartsWith("vehicle_decal"))
                {
                    if (!string.IsNullOrWhiteSpace(diff))
                    {
                        needDiffuse.Add(diff);
                        needBadgeAlpha.Add(diff);
                        needTrimLift.Add(diff);
                    }
                    continue;
                }
                if (sh.StartsWith("vehicle_vehglass") || IsGlassTexName(diff))
                {
                    if (!string.IsNullOrWhiteSpace(diff)) needGlass.Add(diff);
                    continue;
                }
                if (sh.StartsWith("vehicle_tire") || isWheelShader)
                {
                    if (!string.IsNullOrWhiteSpace(diff))
                    {
                        needWheelDiffuse.Add(diff);
                        needDiffuse.Add(diff);
                        needTrimLift.Add(diff);
                    }
                    continue;
                }
                if (sh.StartsWith("vehicle_lightsemissive") || sh.StartsWith("vehicle_dash_emissive"))
                {
                    if (!string.IsNullOrWhiteSpace(diff))
                    {
                        needDiffuse.Add(diff);
                        needAlphaDiffuse.Add(diff);
                    }
                    continue;
                }
                if (sh.StartsWith("vehicle_chrome"))
                {
                    if (!string.IsNullOrWhiteSpace(diff)) needChrome.Add(diff);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(diff))
                {
                    needDiffuse.Add(diff);
                    needTrimLift.Add(diff);
                    if (sh.StartsWith("vehicle_mesh") || sh == "spec" || sh.StartsWith("vehicle_detail"))
                        needChrome.Add(diff);
                }
            }

            var manifest = new TextureBundleManifest
            {
                Prefix = prefix,
                PaintRgb = paintRgb.ToArray(),
                SourceTextureCount = rawQueue.Count,
            };

            int encodedFiles = 0;
            for (int idx = 0; idx < rawQueue.Count; idx++)
            {
                var item = rawQueue[idx];
                string tid = $"{prefix}t{idx:D2}";
                byte[] rgba = item.Rgba;
                int w = item.W, h = item.H;
                int n = w * h;
                // Cap wheel textures in shared cars_universal.sds at 1024x1024 (Sport10 optimization!)
                int maxDim = needWheelAny.Contains(item.Name) ? 1024 : 2048;

                long sr = 0, sg = 0, sb = 0, sa = 0;
                byte minR = 255, minG = 255, minB = 255, maxR = 0, maxG = 0, maxB = 0, minA = 255;
                for (int p = 0; p < rgba.Length; p += 4)
                {
                    byte r = rgba[p], g = rgba[p + 1], b = rgba[p + 2], a = rgba[p + 3];
                    sr += r; sg += g; sb += b; sa += a;
                    if (r < minR) minR = r; if (g < minG) minG = g; if (b < minB) minB = b;
                    if (r > maxR) maxR = r; if (g > maxG) maxG = g; if (b > maxB) maxB = b;
                    if (a < minA) minA = a;
                }

                double mr = (double)sr / n, mg = (double)sg / n, mb = (double)sb / n, ma = (double)sa / n;
                double meanLum = 0.299 * mr + 0.587 * mg + 0.114 * mb;
                double maxLum = 0.299 * maxR + 0.587 * maxG + 0.114 * maxB;
                double minLum = 0.299 * minR + 0.587 * minG + 0.114 * minB;
                double spread = maxLum - minLum;
                bool isFlatNeutral = spread <= 12.0 && Math.Max(Math.Abs(mr - mg), Math.Abs(mg - mb)) <= 10.0;
                string lo = item.Name.ToLowerInvariant();

                var variants = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                void Emit(string role, string stem, byte[] pix, bool keepAlpha)
                {
                    string fn = stem + ".dds";
                    EncodeDdsPair(pix, w, h, Path.Combine(ddsDir, fn), keepAlpha, maxDim);
                    variants[role] = fn;
                    encodedFiles++;
                }

                if (needDiffuse.Contains(item.Name) || item.Format == "D3DFMT_A8")
                {
                    bool keepA = (needAlphaDiffuse.Contains(item.Name) && ma < 245.0)
                              || (needBadgeAlpha.Contains(item.Name) && (ma < 252.0 || minA < 220));
                    Emit("diffuse", tid, rgba, keepA);
                }
                if (needPaintLivery.Contains(item.Name) && (w > 16 || h > 16) && spread > 12.0)
                {
                    Emit("livery", tid + "_lv", rgba, ma < 245.0);
                }

                bool looksChrome = (isFlatNeutral && meanLum <= 98.0 && !lo.Contains("plastic") && !lo.Contains("dark") && !lo.Contains("leather") && !lo.Contains("carp"))
                                || (isFlatNeutral && meanLum is >= 75.0 and <= 140.0)
                                || lo.Contains("chrome") || lo.Contains("metall") || lo.Contains("silver") || lo.Contains("alumin") || lo.Contains("steel");
                if (needChrome.Contains(item.Name) && looksChrome)
                {
                    Emit("chrome", tid + "_ch", MakeChromeAlbedo(rgba, meanLum), false);
                }

                if (needWheelDiffuse.Contains(item.Name) && (meanLum >= 65.0 || spread >= 90.0) &&
                    !lo.Contains("brake") && !lo.Contains("disc") && !lo.Contains("rotor") &&
                    !lo.Contains("tyre") && !lo.Contains("tire") && !lo.Contains("black"))
                {
                    Emit("alloy", tid + "_al", MakeLiftedTrim(rgba, 22, 24, 26, 1.25), false);
                }

                if (needTrimLift.Contains(item.Name) && meanLum < 22.0)
                {
                    Emit("trim", tid + "_tr", MakeLiftedTrim(rgba, 28, 28, 30, 0.85), false);
                }
                if (needGlass.Contains(item.Name))
                {
                    Emit("glass", tid + "_gl", MakeAutomotiveGlass(rgba, mr, mg, mb, ma), true);
                }
                if (needNormal.Contains(item.Name))
                {
                    double boost = needTireNormal.Contains(item.Name) ? 2.4 : 1.0;
                    Emit("normal", tid + "_nm", MakeDxt5nm(rgba, boost), true);
                }
                if (needSpec.Contains(item.Name))
                {
                    Emit("spec", tid + "_sp", MakeGraySpec(rgba, needSpecMetal.Contains(item.Name)), false);
                }

                // Release raw RGBA immediately to minimize RAM footprint
                rawQueue[idx] = (item.Name, item.Format, w, h, []);

                manifest.ByName[item.Name] = new EncodedTextureInfo
                {
                    Id = tid,
                    SourceName = item.Name,
                    Format = item.Format,
                    Width = w,
                    Height = h,
                    EncodedWidth = SnapPow2(w, maxDim),
                    EncodedHeight = SnapPow2(h, maxDim),
                    MeanR = mr,
                    MeanG = mg,
                    MeanB = mb,
                    MeanLum = meanLum,
                    Spread = spread,
                    IsFlatNeutral = isFlatNeutral,
                    MeanA = ma,
                    MinA = minA,
                    Variants = variants,
                };

                if ((idx & 7) == 0)
                {
                    onProgress?.Invoke(PipelineStages.Make(
                        6,
                        $"تحويل الخامات ({idx + 1}/{rawQueue.Count}): {item.Name}",
                        0.1 + 0.65 * ((idx + 1.0) / Math.Max(1, rawQueue.Count))));
                }
            }

            rawQueue.Clear();

            // Emit self-contained procedural fallbacks so mods referencing external GTA V vehicles.ytd work 100% offline
            string WriteProc(string suffix, byte[] pix, int pw, int ph, bool alpha)
            {
                string fn = $"{prefix}_{suffix}.dds";
                EncodeDdsPair(pix, pw, ph, Path.Combine(ddsDir, fn), alpha, 512);
                encodedFiles++;
                return fn;
            }

            manifest.CleanDirtFile = WriteProc("clean_r", MakeSolid(32, 32, 100, 98, 92, 0), 32, 32, true);
            manifest.DialsFile = WriteProc("dials", MakeDialsFallback(256, 128), 256, 128, false);
            manifest.DarkFallbackFile = WriteProc("dark", MakeSolid(16, 16, 30, 30, 32, 255), 16, 16, false);
            manifest.DetailFallbackFile = WriteProc("detail", MakeSolid(16, 16, 72, 74, 78, 255), 16, 16, false);
            manifest.GlassFallbackFile = WriteProc("glass", MakeSolid(32, 32, 28, 38, 44, 90), 32, 32, true);
            manifest.PlateFallbackFile = WriteProc("plate", MakePlateFallback(256, 128), 256, 128, false);
            manifest.AlloySpecFallbackFile = WriteProc("alloysp", MakeSolid(16, 16, 210, 212, 216, 255), 16, 16, false);

            var (tireAlb, tireNrm, tireSpc) = MakeProceduralTireSet(512, 512);
            manifest.TireAlbedoFallbackFile = WriteProc("tire_tr", tireAlb, 512, 512, false);
            manifest.TireNormalFallbackFile = WriteProc("tire_nm", tireNrm, 512, 512, true);
            manifest.TireSpecFallbackFile = WriteProc("tire_sp", tireSpc, 512, 512, false);

            manifest.EncodedDdsCount = encodedFiles;
            manifest.TotalDdsBytes = Directory.GetFiles(ddsDir, "*.dds*").Sum(f => new FileInfo(f).Length);
            return manifest;
        }

        return (OnTexture, FinalizeBundle);
    }

    // ---------- Mafia II V_57 Material Authoring (Unk3=1 Body + Unk3=0 Sport10 Wheel) ----------

    private static MaterialSampler_v57 NewSampler(string id, string texFile)
    {
        var s = new MaterialSampler_v57
        {
            ID = id,
            SamplerStates = [3, 3, 2, 0, 0, 0],
            TexType = 2,
            UnkZero = 0,
            UnkSet0 = [0, 0],
            UnkSet1 = [0, 0],
        };
        s.TextureName.Set(texFile);
        return s;
    }

    private static MaterialParameter NewParam(string id, params float[] vals) =>
        new() { ID = id, Paramaters = vals };

    private static string ResolveVariant(
        TextureBundleManifest bundle, string? srcName, string[] preferredRoles, string fallback)
    {
        if (!string.IsNullOrWhiteSpace(srcName) && bundle.ByName.TryGetValue(srcName, out var info))
        {
            foreach (string r in preferredRoles)
            {
                if (info.Variants.TryGetValue(r, out string? fn) && !string.IsNullOrWhiteSpace(fn))
                    return fn;
            }
        }
        return fallback;
    }

    private static bool IsChromeMaterial(GtaShaderInfo s, EncodedTextureInfo? texInfo)
    {
        string sh = s.ShaderName.ToLowerInvariant();
        if (sh.StartsWith("vehicle_chrome")) return true;
        if (texInfo != null && texInfo.Variants.ContainsKey("chrome"))
        {
            string dl = texInfo.SourceName.ToLowerInvariant();
            if (!dl.Contains("plastic") && !dl.Contains("leather") && !dl.Contains("carp") &&
                !dl.Contains("tyre") && !dl.Contains("tire") && !dl.Contains("rubber"))
            {
                if (dl.Contains("chrome") || dl.Contains("silver") || dl.Contains("metall") || dl.Contains("alumin"))
                    return true;
                if (texInfo.IsFlatNeutral && texInfo.MeanLum <= 98.0 && (sh.StartsWith("vehicle_mesh") || sh == "spec"))
                    return true;
            }
        }
        return false;
    }

    private static bool IsInteriorMaterial(GtaShaderInfo s, string? diffName, string? bumpName)
    {
        string sh = s.ShaderName.ToLowerInvariant();
        if (sh.StartsWith("vehicle_interior")) return true;
        if (!(sh.StartsWith("vehicle_mesh") || sh.StartsWith("vehicle_detail"))) return false;
        string dl = (diffName ?? "").ToLowerInvariant();
        string bl = (bumpName ?? "").ToLowerInvariant();
        return Regex.IsMatch(dl, "leather|carpet|carp|seat|dash|cloth|fabric|alcantara|suede|interior")
            || Regex.IsMatch(bl, "leather|carpet|carp|seat|dash|cloth|fabric|alcantara|suede|interior");
    }

    public static MaterialBuildOutput BuildVehicleMaterials(
        MaterialLibrary lib,
        ExtractedModData mod,
        TextureBundleManifest bundle,
        string prefix,
        Action<StageProgress>? onProgress)
    {
        // Resolve exact Unk3=1 ShaderHashes directly from the loaded Mafia II default.mtl
        uint GetUnk1Hash(ulong shaderId)
        {
            var sample = lib.Materials.Values.OfType<Material_v57>().FirstOrDefault(m => m.ShaderID == shaderId && m.Unk3 == 1)
                ?? throw new InvalidDataException($"Vanilla default.mtl missing Unk3=1 sample for ShaderID {shaderId}");
            return sample.ShaderHash;
        }

        uint hashPaint0 = GetUnk1Hash(ShaderIdPaint0);
        uint hashPaint1 = GetUnk1Hash(ShaderIdPaint1);
        uint hashUniv1 = GetUnk1Hash(ShaderIdUniversal);
        uint hashGlass1 = GetUnk1Hash(ShaderIdGlass);
        uint hashEmiss1 = GetUnk1Hash(ShaderIdEmissive);

        var output = new MaterialBuildOutput();
        var bodyShaderIds = new HashSet<int>(mod.BodyGeos.Select(g => g.ShaderId));
        var wheelShaderIds = new HashSet<int>(mod.WheelGeos.Select(g => g.ShaderId));

        float pr = bundle.PaintRgb[0] / 255f;
        float pg = bundle.PaintRgb[1] / 255f;
        float pb = bundle.PaintRgb[2] / 255f;
        float[] zeros24 = new float[24];

        void RegisterInLib(Material_v57 mat, HashSet<string> texCollector)
        {
            var existing = lib.Materials.Values.FirstOrDefault(x => x.GetMaterialName() == mat.GetMaterialName());
            var swapped = new Dictionary<ulong, IMaterial>(lib.Materials);
            if (existing != null)
                swapped.Remove(existing.GetMaterialHash());
            ulong h = mat.GetMaterialHash();
            swapped[h] = mat;
            lib.Materials = swapped;
            output.CreatedMaterials.Add(mat);

            foreach (var sp in mat.Samplers)
            {
                string tn = sp.TextureName.String ?? "";
                if (!string.IsNullOrWhiteSpace(tn) && !VanillaSharedTextures.Contains(tn))
                    texCollector.Add(tn);
            }
        }

        // 1. Build Unk3=1 Body Materials (<prefix>mXX_sk)
        foreach (var s in mod.Shaders)
        {
            if (!bodyShaderIds.Contains(s.Id)) continue;

            string sh = s.ShaderName.ToLowerInvariant();
            s.Bindings.TryGetValue("diffusesampler", out string? diffName);
            s.Bindings.TryGetValue("bumpsampler", out string? bumpName);
            s.Bindings.TryGetValue("detailsampler", out string? detName);
            s.Bindings.TryGetValue("specsampler", out string? specName);
            s.Bindings.TryGetValue("platebgsampler", out string? plateBg);
            s.Bindings.TryGetValue("platebgbumpsampler", out string? plateBump);

            string? activeBump = !string.IsNullOrWhiteSpace(bumpName) ? bumpName : detName;
            string nmDds = !IsBlankNormalName(activeBump)
                ? ResolveVariant(bundle, activeBump, ["normal"], "UnivNormal.dds")
                : "UnivNormal.dds";
            string spDds = !IsSmallPlaceholderSpec(specName)
                ? ResolveVariant(bundle, specName, ["spec", "diffuse"],
                    (specName ?? "").Contains("alloy", StringComparison.OrdinalIgnoreCase) ? bundle.AlloySpecFallbackFile : "UnivKastle.dds")
                : "UnivKastle.dds";

            bundle.ByName.TryGetValue(diffName ?? "", out EncodedTextureInfo? texEntry);
            string matName = $"{prefix}m{s.Id:D2}_sk";

            var mat = (Material_v57)MaterialFactory.ConstructMaterial(MaterialVersion.V_57);
            mat.SetName(matName);
            mat.Unk0 = 128;
            mat.Unk1 = 0;
            mat.Unk3 = 1;
            mat.Unk4 = 0;
            mat.Unk5 = 0;

            bool isPaintPrimary = false;
            bool isPaintSecondary = false;
            bool isGlass = false;
            bool isInnerGlass = false;
            bool isAlphaNonGlass = false;
            bool isOverlay = s.RenderBucket == 1;
            string family = "trim";

            bool isRealPaint = sh.StartsWith("vehicle_paint") && (
                IsSmallPlaceholderSpec(diffName) ||
                texEntry == null ||
                (texEntry.Width <= 16 && texEntry.MeanLum >= 115.0) ||
                (texEntry.MeanLum >= 150.0 && texEntry.Spread <= 20.0) ||
                texEntry.Variants.ContainsKey("livery"));

            if (isRealPaint)
            {
                family = "paint";
                isPaintSecondary = sh.StartsWith("vehicle_paint2");
                isPaintPrimary = !isPaintSecondary;
                string livery = ResolveVariant(bundle, diffName, ["livery"], "UnivAlfa.dds");

                mat.ShaderID = ShaderIdPaint0;
                mat.ShaderHash = hashPaint0;
                mat.Flags = (MaterialFlags)NativeOpaqueFlags;
                mat.Samplers.Add(NewSampler("S001", nmDds));
                mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                mat.Samplers.Add(NewSampler("S016", "Crash_Plates.dds"));
                mat.Samplers.Add(NewSampler("S018", livery));
                mat.Parameters.Add(NewParam("D082", zeros24));
                mat.Parameters.Add(NewParam("C002", pr, pg, pb, 1.0f));
                mat.Parameters.Add(NewParam("C009", pr, pg, pb, 1.0f));
                mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1.0f));
                mat.Parameters.Add(NewParam("D014", 200.0f, 0.62f, 24.0f, 0.25f));
                mat.Parameters.Add(NewParam("D016", 0.3f));
                mat.Parameters.Add(NewParam("D017", 1.0f));
                mat.Parameters.Add(NewParam("D022", 0.0f, 0.9f));
                mat.Parameters.Add(NewParam("D027", 0.1f, 3.0f, 1.0f));
            }
            else if (sh.StartsWith("vehicle_vehglass") || IsGlassTexName(diffName))
            {
                isGlass = true;
                string glassDds = ResolveVariant(bundle, diffName, ["glass", "diffuse"], bundle.GlassFallbackFile);
                isInnerGlass = sh.Contains("inner") ||
                    (texEntry != null && ((texEntry.Width <= 16 && texEntry.Height <= 16 && !IsGlassTexName(diffName)) ||
                     (sh.StartsWith("vehicle_lightsemissive") && texEntry.MeanA <= 135.0)));
                family = isInnerGlass ? "glass_inner" : "glass_outer";

                mat.ShaderID = ShaderIdGlass;
                mat.ShaderHash = hashGlass1;
                mat.Flags = (MaterialFlags)31719424U;
                mat.Samplers.Add(NewSampler("S000", glassDds));
                mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                mat.Parameters.Add(NewParam("D082", zeros24));
                mat.Parameters.Add(NewParam("C002", 0.7f, 0.7f, 0.7f, 1.0f));
                mat.Parameters.Add(NewParam("D014", 250.0f, 0.6f, 80.0f, 0.3f));
                mat.Parameters.Add(NewParam("D016", 0.3f));
                mat.Parameters.Add(NewParam("D017", isInnerGlass ? 0.45f : 1.0f));
                mat.Parameters.Add(NewParam("D022", 0.0f, 1.0f));
                mat.Parameters.Add(NewParam("D027", 0.0f, 0.4f, 0.3f));
            }
            else if (sh.StartsWith("vehicle_lightsemissive") || sh.StartsWith("vehicle_dash_emissive"))
            {
                bool isDash = sh.StartsWith("vehicle_dash_emissive") || (diffName ?? "").Contains("dial", StringComparison.OrdinalIgnoreCase);
                string emFile = isDash
                    ? ResolveVariant(bundle, diffName, ["diffuse"], bundle.DialsFile)
                    : ResolveVariant(bundle, diffName, ["diffuse"], bundle.DarkFallbackFile);
                bool isAlphaEm = !isDash && texEntry != null && (texEntry.MeanA < 245.0 || texEntry.MinA <= 16);
                isAlphaNonGlass = isAlphaEm;
                family = isAlphaEm ? "emissive_alpha" : "emissive";

                mat.ShaderID = ShaderIdEmissive;
                mat.ShaderHash = hashEmiss1;
                mat.Flags = (MaterialFlags)(isAlphaEm ? 31457298U : NativeOpaqueFlags);
                mat.Samplers.Add(NewSampler("S000", emFile));
                mat.Samplers.Add(NewSampler("S011", emFile));
                float boost = isDash ? 0.9f : (isAlphaEm ? 1.2f : 1.5f);
                mat.Parameters.Add(NewParam("C003", 1.0f, 1.0f, 1.0f, boost));
                mat.Parameters.Add(NewParam("D013", 24.0f, 0.8f));
            }
            else
            {
                mat.ShaderID = ShaderIdUniversal;
                mat.ShaderHash = hashUniv1;

                bool isBadgeAlpha = (sh.StartsWith("vehicle_badges") || sh.StartsWith("vehicle_decal")) ||
                    (texEntry != null && (texEntry.MeanA < 252.0 || texEntry.MinA < 220) && !sh.StartsWith("vehicle_licenseplate"));
                bool isChrome = !isBadgeAlpha && IsChromeMaterial(s, texEntry);
                bool isInterior = !isBadgeAlpha && !isChrome && IsInteriorMaterial(s, diffName, activeBump);
                bool isPlate = sh.StartsWith("vehicle_licenseplate");
                bool isTireOnBody = sh.StartsWith("vehicle_tire");

                if (isBadgeAlpha)
                {
                    family = "badge_alpha";
                    isAlphaNonGlass = true;
                    isOverlay = true;
                    string diffDds = ResolveVariant(bundle, diffName, ["diffuse"], bundle.DarkFallbackFile);
                    mat.Flags = (MaterialFlags)31592464U;
                    mat.Samplers.Add(NewSampler("S000", diffDds));
                    mat.Samplers.Add(NewSampler("S001", nmDds));
                    mat.Samplers.Add(NewSampler("S002", spDds));
                    mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                    mat.Samplers.Add(NewSampler("S016", "UnivNormal.dds"));
                    mat.Parameters.Add(NewParam("D082", zeros24));
                    mat.Parameters.Add(NewParam("D285", 1f, 1f));
                    mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1f));
                    mat.Parameters.Add(NewParam("D013", 16f, 0.5f));
                    mat.Parameters.Add(NewParam("D016", 0.3f));
                    mat.Parameters.Add(NewParam("D017", 0.35f));
                    mat.Parameters.Add(NewParam("D022", 0f, 0.84f));
                }
                else if (isChrome)
                {
                    family = "chrome";
                    string diffDds = ResolveVariant(bundle, diffName, ["chrome", "diffuse"], bundle.DetailFallbackFile);
                    mat.Flags = (MaterialFlags)NativeOpaqueFlags;
                    mat.Samplers.Add(NewSampler("S000", diffDds));
                    mat.Samplers.Add(NewSampler("S001", nmDds));
                    mat.Samplers.Add(NewSampler("S002", spDds));
                    mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                    mat.Samplers.Add(NewSampler("S016", "Crash_Plates.dds"));
                    mat.Parameters.Add(NewParam("D082", zeros24));
                    mat.Parameters.Add(NewParam("D285", 1f, 1f));
                    mat.Parameters.Add(NewParam("C015", 0.263f, 0.224f, 0.192f, 1f));
                    mat.Parameters.Add(NewParam("D013", 20f, 2.0f));
                    mat.Parameters.Add(NewParam("D016", 0.3f));
                    mat.Parameters.Add(NewParam("D017", 0.95f));
                    mat.Parameters.Add(NewParam("D022", 0f, 0.8f));
                }
                else if (isInterior)
                {
                    family = "interior";
                    string diffDds = ResolveVariant(bundle, diffName, ["trim", "diffuse"], bundle.DarkFallbackFile);
                    mat.Flags = (MaterialFlags)6295552U;
                    mat.Samplers.Add(NewSampler("S000", diffDds));
                    mat.Samplers.Add(NewSampler("S001", nmDds));
                    mat.Samplers.Add(NewSampler("S002", spDds));
                    mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                    mat.Samplers.Add(NewSampler("S016", "UnivNormal.dds"));
                    mat.Parameters.Add(NewParam("D082", zeros24));
                    mat.Parameters.Add(NewParam("D285", 1f, 1f));
                    mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1f));
                    mat.Parameters.Add(NewParam("D013", 16f, 0.25f));
                    mat.Parameters.Add(NewParam("D016", 0.3f));
                    mat.Parameters.Add(NewParam("D017", 0f));
                    mat.Parameters.Add(NewParam("D022", 0f, 0.85f));
                }
                else if (isPlate)
                {
                    family = "license_plate";
                    string diffDds = ResolveVariant(bundle, plateBg ?? diffName, ["diffuse"], bundle.PlateFallbackFile);
                    string plNm = !IsBlankNormalName(plateBump)
                        ? ResolveVariant(bundle, plateBump, ["normal"], "UnivNormal.dds")
                        : "UnivNormal.dds";
                    mat.Flags = (MaterialFlags)NativeOpaqueFlags;
                    mat.Samplers.Add(NewSampler("S000", diffDds));
                    mat.Samplers.Add(NewSampler("S001", plNm));
                    mat.Samplers.Add(NewSampler("S002", "UnivKastle.dds"));
                    mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                    mat.Samplers.Add(NewSampler("S016", "Crash_Plates.dds"));
                    mat.Parameters.Add(NewParam("D082", zeros24));
                    mat.Parameters.Add(NewParam("D285", 1f, 1f));
                    mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1f));
                    mat.Parameters.Add(NewParam("D013", 20f, 0.5f));
                    mat.Parameters.Add(NewParam("D016", 0.3f));
                    mat.Parameters.Add(NewParam("D017", 0.25f));
                    mat.Parameters.Add(NewParam("D022", 0f, 0.85f));
                }
                else
                {
                    family = sh.StartsWith("vehicle_paint") ? "clearcoat_trim" : (isTireOnBody ? "tire" : "trim");
                    string fb = (diffName ?? "").Contains("detail", StringComparison.OrdinalIgnoreCase)
                        ? bundle.DetailFallbackFile
                        : (isTireOnBody ? bundle.TireAlbedoFallbackFile : bundle.DarkFallbackFile);
                    string diffDds = ResolveVariant(bundle, diffName, ["trim", "diffuse"], fb);
                    if (isTireOnBody && nmDds == "UnivNormal.dds")
                        nmDds = bundle.TireNormalFallbackFile;

                    mat.Flags = (MaterialFlags)NativeOpaqueFlags;
                    mat.Samplers.Add(NewSampler("S000", diffDds));
                    mat.Samplers.Add(NewSampler("S001", nmDds));
                    mat.Samplers.Add(NewSampler("S002", spDds));
                    mat.Samplers.Add(NewSampler("S015", bundle.CleanDirtFile));
                    mat.Samplers.Add(NewSampler("S016", sh == "spec" ? "UnivNormal.dds" : "Crash_Plates.dds"));
                    mat.Parameters.Add(NewParam("D082", zeros24));
                    mat.Parameters.Add(NewParam("D285", 1f, 1f));
                    mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1f));
                    float spPow = isTireOnBody ? 10f : (family == "clearcoat_trim" ? 28f : 22f);
                    float spInt = isTireOnBody ? 1.15f : (family == "clearcoat_trim" ? 0.8f : 0.6f);
                    float envMul = isTireOnBody ? 0.15f : (family == "clearcoat_trim" ? 0.7f : (sh == "spec" ? 0.35f : 0.20f));
                    mat.Parameters.Add(NewParam("D013", spPow, spInt));
                    mat.Parameters.Add(NewParam("D016", 0.3f));
                    mat.Parameters.Add(NewParam("D017", envMul));
                    mat.Parameters.Add(NewParam("D022", 0f, 0.85f));
                }
            }

            RegisterInLib(mat, output.NeededBodyTextures);
            ulong h = mat.GetMaterialHash();
            if (isPaintPrimary || isPaintSecondary) output.DynamicPaintHashes.Add(h);
            if (isGlass) output.GlassHashes.Add(h);

            output.BodyMaterials[s.Id] = new BuiltMaterialRecord
            {
                ShaderId = s.Id,
                Name = matName,
                Hash = h,
                Unk3 = 1,
                VehicleShaderId = mat.ShaderID,
                Family = family,
                IsPaintPrimary = isPaintPrimary,
                IsPaintSecondary = isPaintSecondary,
                IsGlass = isGlass,
                IsInnerGlass = isInnerGlass,
                IsAlphaNonGlass = isAlphaNonGlass,
                IsOverlay = isOverlay,
                IsWheel = false,
                Samplers = mat.Samplers.ToDictionary(x => x.ID, x => x.TextureName.String ?? ""),
            };
        }

        // 2. Build Unk3=0 Native Wheel Materials (<prefix>mXX) using Sport9/Sport10 shader 8262983351337115690
        foreach (var s in mod.Shaders)
        {
            if (!wheelShaderIds.Contains(s.Id)) continue;

            s.Bindings.TryGetValue("diffusesampler", out string? diffName);
            s.Bindings.TryGetValue("bumpsampler", out string? bumpName);
            s.Bindings.TryGetValue("detailsampler", out string? detName);
            s.Bindings.TryGetValue("specsampler", out string? specName);

            string? activeBump = !string.IsNullOrWhiteSpace(bumpName) ? bumpName : detName;
            bundle.ByName.TryGetValue(diffName ?? "", out EncodedTextureInfo? texEntry);
            string dl = (diffName ?? "").ToLowerInvariant();

            bool isBrake = Regex.IsMatch(dl, "brake|disc|rotor|caliper");
            bool isTire = !isBrake && (
                Regex.IsMatch(dl, "tyre|tire|rubber|tread") ||
                (texEntry != null && texEntry.MeanLum < 55.0 && texEntry.Spread < 85.0 && !dl.Contains("chrome") && !dl.Contains("alloy") && !dl.Contains("rim")));
            bool isAlloy = !isBrake && !isTire;

            string matName = $"{prefix}m{s.Id:D2}";
            var mat = (Material_v57)MaterialFactory.ConstructMaterial(MaterialVersion.V_57);
            mat.SetName(matName);
            mat.ShaderID = ShaderIdUniversal;
            mat.ShaderHash = NativeWheelShaderHashUnk0;
            mat.Unk0 = 128;
            mat.Unk1 = 0;
            mat.Unk3 = 0;
            mat.Unk4 = 0;
            mat.Unk5 = 0;

            string family;
            if (isTire)
            {
                family = "wheel_tire";
                string alb = ResolveVariant(bundle, diffName, ["trim", "diffuse"], bundle.TireAlbedoFallbackFile);
                string nrm = !IsBlankNormalName(activeBump)
                    ? ResolveVariant(bundle, activeBump, ["normal"], bundle.TireNormalFallbackFile)
                    : bundle.TireNormalFallbackFile;
                string spc = !IsSmallPlaceholderSpec(specName)
                    ? ResolveVariant(bundle, specName, ["spec", "diffuse"], bundle.TireSpecFallbackFile)
                    : bundle.TireSpecFallbackFile;

                mat.Flags = (MaterialFlags)NativeWheelTireFlags;
                mat.Samplers.Add(NewSampler("S000", alb));
                mat.Samplers.Add(NewSampler("S001", nrm));
                mat.Samplers.Add(NewSampler("S002", spc));
                mat.Samplers.Add(NewSampler("S015", "wheel_r.dds"));
                mat.Samplers.Add(NewSampler("S016", "Crash_Plates.dds"));

                mat.Parameters.Add(NewParam("D082", zeros24));
                mat.Parameters.Add(NewParam("D285", 1f, 1f));
                mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1f));
                mat.Parameters.Add(NewParam("D013", 10f, 1.35f));
                mat.Parameters.Add(NewParam("D016", 0.3f));
                mat.Parameters.Add(NewParam("D017", 0.18f));
                mat.Parameters.Add(NewParam("D022", 0f, 1f));
            }
            else
            {
                family = isBrake ? "wheel_disc" : "wheel_alloy";
                string alb = isAlloy
                    ? ResolveVariant(bundle, diffName, ["alloy", "chrome", "diffuse"], bundle.DetailFallbackFile)
                    : ResolveVariant(bundle, diffName, ["diffuse", "trim"], bundle.DarkFallbackFile);
                string nrm = !IsBlankNormalName(activeBump)
                    ? ResolveVariant(bundle, activeBump, ["normal"], "UnivNormal.dds")
                    : "UnivNormal.dds";
                string spc = !IsSmallPlaceholderSpec(specName)
                    ? ResolveVariant(bundle, specName, ["spec", "diffuse"], bundle.AlloySpecFallbackFile)
                    : (isAlloy ? bundle.AlloySpecFallbackFile : "UnivKastle.dds");

                mat.Flags = (MaterialFlags)NativeOpaqueFlags;
                mat.Samplers.Add(NewSampler("S000", alb));
                mat.Samplers.Add(NewSampler("S001", nrm));
                mat.Samplers.Add(NewSampler("S002", spc));
                mat.Samplers.Add(NewSampler("S015", "wheel_r.dds"));
                mat.Samplers.Add(NewSampler("S016", "Crash_Plates.dds"));

                mat.Parameters.Add(NewParam("D082", zeros24));
                mat.Parameters.Add(NewParam("D285", 1f, 1f));
                mat.Parameters.Add(NewParam("C015", 0.275f, 0.275f, 0.275f, 1f));
                mat.Parameters.Add(NewParam("D013", isAlloy ? 36f : 24f, isAlloy ? 2.0f : 1.1f));
                mat.Parameters.Add(NewParam("D016", 0.3f));
                mat.Parameters.Add(NewParam("D017", isAlloy ? 0.85f : 0.40f));
                mat.Parameters.Add(NewParam("D022", 0f, 0.9f));
            }

            RegisterInLib(mat, output.NeededWheelTextures);
            output.WheelMaterials[s.Id] = new BuiltMaterialRecord
            {
                ShaderId = s.Id,
                Name = matName,
                Hash = mat.GetMaterialHash(),
                Unk3 = 0,
                VehicleShaderId = mat.ShaderID,
                Family = family,
                IsWheel = true,
                Samplers = mat.Samplers.ToDictionary(x => x.ID, x => x.TextureName.String ?? ""),
            };
        }

        // Ensure at least one primary paint hash exists if the mod had unusual paint diffuse
        if (output.DynamicPaintHashes.Count == 0)
        {
            var fallbackPaint = output.BodyMaterials.Values.FirstOrDefault(m => m.Family == "clearcoat_trim")
                             ?? output.BodyMaterials.Values.FirstOrDefault(m => !m.IsGlass && !m.IsAlphaNonGlass);
            if (fallbackPaint != null)
            {
                fallbackPaint.IsPaintPrimary = true;
                output.DynamicPaintHashes.Add(fallbackPaint.Hash);
            }
        }

        onProgress?.Invoke(PipelineStages.Make(
            6,
            $"اكتمل بناء {output.CreatedMaterials.Count} مادة أصلية لـ Mafia II ({output.BodyMaterials.Count} للهيكل + {output.WheelMaterials.Count} للعجلات).",
            1.0));

        return output;
    }

    public static int AdoptDynamicPaintInPrefab(string extractedCarSdsDir, IReadOnlyCollection<ulong> paintHashes)
    {
        if (paintHashes.Count == 0) return 0;
        var manifest = SdsManifest.Load(extractedCarSdsDir);
        string? pfPath = manifest.GetFiles("PREFAB").FirstOrDefault();
        if (pfPath == null) throw new InvalidDataException("Missing PREFAB in extracted car SDS");

        var pf = PrefabFile.Load(pfPath);
        var paintSet = new HashSet<ulong>(paintHashes);
        var deform0Set = new HashSet<ulong>(
            pf.CarDeformMaterialRows.Where(r => r.Group == 0).Select(r => r.Material));

        var donorRow = pf.CarMaterialRows.FirstOrDefault(r => (r.Flags & 1) != 0 && !paintSet.Contains(r.Material) && deform0Set.Contains(r.Material))
                    ?? pf.CarMaterialRows.FirstOrDefault(r => (r.Flags & 1) != 0 && !paintSet.Contains(r.Material))
                    ?? throw new InvalidDataException("Donor PREFAB has no Flags=1 painted material row");

        int adopted = 0;
        foreach (ulong ph in paintHashes)
        {
            bool hasF1 = pf.CarMaterialRows.Any(r => r.Material == ph && (r.Flags & 1) != 0);
            bool hasF2 = pf.CarMaterialRows.Any(r => r.Material == ph && (r.Flags & 2) != 0);
            bool hasD0 = pf.CarDeformMaterialRows.Any(r => r.Material == ph && r.Group == 0);
            if (!(hasF1 && hasF2 && hasD0))
            {
                pf.DropCarMaterial(ph);
                adopted += pf.AdoptCarMaterial(donorRow.Material, ph);
            }
        }
        File.WriteAllBytes(pfPath, pf.ToBytes());
        return adopted;
    }
}
