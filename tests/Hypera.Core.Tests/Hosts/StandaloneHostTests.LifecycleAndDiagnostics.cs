using Hypera.Compiler;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.Hosts;

public sealed partial class StandaloneHostTests
{
    [Fact]
    public void EngineDiagnostics_CapturesStartupFontMissVfsMissDebugPrintAndInteractiveEval()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_diag_trace_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "emuera.config"),
                "デバッグコマンドを使用する:NO\n");
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                FLAG:7 = 1234
                DEBUGPRINTFORML hello from debug flag={FLAG:7}
                A:0 = CHKFONT("TotallyMissingFontXYZ")
                A:1 = ENUMFILES("RESOURCES/NO_SUCH_DIR", "*")
                A:2 = GCREATEFROMFILE(1, "no_such_image.png")
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });
            host.Engine.AlwaysCaptureDebugPrint = true;

            Assert.Equal(EngineStepStatus.WaitingInput, host.Engine.Step());

            IReadOnlyList<EngineDebugLogEntry> trace = host.Engine.TraceLog;
            Assert.Contains(trace, static e => e.Category == "INIT");
            Assert.Contains(trace, static e => e.Category == "DEBUGPRINT" && e.Message.Contains("hello from debug flag=1234", StringComparison.Ordinal));
            Assert.Contains(trace, static e => e.Category == "FONT" && e.Message.Contains("TotallyMissingFontXYZ", StringComparison.Ordinal));
            Assert.Contains(trace, static e => e.Category == "VFS" && e.Message.Contains("RESOURCES/NO_SUCH_DIR", StringComparison.Ordinal));
            Assert.Contains(trace, static e => e.Category == "GFX" && e.Message.Contains("no_such_image.png", StringComparison.Ordinal));

            // Interactive debug expression evaluator works against live engine state
            Assert.True(host.Engine.TryEvaluateDebugExpression("FLAG:7 + 6", out string evalInt));
            Assert.Equal("1240", evalInt);
            Assert.True(host.Engine.TryEvaluateDebugExpression("CHKFONT(\"TotallyMissingFontXYZ\")", out string evalFont));
            Assert.Contains("0", evalFont);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void HyperaGameHost_LoadFromDirectory_ReportsMonotonicProgressAndHonorsCancellation()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_progress_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                #DIM BIG_TEST_ARR, 128
                @SYSTEM_TITLE
                BIG_TEST_ARR:0 = 42
                QUIT
                """);

            var reports = new List<GameLoadProgress>();
            var syncProgress = new SynchronousProgress<GameLoadProgress>(reports.Add);

            using (HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions
                {
                    AutoStartSystemFlow = true,
                    Progress = syncProgress,
                }))
            {
                Assert.Equal(EngineStepStatus.Completed, host.Engine.Step());
            }

            Assert.True(reports.Count >= 6, $"Expected multiple loading stage checkpoints, got {reports.Count}.");
            Assert.True(reports[0].Percent > 0);
            Assert.Equal(100, reports[^1].Percent);
            for (int i = 1; i < reports.Count; i++)
            {
                Assert.True(
                    reports[i].Percent >= reports[i - 1].Percent,
                    $"Progress regressed from {reports[i - 1].Percent}% to {reports[i].Percent}%.");
            }

            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                HyperaGameHost.LoadFromDirectory(
                    workDir,
                    new HyperaGameLoadOptions
                    {
                        CancellationToken = canceled.Token,
                    }));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void WindowStatePreferenceStore_DefaultsToMaximized_PersistsRoundTrip_AndRecoversFromCorruptJson()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_winpref_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            string prefPath = WindowStatePreferenceStore.ResolveFilePath(workDir);
            Assert.Equal(Path.Combine(workDir, "config.json"), prefPath);
            Assert.Equal("config.json", WindowStatePreferenceStore.DefaultFileName);

            // 1. Default when file does not exist => maximized startup
            WindowStatePreference initial = WindowStatePreferenceStore.Load(prefPath);
            Assert.True(initial.IsMaximized);
            Assert.False(initial.HasNormalSize);

            // 2. Persist restored windowed state & verify nested "window" JSON structure
            var windowed = new WindowStatePreference(
                IsMaximized: false,
                NormalX: 120,
                NormalY: 80,
                NormalWidth: 1280,
                NormalHeight: 800);
            Assert.True(WindowStatePreferenceStore.TrySave(prefPath, windowed));

            string rawJson = File.ReadAllText(prefPath);
            using (var doc = System.Text.Json.JsonDocument.Parse(rawJson))
            {
                Assert.True(doc.RootElement.TryGetProperty("window", out var winObj));
                Assert.Equal(System.Text.Json.JsonValueKind.Object, winObj.ValueKind);
                Assert.False(winObj.GetProperty("isMaximized").GetBoolean());
                Assert.Equal(1280, winObj.GetProperty("normalWidth").GetInt32());
                Assert.False(doc.RootElement.TryGetProperty("isMaximized", out _));
            }

            WindowStatePreference reloadedWindowed = WindowStatePreferenceStore.Load(prefPath);
            Assert.False(reloadedWindowed.IsMaximized);
            Assert.True(reloadedWindowed.HasNormalSize);
            Assert.True(reloadedWindowed.HasNormalPosition);
            Assert.Equal(120, reloadedWindowed.NormalX);
            Assert.Equal(80, reloadedWindowed.NormalY);
            Assert.Equal(1280, reloadedWindowed.NormalWidth);
            Assert.Equal(800, reloadedWindowed.NormalHeight);

            // 3. Updating "window" preserves sibling future top-level config sections!
            File.WriteAllText(
                prefPath,
                """
                {
                  "audio": { "masterVolume": 0.75 },
                  "window": { "isMaximized": false, "normalWidth": 1280, "normalHeight": 800 }
                }
                """);
            Assert.True(WindowStatePreferenceStore.TrySave(prefPath, reloadedWindowed with { IsMaximized = true }));
            WindowStatePreference reloadedMax = WindowStatePreferenceStore.Load(prefPath);
            Assert.True(reloadedMax.IsMaximized);
            Assert.Equal(1280, reloadedMax.NormalWidth);
            using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(prefPath)))
            {
                Assert.True(doc.RootElement.TryGetProperty("audio", out var audioObj));
                Assert.Equal(0.75, audioObj.GetProperty("masterVolume").GetDouble(), precision: 4);
                Assert.True(doc.RootElement.GetProperty("window").GetProperty("isMaximized").GetBoolean());
            }

            // 4. Legacy hypera.window.json fallback when config.json does not exist yet
            File.Delete(prefPath);
            File.WriteAllText(
                Path.Combine(workDir, WindowStatePreferenceStore.LegacyFileName),
                """{ "isMaximized": false, "normalX": 40, "normalY": 50, "normalWidth": 1024, "normalHeight": 768 }""");
            WindowStatePreference migrated = WindowStatePreferenceStore.Load(prefPath);
            Assert.False(migrated.IsMaximized);
            Assert.Equal(1024, migrated.NormalWidth);
            Assert.Equal(768, migrated.NormalHeight);

            // 5. Corrupt JSON safely falls back to default maximized startup
            File.WriteAllText(prefPath, "{ invalid json !!!");
            WindowStatePreference recovered = WindowStatePreferenceStore.Load(prefPath);
            Assert.True(recovered.IsMaximized);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void HepLoadProgress_ReportsMonotonicByteProgressAcrossDecompressAndDeserialize()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_hep_byte_prog_{Guid.NewGuid():N}");
        string gameDir = Path.Combine(workDir, "game");
        string hepPath = Path.Combine(workDir, "pkg.hep");
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB"));

        try
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("@SYSTEM_TITLE");
            for (int i = 0; i < 400; i++)
            {
                sb.AppendLine($"A:{i % 100} = {i}");
            }

            sb.AppendLine("QUIT");
            File.WriteAllText(Path.Combine(gameDir, "ERB", "Main.erb"), sb.ToString());

            using (var srcVfs = new PhysicalDirectoryVfs(gameDir))
            {
                ConfigLoadResult cfg = ConfigLoader.Default.Load(srcVfs);
                GameData gd = CsvGameDataLoader.Default.Load(srcVfs, cfg.CompilerOptions);
                var compiler = new ErbProjectCompiler(cfg.CompilerOptions, CompilerExternalContext.FromGameData(gd));
                byte[] hebBytes = BytecodeSerializer.Serialize(compiler.CompileProject(srcVfs, throwOnError: true).Module);
                HepPackageWriter.PackDirectory(
                    gameDir,
                    hepPath,
                    prebuiltBytecode: hebBytes,
                    compress: true,
                    includeFileFilter: HepPackageWriter.CreateCompiledDistributionFilter());
            }

            var reports = new List<GameLoadProgress>();
            using var hepVfs = new HepArchiveVfs(hepPath);
            using HyperaGameHost host = HyperaGameHost.LoadFromVfs(
                hepVfs,
                ownsVfs: false,
                options: new HyperaGameLoadOptions
                {
                    AutoStartSystemFlow = true,
                    Progress = new SynchronousProgress<GameLoadProgress>(reports.Add),
                });

            Assert.NotEmpty(reports);
            Assert.Equal(100, reports[^1].Percent);

            int prevPct = -1;
            foreach (GameLoadProgress r in reports)
            {
                Assert.True(r.Percent >= prevPct, $"Progress went backwards: {prevPct}% -> {r.Percent}% ({r.Stage})");
                prevPct = r.Percent;
            }

            var decompressReports = reports.Where(static r => r.Stage == "Reading package bytecode..." && r.TotalBytes is > 0).ToList();
            var deserializeReports = reports.Where(static r => r.Stage == "Loading precompiled bytecode..." && r.TotalBytes is > 0).ToList();
            Assert.NotEmpty(decompressReports);
            Assert.NotEmpty(deserializeReports);
            Assert.Equal(decompressReports[^1].TotalBytes, decompressReports[^1].BytesRead);
            Assert.Equal(deserializeReports[^1].TotalBytes, deserializeReports[^1].BytesRead);
            Assert.InRange(decompressReports[^1].Percent, 8, 36);
            Assert.InRange(deserializeReports[^1].Percent, 36, 88);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void MessageSkipFlags_DistinguishSkippableWaitsFromForceWaitAndInteractiveInput_AndGlyphCachePreservesMetrics()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_skip_glyph_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                PRINTFORMW Line 1 (skippable)
                WAIT
                TWAIT 500, 0
                FORCEWAIT
                TWAIT 500, 1
                FOR LOCAL, 0, 50
                    PRINTFORMW Batch line {LOCAL}
                NEXT
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });
            EmueraEngine engine = host.Engine;

            // 1. PRINTFORMW -> skippable AnyKey
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
            Assert.Equal(InputRequestKind.AnyKey, engine.PendingInputRequest!.Kind);
            Assert.True(engine.PendingInputRequest.CanSkipWithMessageSkip);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId));

            // 2. WAIT -> skippable AnyKey
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
            Assert.Equal(InputRequestKind.AnyKey, engine.PendingInputRequest!.Kind);
            Assert.True(engine.PendingInputRequest.CanSkipWithMessageSkip);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId));

            // 3. TWAIT 500, 0 -> skippable TimedWait
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
            Assert.Equal(InputRequestKind.TimedWait, engine.PendingInputRequest!.Kind);
            Assert.True(engine.PendingInputRequest.CanSkipWithMessageSkip);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId, IsTimeout: true));

            // 4. FORCEWAIT -> UNSKIPPABLE AnyKey
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
            Assert.Equal(InputRequestKind.AnyKey, engine.PendingInputRequest!.Kind);
            Assert.False(engine.PendingInputRequest.CanSkipWithMessageSkip);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId));

            // 5. TWAIT 500, 1 -> UNSKIPPABLE TimedWait
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Step());
            Assert.Equal(InputRequestKind.TimedWait, engine.PendingInputRequest!.Kind);
            Assert.False(engine.PendingInputRequest.CanSkipWithMessageSkip);
            engine.SubmitInput(new InputResponse(engine.PendingInputRequest.GenerationId, IsTimeout: true));

            // 6. Burst of 50 PRINTFORMW skipped in a tight loop stops cleanly at INPUT (CanSkipWithMessageSkip == false)
            int skipped = 0;
            while (true)
            {
                engine.Step();
                if (engine.Status == EngineStepStatus.WaitingInput &&
                    engine.PendingInputRequest is { CanSkipWithMessageSkip: true } req)
                {
                    engine.SubmitInput(new InputResponse(req.GenerationId));
                    skipped++;
                    continue;
                }

                break;
            }

            Assert.Equal(50, skipped);
            Assert.Equal(EngineStepStatus.WaitingInput, engine.Status);
            Assert.Equal(InputRequestKind.IntValue, engine.PendingInputRequest!.Kind);
            Assert.False(engine.PendingInputRequest.CanSkipWithMessageSkip);

            // 7. Verify cached GlyphMeasurer widths and repeated DrawText calls stay deterministic & pixel-consistent
            string sample = "【テスト】カード名 ★☆ ━━━━━━━━ 123";
            float w1 = engine.Glyphs.MeasureTextWidth(sample, 16f, "ＭＳ ゴシック");
            float w2 = engine.Glyphs.MeasureTextWidth(sample, 16f, "ＭＳ ゴシック");
            float wSpan = engine.Glyphs.MeasureTextWidth(sample.AsSpan(), 16f, "ＭＳ ゴシック");
            Assert.True(w1 > 0f);
            Assert.Equal(w1, w2, precision: 3);
            Assert.Equal(w1, wSpan, precision: 3);

            using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(640, 64, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul));
            float d1 = engine.Glyphs.DrawText(surface.Canvas, sample, 4f, 8f, 16f, "ＭＳ ゴシック", FontStyleFlags.Underline, SkiaSharp.SKColors.White);
            float d2 = engine.Glyphs.DrawText(surface.Canvas, sample, 4f, 32f, 16f, "ＭＳ ゴシック", FontStyleFlags.Underline, SkiaSharp.SKColors.Yellow);
            Assert.Equal(w1, d1, precision: 2);
            Assert.Equal(d1, d2, precision: 3);
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }

    [Fact]
    public void PrintLiteralWhitespace_EmDashNativeWidth_AndAwaitResetOnBudgetYield_PreserveEmueraSemantics()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_print_ws_await_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(workDir, "ERB"));

        try
        {
            File.WriteAllText(
                Path.Combine(workDir, "ERB", "Main.erb"),
                """
                @SYSTEM_TITLE
                ; 1. PRINT / PRINTFORM / PRINTPLAIN must strip ONLY the single separator space,
                ;    preserving leading U+3000, extra ASCII spaces, and trailing U+3000/spaces!
                PRINTFORM 　｜
                PRINTFORM  TURN
                PRINTFORM  
                PRINT 　
                PRINT [801] 墓地除外確認　
                PRINTL
                ; 2. Explicit AWAIT 100 sets LastAwaitMilliseconds = 100, and subsequent budget Yielded steps MUST reset it to 0!
                AWAIT 100
                LOCAL = 0
                FOR LOCAL, 0, 50000
                    A:0 += 1
                NEXT
                INPUT
                QUIT
                """);

            using HyperaGameHost host = HyperaGameHost.LoadFromDirectory(
                workDir,
                new HyperaGameLoadOptions { AutoStartSystemFlow = true });
            EmueraEngine engine = host.Engine;

            // Step 1: hits AWAIT 100
            Assert.Equal(EngineStepStatus.Yielded, engine.Step(100_000));
            Assert.Equal(100L, engine.LastAwaitMilliseconds);

            // Verify exact preserved leading/trailing spaces on line 0!
            Assert.True(engine.ConsoleBuffer.PhysicalLineCount >= 1);
            Assert.Equal("　｜ TURN 　[801] 墓地除外確認　", engine.ConsoleBuffer.PhysicalLines[0].PlainText);

            // Step 2: budget-limited yield inside the FOR loop MUST reset LastAwaitMilliseconds back to 0!
            Assert.Equal(EngineStepStatus.Yielded, engine.Step(1_000));
            Assert.Equal(0L, engine.LastAwaitMilliseconds);

            // Verify U+2014 is NOT forced into box-drawing full-width override (allows MS Gothic native 8px width)
            Assert.False(GlyphMeasurer.IsBoxDrawingOrGeometricSymbol(0x2014));
            Assert.True(GlyphMeasurer.IsBoxDrawingOrGeometricSymbol(0x2500));
            Assert.True(GlyphMeasurer.IsBoxDrawingOrGeometricSymbol(0x2015));
        }
        finally
        {
            if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        }
    }
}
