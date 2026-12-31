#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using AstraConverter.Engine;
using AstraConverter.Gui;

namespace AstraConverter;

public static class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    private const int AttachParentProcess = -1;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint FileTypeUnknown = 0;

    private static void EnsureCliStandardStreams()
    {
        IntPtr hOut = GetStdHandle(StdOutputHandle);
        IntPtr hErr = GetStdHandle(StdErrorHandle);
        bool hasRedirectedOut = hOut != IntPtr.Zero && hOut != new IntPtr(-1) && GetFileType(hOut) != FileTypeUnknown;
        bool hasRedirectedErr = hErr != IntPtr.Zero && hErr != new IntPtr(-1) && GetFileType(hErr) != FileTypeUnknown;

        if (!hasRedirectedOut && !hasRedirectedErr)
        {
            AttachConsole(AttachParentProcess);
        }

        try
        {
            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            var stdOut = Console.OpenStandardOutput();
            if (stdOut != Stream.Null)
                Console.SetOut(new StreamWriter(stdOut, utf8NoBom) { AutoFlush = true });

            var stdErr = Console.OpenStandardError();
            if (stdErr != Stream.Null)
                Console.SetError(new StreamWriter(stdErr, utf8NoBom) { AutoFlush = true });

            Console.OutputEncoding = utf8NoBom;
        }
        catch
        {
            // Headless session with no console or pipe attached
        }
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // Register codepages (CP1252 / UTF-8) used by some Mafia II / GTA V strings
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

        // 1. Elevated Transaction Worker Mode (invoked via UAC when gameRoot is in Program Files)
        if (args.Length >= 4 && args[0].Equals("--elevated-apply", StringComparison.OrdinalIgnoreCase))
        {
            string planPath = args[1];
            string resPath = args[3];
            return BackupAndTransactionManager.RunElevatedCliWorker(planPath, resPath);
        }

        // 2. Headless CLI Mode (for deterministic automation, batch verification & diagnostics)
        if (args.Length >= 1 && args[0].Equals("--cli", StringComparison.OrdinalIgnoreCase))
        {
            EnsureCliStandardStreams();
            return RunCliMode(args.Skip(1).ToArray());
        }

        // 3. Standard Desktop GUI Mode (optional dropped file passed via Explorer "Open With" / drag onto EXE)
        string? autoStartModPath = null;
        if (args.Length >= 1 && !args[0].StartsWith("--", StringComparison.Ordinal) &&
            (File.Exists(args[0]) || Directory.Exists(args[0])))
        {
            autoStartModPath = Path.GetFullPath(args[0]);
        }

        var app = new Application
        {
            ShutdownMode = ShutdownMode.OnMainWindowClose,
        };
        var win = new MainWindow(autoStartModPath: autoStartModPath);
        app.Run(win);
        return 0;
    }

    private static int RunCliMode(string[] cliArgs)
    {
        if (cliArgs.Length == 0)
        {
            Console.WriteLine("Usage: ASTRA-Converter.exe --cli <detect-game|list|convert|uninstall|restore-backup|test-rollback|gui-smoke-test> [options]");
            return 2;
        }

        string cmd = cliArgs[0].ToLowerInvariant();
        string? gameRoot = GetOpt(cliArgs, "--game-root");
        string? jsonOut = GetOpt(cliArgs, "--json-out");
        bool allowUac = !cliArgs.Any(a => a.Equals("--no-uac", StringComparison.OrdinalIgnoreCase));

        var jsonOpts = new JsonSerializerOptions { WriteIndented = true };

        void EmitOutput(object payload)
        {
            string json = JsonSerializer.Serialize(payload, jsonOpts);
            if (!string.IsNullOrWhiteSpace(jsonOut))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(jsonOut))!);
                File.WriteAllText(jsonOut, json, new UTF8Encoding(false));
            }
            Console.WriteLine(json);
        }

        try
        {
            switch (cmd)
            {
                case "detect-game":
                {
                    string detected = MafiaGameLocator.DetectGameRoot(gameRoot);
                    EmitOutput(new
                    {
                        ok = true,
                        gameRoot = detected,
                        mafia2Running = MafiaGameLocator.IsMafia2Running(),
                    });
                    return 0;
                }

                case "list":
                {
                    string root = MafiaGameLocator.DetectGameRoot(gameRoot);
                    var cars = BackupAndTransactionManager.LoadInstalledCars(root);
                    EmitOutput(new
                    {
                        ok = true,
                        gameRoot = root,
                        count = cars.Count,
                        cars,
                    });
                    return 0;
                }

                case "convert":
                {
                    if (cliArgs.Length < 2)
                        throw new ArgumentException("Missing input mod path for 'convert'.");
                    string inputPath = cliArgs[1];
                    var progressTrail = new List<StageProgress>();
                    ExtractedModData? detectedMod = null;

                    var res = ConversionPipeline.ConvertAndInstall(
                        inputPath,
                        gameRootOverride: gameRoot,
                        allowUacElevation: allowUac,
                        onProgress: sp =>
                        {
                            progressTrail.Add(sp);
                            Console.WriteLine($"[{sp.StageNumber:D2}/{sp.TotalStages} {sp.OverallPercent,5:F1}%] {sp.StageTitleEn} | {sp.Detail}");
                        },
                        onModDetected: m => detectedMod = m);

                    bool monotonicStages = true;
                    bool monotonicPct = true;
                    for (int i = 1; i < progressTrail.Count; i++)
                    {
                        if (progressTrail[i].StageNumber < progressTrail[i - 1].StageNumber) monotonicStages = false;
                        if (progressTrail[i].OverallPercent < progressTrail[i - 1].OverallPercent) monotonicPct = false;
                    }

                    EmitOutput(new
                    {
                        ok = true,
                        detectedTitle = detectedMod?.DisplayTitle ?? res.Car.DisplayTitle,
                        previewSubmeshes = detectedMod?.Preview3D.Submeshes.Count ?? 0,
                        progressEventsCount = progressTrail.Count,
                        distinctStagesReached = progressTrail.Select(p => p.StageNumber).Distinct().OrderBy(x => x).ToArray(),
                        monotonicStages,
                        monotonicPct,
                        result = res,
                    });
                    return 0;
                }

                case "uninstall":
                {
                    if (cliArgs.Length < 2)
                        throw new ArgumentException("Missing carSlugOrModel for 'uninstall'.");
                    string root = MafiaGameLocator.DetectGameRoot(gameRoot);
                    var remaining = ConversionPipeline.UninstallCar(root, cliArgs[1], allowUacElevation: allowUac);
                    EmitOutput(new
                    {
                        ok = true,
                        gameRoot = root,
                        remainingCount = remaining.Count,
                        remaining,
                    });
                    return 0;
                }

                case "restore-backup":
                {
                    string root = MafiaGameLocator.DetectGameRoot(gameRoot);
                    ConversionPipeline.RestoreVanillaBackup(root, allowUacElevation: allowUac);
                    EmitOutput(new
                    {
                        ok = true,
                        gameRoot = root,
                        installedAfterRestore = BackupAndTransactionManager.LoadInstalledCars(root).Count,
                    });
                    return 0;
                }

                case "repair-installed":
                {
                    string root = MafiaGameLocator.DetectGameRoot(gameRoot);
                    var logs = new List<string>();
                    var repaired = ConversionPipeline.RepairInstalledCars(root, allowUacElevation: allowUac, onLog: msg =>
                    {
                        logs.Add(msg);
                        Console.WriteLine(msg);
                    });
                    EmitOutput(new
                    {
                        ok = true,
                        gameRoot = root,
                        repairedCount = repaired.Count,
                        cars = repaired.Select(c => new { c.VehicleId, c.AstraModelName, c.WheelProtoName, c.CarSdsSha256, c.IsLegacyImported }),
                        logs,
                    });
                    return 0;
                }

                case "test-rollback":
                {
                    if (cliArgs.Length < 2)
                        throw new ArgumentException("Missing isolated test gameRoot for 'test-rollback'.");
                    string testRoot = Path.GetFullPath(cliArgs[1]);
                    string targetA = Path.Combine(testRoot, "edit", "sdsconfig.bin");
                    string targetB = Path.Combine(testRoot, "pc", "astra_rollback_probe.bin");
                    string origASha = RpfExtractor.ComputeFileSha256(targetA);

                    string tmpA = Path.Combine(Path.GetTempPath(), $"astra-probe-a-{Guid.NewGuid():N}.bin");
                    string tmpB = Path.Combine(Path.GetTempPath(), $"astra-probe-b-{Guid.NewGuid():N}.bin");
                    try
                    {
                        File.WriteAllBytes(tmpA, Encoding.ASCII.GetBytes("MUTATED_CONTENT_THAT_MUST_ROLL_BACK"));
                        File.WriteAllBytes(tmpB, Encoding.ASCII.GetBytes("NEW_FILE_THAT_MUST_ROLL_BACK"));

                        var plan = new DeploymentTransactionPlan
                        {
                            GameRoot = testRoot,
                            SimulateFailureAfterWriteCount = 1, // Swap file 1, then fail before file 2!
                            Writes =
                            [
                                new TransactionWriteItem
                                {
                                    RelPath = @"edit\sdsconfig.bin",
                                    SourcePath = tmpA,
                                    ExpectedSha256 = RpfExtractor.ComputeFileSha256(tmpA),
                                },
                                new TransactionWriteItem
                                {
                                    RelPath = @"pc\astra_rollback_probe.bin",
                                    SourcePath = tmpB,
                                    ExpectedSha256 = RpfExtractor.ComputeFileSha256(tmpB),
                                },
                            ],
                        };

                        var txRes = BackupAndTransactionManager.ExecuteTransactionCore(plan);
                        string afterASha = RpfExtractor.ComputeFileSha256(targetA);
                        bool bAbsent = !File.Exists(targetB);
                        bool verified = !txRes.Success && txRes.RolledBack &&
                                        afterASha.Equals(origASha, StringComparison.OrdinalIgnoreCase) && bAbsent;

                        EmitOutput(new
                        {
                            ok = verified,
                            txSuccess = txRes.Success,
                            txRolledBack = txRes.RolledBack,
                            origSdsConfigSha = origASha,
                            afterRollbackSdsConfigSha = afterASha,
                            probeFileCleanlyAbsent = bAbsent,
                            message = txRes.ErrorMessage,
                        });
                        return verified ? 0 : 1;
                    }
                    finally
                    {
                        try { if (File.Exists(tmpA)) File.Delete(tmpA); } catch { }
                        try { if (File.Exists(tmpB)) File.Delete(tmpB); } catch { }
                    }
                }

                case "gui-smoke-test":
                {
                    string? previewRpf = GetOpt(cliArgs, "--preview-rpf");
                    string? screenshot = GetOpt(cliArgs, "--screenshot");
                    ExtractedModData? previewMod = null;
                    if (!string.IsNullOrWhiteSpace(previewRpf))
                    {
                        string tmp = Path.Combine(Path.GetTempPath(), $"astra-guiprev-{Guid.NewGuid():N}");
                        try
                        {
                            var (rpf, _, hint) = RpfExtractor.ResolveInputToRpf(previewRpf, tmp);
                            previewMod = RpfExtractor.ExtractAndAnalyze(rpf, hint, null, null);
                        }
                        finally
                        {
                            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, true); } catch { }
                        }
                    }

                    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    var win = new MainWindow(initialGameRootOverride: gameRoot);
                    int installedShown = 0;
                    string titleShown = "";
                    long pngBytes = 0;

                    win.ContentRendered += (_, _) =>
                    {
                        if (previewMod != null)
                            win.ApplyDetectedModAndPreviewUi(previewMod);

                        // Let layout + 3D viewport render one dispatcher frame before capturing
                        win.Dispatcher.InvokeAsync(() =>
                        {
                            installedShown = win.InstalledCarCount;
                            titleShown = win.DetectedCarTitle;
                            if (!string.IsNullOrWhiteSpace(screenshot))
                            {
                                win.RenderSnapshotToPng(screenshot);
                                if (File.Exists(screenshot))
                                    pngBytes = new FileInfo(screenshot).Length;
                            }
                            win.Close();
                            app.Shutdown(0);
                        }, DispatcherPriority.ApplicationIdle);
                    };

                    win.Show();
                    app.Run();

                    EmitOutput(new
                    {
                        ok = true,
                        detectedGameRoot = win.CurrentGameRoot,
                        installedCarCountInUi = installedShown,
                        detectedCarTitleInUi = titleShown,
                        screenshotPath = screenshot ?? "",
                        screenshotBytes = pngBytes,
                    });
                    return 0;
                }

                default:
                    throw new ArgumentException($"Unknown CLI subcommand: {cmd}");
            }
        }
        catch (UnsupportedModException uex)
        {
            EmitOutput(new
            {
                ok = false,
                errorKind = "UnsupportedMod",
                userReason = uex.UserReason,
                technicalDetail = uex.TechnicalDetail,
            });
            return 3;
        }
        catch (Exception ex)
        {
            EmitOutput(new
            {
                ok = false,
                errorKind = ex.GetType().Name,
                message = ex.Message,
            });
            return 1;
        }
    }

    private static string? GetOpt(string[] args, string flag)
    {
        for (int i = 0; i + 1 < args.Length; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }
}
