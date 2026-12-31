#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AstraConverter.Engine;

public sealed class ConverterSettings
{
    public string? CustomGameRoot { get; set; }
}

public static class MafiaGameLocator
{
    public const string DonorCarStem = "houston_wasp_pha";

    private static readonly string[] RequiredRelativeFiles =
    [
        @"pc\mafia2.exe",
        @"pc\sds\cars\cars_universal.sds",
        @"pc\sds\cars\houston_wasp_pha.sds",
        @"pc\sds\tables\tables.sds",
        @"pc\sds\tables\ingame.sds",
        @"edit\materials\default.mtl",
        @"edit\sdsconfig.bin",
    ];

    public static string GetAppDataRoot()
    {
        string? envOverride = Environment.GetEnvironmentVariable("ASTRA_APPDATA_DIR");
        if (!string.IsNullOrWhiteSpace(envOverride))
        {
            string full = Path.GetFullPath(envOverride);
            Directory.CreateDirectory(full);
            return full;
        }

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local))
            local = Path.GetTempPath();
        string dir = Path.Combine(local, "ASTRA-Converter");
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string SettingsFilePath => Path.Combine(GetAppDataRoot(), "settings.json");

    public static ConverterSettings LoadSettings()
    {
        try
        {
            string p = SettingsFilePath;
            if (File.Exists(p))
            {
                return JsonSerializer.Deserialize<ConverterSettings>(File.ReadAllText(p)) ?? new ConverterSettings();
            }
        }
        catch
        {
            // Ignore malformed settings and fall back to auto-detection
        }
        return new ConverterSettings();
    }

    public static void SaveCustomGameRoot(string? gameRoot)
    {
        var cfg = LoadSettings();
        cfg.CustomGameRoot = string.IsNullOrWhiteSpace(gameRoot) ? null : Path.GetFullPath(gameRoot);
        string json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(SettingsFilePath, json, new UTF8Encoding(false));
    }

    public static void AssertPathHasNoReparsePoints(string targetPath)
    {
        string full = Path.GetFullPath(targetPath);
        DirectoryInfo? cur = File.Exists(full) ? new FileInfo(full).Directory : new DirectoryInfo(full);
        if (File.Exists(full))
        {
            var fi = new FileInfo(full);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Refusing to operate on symbolic link / reparse point: {full}");
        }
        while (cur != null && cur.Exists)
        {
            if ((cur.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException($"Refusing to traverse reparse point directory: {cur.FullName}");
            cur = cur.Parent;
        }
    }

    public static bool TryNormalizeAndValidateGameRoot(
        string? candidatePath,
        out string normalizedRoot,
        out string errorReasonAr)
    {
        normalizedRoot = "";
        errorReasonAr = "لم يتم تحديد مسار اللعبة.";

        if (string.IsNullOrWhiteSpace(candidatePath))
            return false;

        string trimmed = candidatePath.Trim().Trim('"');
        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            errorReasonAr = $"مسار غير صالح: {ex.Message}";
            return false;
        }

        // Accept <root>\pc\mafia2.exe or <root>\pc or <root>
        if (File.Exists(full) && Path.GetFileName(full).Equals("mafia2.exe", StringComparison.OrdinalIgnoreCase))
        {
            full = Path.GetDirectoryName(Path.GetDirectoryName(full) ?? "") ?? full;
        }
        else if (Directory.Exists(full) && Path.GetFileName(full).Equals("pc", StringComparison.OrdinalIgnoreCase) &&
                 File.Exists(Path.Combine(full, "mafia2.exe")))
        {
            full = Path.GetDirectoryName(full) ?? full;
        }

        full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!Directory.Exists(full))
        {
            errorReasonAr = $"مجلد اللعبة غير موجود: {full}";
            return false;
        }

        // Reject Mafia II: Definitive Edition (which lacks Classic pc\sds & edit\sdsconfig.bin) with a clear explanation
        if (File.Exists(Path.Combine(full, "Mafia II Definitive Edition.exe")) ||
            File.Exists(Path.Combine(full, "pc", "Mafia II Definitive Edition.exe")))
        {
            if (!File.Exists(Path.Combine(full, "pc", "mafia2.exe")))
            {
                errorReasonAr = "المجلد المحدد خاص بنسخة Definitive Edition؛ يدعم ASTRA Converter نسخة Mafia II Classic (ملف pc\\mafia2.exe).";
                return false;
            }
        }

        foreach (string rel in RequiredRelativeFiles)
        {
            string reqPath = Path.Combine(full, rel);
            if (!File.Exists(reqPath))
            {
                errorReasonAr = $"ملف أساسي مفقود داخل تثبيت Mafia II: {rel}";
                return false;
            }
        }

        try
        {
            AssertPathHasNoReparsePoints(full);
        }
        catch (Exception ex)
        {
            errorReasonAr = ex.Message;
            return false;
        }

        normalizedRoot = full;
        errorReasonAr = "";
        return true;
    }

    public static string DetectGameRoot(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            if (TryNormalizeAndValidateGameRoot(explicitOverride, out string validOverride, out string err))
                return validOverride;
            throw new InvalidOperationException($"مسار Mafia II المحدد غير صالح: {err}");
        }

        var settings = LoadSettings();
        if (!string.IsNullOrWhiteSpace(settings.CustomGameRoot) &&
            TryNormalizeAndValidateGameRoot(settings.CustomGameRoot, out string savedValid, out _))
        {
            return savedValid;
        }

        foreach (string candidate in EnumerateCandidateGamePaths())
        {
            if (TryNormalizeAndValidateGameRoot(candidate, out string validRoot, out _))
                return validRoot;
        }

        throw new DirectoryNotFoundException(
            "تعذر العثور تلقائيًا على مسار تثبيت لعبة Mafia II Classic على هذا الجهاز. يرجى اختيار مجلد اللعبة يدويًا.");
    }

    public static string? TryDetectGameRoot(string? explicitOverride = null)
    {
        try
        {
            return DetectGameRoot(explicitOverride);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> EnumerateCandidateGamePaths()
    {
        var yielded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Add(string? p, out string clean)
        {
            clean = "";
            if (string.IsNullOrWhiteSpace(p)) return false;
            clean = p.Trim().Trim('"');
            return clean.Length > 2 && yielded.Add(clean);
        }

        // 1. Windows Registry (GOG, Steam App 50130, 2K Games, Uninstall entries, Steam libraryfolders.vdf)
        var hives = new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser };
        var views = new[] { RegistryView.Registry32, RegistryView.Registry64 };

        foreach (var hive in hives)
        {
            foreach (var view in views)
            {
                RegistryKey? baseKey = null;
                try
                {
                    baseKey = RegistryKey.OpenBaseKey(hive, view);
                }
                catch
                {
                    continue;
                }

                using (baseKey)
                {
                    // GOG Mafia II Classic (1497005371) & all GOG games matching Mafia
                    foreach (string gogSub in new[] { @"SOFTWARE\GOG.com\Games\1497005371", @"SOFTWARE\GOG.com\GOGMAFIA2" })
                    {
                        using var k = SafeOpenSubKey(baseKey, gogSub);
                        if (k != null)
                        {
                            foreach (string vn in new[] { "path", "PATH", "exe", "EXE", "workingDir" })
                            {
                                if (Add(k.GetValue(vn) as string, out string c)) yield return c;
                            }
                        }
                    }

                    using (var gogGames = SafeOpenSubKey(baseKey, @"SOFTWARE\GOG.com\Games"))
                    {
                        if (gogGames != null)
                        {
                            foreach (string sub in SafeGetSubKeyNames(gogGames))
                            {
                                using var gk = SafeOpenSubKey(gogGames, sub);
                                string gn = (gk?.GetValue("gameName") as string) ?? (gk?.GetValue("GAMENAME") as string) ?? "";
                                if (gn.Contains("Mafia", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Add(gk?.GetValue("path") as string ?? gk?.GetValue("PATH") as string, out string c))
                                        yield return c;
                                }
                            }
                        }
                    }

                    // Steam App 50130 (Mafia II Classic)
                    using (var steamApp = SafeOpenSubKey(baseKey, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Steam App 50130"))
                    {
                        if (Add(steamApp?.GetValue("InstallLocation") as string, out string c))
                            yield return c;
                    }

                    // Steam client libraries
                    using (var steamKey = SafeOpenSubKey(baseKey, @"SOFTWARE\Valve\Steam"))
                    {
                        string? steamRoot = (steamKey?.GetValue("InstallPath") as string) ?? (steamKey?.GetValue("SteamPath") as string);
                        if (!string.IsNullOrWhiteSpace(steamRoot))
                        {
                            steamRoot = steamRoot.Replace('/', '\\');
                            foreach (string folderName in new[] { "Mafia II", "Mafia 2" })
                            {
                                if (Add(Path.Combine(steamRoot, "steamapps", "common", folderName), out string c))
                                    yield return c;
                            }

                            string vdfPath = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
                            if (File.Exists(vdfPath))
                            {
                                foreach (string libDir in ParseSteamLibraryFolders(vdfPath))
                                {
                                    foreach (string folderName in new[] { "Mafia II", "Mafia 2" })
                                    {
                                        if (Add(Path.Combine(libDir, "steamapps", "common", folderName), out string c))
                                            yield return c;
                                    }
                                }
                            }
                        }
                    }

                    // Generic Windows Uninstall entries mentioning Mafia II / Mafia 2
                    using (var uninst = SafeOpenSubKey(baseKey, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"))
                    {
                        if (uninst != null)
                        {
                            foreach (string sub in SafeGetSubKeyNames(uninst))
                            {
                                using var uk = SafeOpenSubKey(uninst, sub);
                                string dn = (uk?.GetValue("DisplayName") as string) ?? "";
                                if (dn.Contains("Mafia II", StringComparison.OrdinalIgnoreCase) ||
                                    dn.Contains("Mafia 2", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (Add(uk?.GetValue("InstallLocation") as string, out string c1))
                                        yield return c1;
                                    if (Add(uk?.GetValue("Inno Setup: App Path") as string, out string c2))
                                        yield return c2;
                                    string? icon = (uk?.GetValue("DisplayIcon") as string)?.Split(',')[0];
                                    if (Add(icon, out string c3))
                                        yield return c3;
                                }
                            }
                        }
                    }
                }
            }
        }

        // 2. Standard filesystem locations across all ready drives
        string[] relativeFolders =
        [
            @"Program Files (x86)\Mafia 2",
            @"Program Files (x86)\Mafia II",
            @"Program Files\Mafia 2",
            @"Program Files\Mafia II",
            @"Program Files (x86)\Steam\steamapps\common\Mafia II",
            @"Program Files (x86)\Steam\steamapps\common\Mafia 2",
            @"Program Files (x86)\GOG Galaxy\Games\Mafia II",
            @"Program Files (x86)\GOG Galaxy\Games\Mafia 2",
            @"Program Files (x86)\2K Games\Mafia II",
            @"GOG Games\Mafia II",
            @"GOG Games\Mafia 2",
            @"Games\Mafia 2",
            @"Games\Mafia II",
            @"SteamLibrary\steamapps\common\Mafia II",
            @"Mafia 2",
            @"Mafia II",
        ];

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                continue;
            foreach (string rel in relativeFolders)
            {
                if (Add(Path.Combine(drive.RootDirectory.FullName, rel), out string c))
                    yield return c;
            }
        }
    }

    private static RegistryKey? SafeOpenSubKey(RegistryKey parent, string path)
    {
        try { return parent.OpenSubKey(path, writable: false); }
        catch { return null; }
    }

    private static string[] SafeGetSubKeyNames(RegistryKey key)
    {
        try { return key.GetSubKeyNames(); }
        catch { return []; }
    }

    private static IEnumerable<string> ParseSteamLibraryFolders(string vdfPath)
    {
        string text;
        try { text = File.ReadAllText(vdfPath); }
        catch { yield break; }

        foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\"", RegexOptions.IgnoreCase))
        {
            string raw = m.Groups[1].Value.Replace(@"\\", @"\");
            if (Directory.Exists(raw))
                yield return raw;
        }
    }

    public static bool IsMafia2Running()
    {
        foreach (string procName in new[] { "mafia2", "Mafia2", "Launcher" })
        {
            Process[] procs;
            try { procs = Process.GetProcessesByName(procName); }
            catch { continue; }

            try
            {
                foreach (var p in procs)
                {
                    if (procName.Equals("Launcher", StringComparison.OrdinalIgnoreCase))
                    {
                        // Only match Mafia II's launcher, not unrelated apps named Launcher.exe
                        try
                        {
                            string? modPath = p.MainModule?.FileName;
                            if (modPath != null && File.Exists(Path.Combine(Path.GetDirectoryName(modPath) ?? "", "pc", "mafia2.exe")))
                                return true;
                        }
                        catch
                        {
                            // Access denied on unrelated elevated Launcher process -> ignore
                        }
                    }
                    else
                    {
                        return true;
                    }
                }
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return false;
    }

    public static void AssertGameNotRunning()
    {
        if (IsMafia2Running())
        {
            throw new InvalidOperationException(
                "لعبة Mafia II قيد التشغيل حاليًا! يرجى إغلاق اللعبة أولًا؛ يمنع ASTRA Converter استبدال أي ملفات أثناء تشغيل اللعبة لحمايتها من التلف.");
        }
    }

    public static Process? LaunchMafia2(string gameRoot)
    {
        if (!TryNormalizeAndValidateGameRoot(gameRoot, out string validRoot, out string err))
            throw new InvalidOperationException($"تعذر تشغيل اللعبة: {err}");

        string pcDir = Path.Combine(validRoot, "pc");
        string exePath = Path.Combine(pcDir, "mafia2.exe");
        if (!File.Exists(exePath))
            throw new FileNotFoundException("ملف تشغيل اللعبة غير موجود.", exePath);

        return Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = pcDir,
            UseShellExecute = true,
        });
    }
}
