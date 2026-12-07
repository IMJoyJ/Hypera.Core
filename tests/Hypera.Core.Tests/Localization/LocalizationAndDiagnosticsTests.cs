using System.Reflection;
using System.Text;
using System.Text.Json;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Tests.Compiler;
using Xunit;

namespace Hypera.Tests.Localization;

public sealed class LocalizationAndDiagnosticsTests
{
    [Fact]
    public void DefaultLocale_IsJapanese_AndBuiltInPacksAreRegistered()
    {
        using var localizer = new HyperaLocalizer();

        Assert.Equal("ja", localizer.CurrentLocale);
        Assert.True(localizer.HasLocale("ja"));
        Assert.True(localizer.HasLocale("zh-CN"));
        Assert.True(localizer.HasLocale("en"));

        Assert.Equal(3, localizer.AvailableLocales.Count);
        Assert.Equal("ja", localizer.AvailableLocales[0].Code);
        Assert.Equal("日本語", localizer.AvailableLocales[0].NativeName);
        Assert.True(localizer.AvailableLocales[0].IsBuiltIn);

        Assert.Equal("zh-CN", localizer.AvailableLocales[1].Code);
        Assert.Equal("简体中文", localizer.AvailableLocales[1].NativeName);
        Assert.True(localizer.AvailableLocales[1].IsBuiltIn);

        Assert.Equal("en", localizer.AvailableLocales[2].Code);
        Assert.Equal("English", localizer.AvailableLocales[2].NativeName);
        Assert.True(localizer.AvailableLocales[2].IsBuiltIn);

        // Core diagnostic keys exist across all 3 built-in packs
        Assert.Equal("エラー", localizer.Get("diag.severity.error"));
        Assert.Equal("错误", localizer.Get("diag.severity.error", "zh-CN"));
        Assert.Equal("error", localizer.Get("diag.severity.error", "en"));
        Assert.Equal("情報", localizer.Get("diag.severity.info", "ja"));
        Assert.Equal("信息", localizer.Get("diag.severity.info", "zh-CN"));
        Assert.Equal("info", localizer.Get("diag.severity.info", "en"));

        // Host/UI keys are intentionally absent from Hypera.Core's built-in packs
        foreach (string hostKey in new[]
        {
            "app.play",
            "nav.play",
            "settings.language",
            "settings.input.title",
            "compiler.title",
            "admin.title",
        })
        {
            Assert.False(localizer.TryGetTemplate(hostKey, "ja", out _), $"Unexpected host key '{hostKey}' in ja");
            Assert.False(localizer.TryGetTemplate(hostKey, "zh-CN", out _), $"Unexpected host key '{hostKey}' in zh-CN");
            Assert.False(localizer.TryGetTemplate(hostKey, "en", out _), $"Unexpected host key '{hostKey}' in en");
        }

        // Every embedded locale resource in Hypera.Core contains strictly _meta + diag.* keys with identical key order
        Assembly coreAsm = typeof(HyperaLocalizer).Assembly;
        string[] localeResources = coreAsm.GetManifestResourceNames()
            .Where(static n => n.Contains(".Localization.Locales.", StringComparison.Ordinal)
                && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(3, localeResources.Length);

        List<string>? referenceKeys = null;
        foreach (string resName in localeResources)
        {
            using Stream stream = coreAsm.GetManifestResourceStream(resName)!;
            using JsonDocument doc = JsonDocument.Parse(stream);
            var keys = new List<string>();
            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "_meta")
                {
                    continue;
                }

                Assert.StartsWith("diag.", prop.Name, StringComparison.Ordinal);
                Assert.False(string.IsNullOrWhiteSpace(prop.Value.GetString()));
                keys.Add(prop.Name);
            }

            Assert.Equal(296, keys.Count);
            if (referenceKeys is null)
            {
                referenceKeys = keys;
            }
            else
            {
                Assert.Equal(referenceKeys, keys);
            }
        }
    }

    [Fact]
    public void CompiledDiagnostics_FormatAccuratelyInJaZhCnAndEn()
    {
        var localizer = HyperaLocalizer.Default;

        // 1. Unclosed IF block (ERA1701) + IsMethodSafe violation (ERA1540) + unknown variable (ERA1426)
        string brokenErb = """
            @SYSTEM_TITLE
            LOCAL = BAD_FUNC()
            IF 1
                PRINTL Hello

            @BAD_FUNC
            #FUNCTION
            WAIT
            RETURNF UNKNOWN_VAR_XYZ
            """;

        EmueraCompileException ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.Compile(new CompilerMemoryVfs().AddFile("ERB/Broken.erb", brokenErb)));

        Diagnostic unclosedIf = Assert.Single(ex.Diagnostics, d => d.Code == "ERA1701");
        Assert.Contains("SYSTEM_TITLE", unclosedIf.Arguments);

        string ifJa = unclosedIf.FormatMessage(localizer, "ja");
        string ifZh = unclosedIf.FormatMessage(localizer, "zh-CN");
        string ifEn = unclosedIf.FormatMessage(localizer, "en");

        Assert.Contains("@SYSTEM_TITLE", ifJa);
        Assert.Contains("閉じられていません", ifJa);
        Assert.Contains("@SYSTEM_TITLE", ifZh);
        Assert.Contains("未闭合", ifZh);
        Assert.Contains("@SYSTEM_TITLE", ifEn);
        Assert.Contains("Unclosed 'IF' block", ifEn);

        Diagnostic methodUnsafe = Assert.Single(ex.Diagnostics, d => d.Code == "ERA1540");
        Assert.Equal<string>(["WAIT", "BAD_FUNC"], methodUnsafe.Arguments);

        Assert.Contains("WAIT", methodUnsafe.FormatMessage(localizer, "ja"));
        Assert.Contains("@BAD_FUNC", methodUnsafe.FormatMessage(localizer, "ja"));
        Assert.Contains("使用できません", methodUnsafe.FormatMessage(localizer, "ja"));

        Assert.Contains("WAIT", methodUnsafe.FormatMessage(localizer, "zh-CN"));
        Assert.Contains("@BAD_FUNC", methodUnsafe.FormatMessage(localizer, "zh-CN"));
        Assert.Contains("禁止", methodUnsafe.FormatMessage(localizer, "zh-CN"));

        Assert.Contains("WAIT", methodUnsafe.FormatMessage(localizer, "en"));
        Assert.Contains("@BAD_FUNC", methodUnsafe.FormatMessage(localizer, "en"));
        Assert.Contains("forbidden", methodUnsafe.FormatMessage(localizer, "en"));

        Diagnostic unknownVar = Assert.Single(ex.Diagnostics, d => d.Code == "ERA1426");
        Assert.Equal<string>(["UNKNOWN_VAR_XYZ"], unknownVar.Arguments);
        Assert.Contains("UNKNOWN_VAR_XYZ", unknownVar.FormatMessage(localizer, "ja"));
        Assert.Contains("未定義", unknownVar.FormatMessage(localizer, "ja"));
        Assert.Contains("未知的变量", unknownVar.FormatMessage(localizer, "zh-CN"));
        Assert.Contains("Unknown variable", unknownVar.FormatMessage(localizer, "en"));

        // FormatFull includes localized severity label + file/line + code
        string fullJa = methodUnsafe.FormatFull(localizer, "ja");
        string fullZh = methodUnsafe.FormatFull(localizer, "zh-CN");
        string fullEn = methodUnsafe.FormatFull(localizer, "en");
        Assert.Contains("エラー ERA1540:", fullJa);
        Assert.Contains("错误 ERA1540:", fullZh);
        Assert.Contains("error ERA1540:", fullEn);

        // EmueraCompileException.FormatMessage localizes summary
        Assert.Contains("コンパイルに失敗しました", ex.FormatMessage(localizer, "ja"));
        Assert.Contains("编译失败", ex.FormatMessage(localizer, "zh-CN"));
        Assert.Contains("Compilation failed", ex.FormatMessage(localizer, "en"));
    }

    [Fact]
    public void ErhDiagnostics_UseDisambiguatedMessageKeys_AndFormatAcrossLocales()
    {
        var localizer = HyperaLocalizer.Default;

        EmueraCompileException ex = Assert.Throws<EmueraCompileException>(() =>
            CompilerTestHarness.Compile(
                new CompilerMemoryVfs()
                    .AddFile("ERB/Header.erh", "#DEFINE BAD_MACRO(X) X + 1\n")
                    .AddFile("ERB/Main.erb", "@SYSTEM_TITLE\nQUIT\n")));

        Diagnostic paramMacro = Assert.Single(ex.Diagnostics, d => d.Code == "ERA1506");
        Assert.Equal("diag.erh.ERA1506", paramMacro.MessageKey);
        Assert.Equal<string>(["BAD_MACRO"], paramMacro.Arguments);

        Assert.Contains("BAD_MACRO", paramMacro.FormatMessage(localizer, "ja"));
        Assert.Contains("サポートされていません", paramMacro.FormatMessage(localizer, "ja"));
        Assert.Contains("不支持带参数的 #DEFINE 宏", paramMacro.FormatMessage(localizer, "zh-CN"));
        Assert.Contains("parameterized #DEFINE macro", paramMacro.FormatMessage(localizer, "en"));
    }

    [Fact]
    public void ExternalDirectory_HotLoadsCommunityKoreanPack_AndFallsBackMissingKeysToJapanese()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_locales_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var localizer = new HyperaLocalizer();
            using var reloadSignal = new ManualResetEventSlim(false);
            localizer.LocalesChanged += () => reloadSignal.Set();

            localizer.LoadExternalDirectory(tempDir, enableWatcher: true);
            Assert.False(localizer.HasLocale("ko"));
            reloadSignal.Reset();

            string koJson = """
                {
                  "_meta": {
                    "code": "ko",
                    "nativeName": "한국어",
                    "englishName": "Korean"
                  },
                  "nav.play": "플레이",
                  "diag.ERA1701": "함수 '@{0}'의 'IF' 블록이 닫히지 않았습니다 ('ENDIF' 누락)."
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "ko.json"), koJson);

            // Wait for FileSystemWatcher to finish loading ko.json (handle Linux inotify Created+Changed split)
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (!localizer.HasLocale("ko") && DateTime.UtcNow < deadline)
            {
                reloadSignal.Reset();
                if (!localizer.HasLocale("ko"))
                {
                    TimeSpan remaining = deadline - DateTime.UtcNow;
                    if (remaining > TimeSpan.Zero)
                    {
                        reloadSignal.Wait(remaining);
                    }
                }
            }

            if (!localizer.HasLocale("ko"))
            {
                localizer.ReloadExternalDirectory();
            }

            Assert.True(localizer.HasLocale("ko"));
            LocaleInfo? koInfo = localizer.GetLocaleInfo("ko");
            Assert.NotNull(koInfo);
            Assert.Equal("ko", koInfo.Code);
            Assert.Equal("한국어", koInfo.NativeName);
            Assert.Equal("Korean", koInfo.EnglishName);
            Assert.False(koInfo.IsBuiltIn);
            Assert.Contains(localizer.AvailableLocales, l => l.Code == "ko" && l.NativeName == "한국어");

            // Translated key uses ko.json
            Assert.Equal("플레이", localizer.Get("nav.play", "ko"));
            var diag = new Diagnostic("ERA1701", DiagnosticSeverity.Error, "fallback", default, "Test.erb", null, ["MAIN"]);
            Assert.Equal("함수 '@MAIN'의 'IF' 블록이 닫히지 않았습니다 ('ENDIF' 누락).", diag.FormatMessage(localizer, "ko"));

            // Missing key in ko.json falls back to Japanese (default fallback locale!)
            Assert.Equal("情報", localizer.Get("diag.severity.info", "ko"));
            Assert.Equal(localizer.Get("diag.ERA1426", "ja"), localizer.Get("diag.ERA1426", "ko"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ExternalDirectory_OverridesBuiltInKeys_WithoutLosingOtherKeys()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_locales_override_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            string zhOverride = """
                {
                  "_meta": {
                    "code": "zh-CN"
                  },
                  "diag.severity.error": "严重错误"
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "zh-CN.json"), zhOverride);

            using var localizer = new HyperaLocalizer();
            localizer.LoadExternalDirectory(tempDir, enableWatcher: false);

            Assert.Equal("严重错误", localizer.Get("diag.severity.error", "zh-CN"));
            Assert.Equal("警告", localizer.Get("diag.severity.warning", "zh-CN"));
            LocaleInfo? zhInfo = localizer.GetLocaleInfo("zh-CN");
            Assert.NotNull(zhInfo);
            Assert.True(zhInfo.IsBuiltIn);
            Assert.Equal("简体中文", zhInfo.NativeName);
            Assert.Equal("Simplified Chinese", zhInfo.EnglishName);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LocaleResolution_HandlesRegionTags_AndMalformedTemplatesSafely()
    {
        using var localizer = new HyperaLocalizer();

        Assert.Equal("error", localizer.Get("diag.severity.error", "en-US"));
        Assert.Equal("错误", localizer.Get("diag.severity.error", "zh-Hans"));
        Assert.Equal("エラー", localizer.Get("diag.severity.error", "ja-JP"));
        Assert.Equal("エラー", localizer.Get("diag.severity.error", "xx-UNKNOWN"));

        // Malformed format string must not throw FormatException
        localizer.LoadJsonOverlay("""{ "_meta": { "code": "broken" }, "diag.ERA1426": "Bad {0 template" }""");
        var diag = new Diagnostic("ERA1426", DiagnosticSeverity.Error, "fallback", default, null, null, ["FOO"]);
        Assert.Equal("Bad {0 template", diag.FormatMessage(localizer, "broken"));

        // Backward-compatible Diagnostic constructor leaves Arguments empty and ToString intact
        var legacy = new Diagnostic("ERA1001", DiagnosticSeverity.Error, "Legacy msg", SourceSpan.SingleLine(1, 2, 3, 4), "a.erb");
        Assert.True(legacy.Arguments.IsEmpty);
        Assert.Equal("a.erb(2,3): error ERA1001: Legacy msg", legacy.ToString());
    }

    [Fact]
    public void MergeJsonOverlay_MergesWithoutWipingExistingKeys_OverwritesMatches_AndPreservesMetadata()
    {
        using var localizer = new HyperaLocalizer();
        int changedCount = 0;
        localizer.LocalesChanged += () => changedCount++;

        // Merge into _builtIn with trivial/omitted metadata
        localizer.MergeJsonOverlay(
            """{ "_meta": { "code": "zh-CN" }, "settings.input.title": "输入设置", "app.play": "开始" }""",
            isBuiltIn: true);
        Assert.Equal(1, changedCount);
        Assert.Equal("输入设置", localizer.Get("settings.input.title", "zh-CN"));
        Assert.Equal("开始", localizer.Get("app.play", "zh-CN"));
        Assert.Equal("错误", localizer.Get("diag.severity.error", "zh-CN"));

        LocaleInfo zhInfo = localizer.GetLocaleInfo("zh-CN")!;
        Assert.Equal("简体中文", zhInfo.NativeName);
        Assert.Equal("Simplified Chinese", zhInfo.EnglishName);
        Assert.True(zhInfo.IsBuiltIn);

        // Second merge overwrites matching key, preserves earlier merged key + trivial name ignored
        localizer.MergeJsonOverlay(
            """{ "_meta": { "code": "zh-CN", "nativeName": "zh-CN", "englishName": "zh-CN" }, "app.play": "游玩", "nav.saves": "存档" }""",
            isBuiltIn: true);
        Assert.Equal(2, changedCount);
        Assert.Equal("输入设置", localizer.Get("settings.input.title", "zh-CN"));
        Assert.Equal("游玩", localizer.Get("app.play", "zh-CN"));
        Assert.Equal("存档", localizer.Get("nav.saves", "zh-CN"));
        Assert.Equal("简体中文", localizer.GetLocaleInfo("zh-CN")!.NativeName);
        Assert.Equal("Simplified Chinese", localizer.GetLocaleInfo("zh-CN")!.EnglishName);

        // Partial metadata merge updates NativeName without clobbering EnglishName
        localizer.MergeJsonOverlay(
            """{ "_meta": { "code": "zh-CN", "nativeName": "中文（简体）" }, "nav.admin": "管理" }""",
            isBuiltIn: true);
        Assert.Equal("中文（简体）", localizer.GetLocaleInfo("zh-CN")!.NativeName);
        Assert.Equal("Simplified Chinese", localizer.GetLocaleInfo("zh-CN")!.EnglishName);

        // External layer merges incrementally too, and invalid JSON is ignored without firing event
        localizer.MergeJsonOverlay("""{ "app.play": "外部游玩" }""", fallbackCode: "zh-CN", isBuiltIn: false);
        localizer.MergeJsonOverlay("""{ "nav.saves": "外部存档" }""", fallbackCode: "zh-CN", isBuiltIn: false);
        Assert.Equal("外部游玩", localizer.Get("app.play", "zh-CN"));
        Assert.Equal("外部存档", localizer.Get("nav.saves", "zh-CN"));
        Assert.Equal("输入设置", localizer.Get("settings.input.title", "zh-CN"));

        int beforeInvalid = changedCount;
        localizer.MergeJsonOverlay("{ not valid json", fallbackCode: "zh-CN", isBuiltIn: true);
        Assert.Equal(beforeInvalid, changedCount);
    }

    [Fact]
    public void MergeBuiltInResources_SupportsShortAndNestedMarkers_AndExternalWinsAfterReload()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"hypera_locales_merge_res_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var localizer = new HyperaLocalizer();
            int changedCount = 0;
            localizer.LocalesChanged += () => changedCount++;

            var fakeAsm = new FakeResourceAssembly(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                // No _meta.code — exercises ExtractCodeFromResourceName for both ".Locales." and ".Localization.Locales."
                ["FakeHost.Input.Locales.zh-CN.json"] = """{ "settings.input.title": "输入", "settings.input.reset": "重置" }""",
                ["FakeHost.Input.Locales.en.json"] = """{ "settings.input.title": "Input" }""",
                ["FakeHost.Web.Localization.Locales.zh-CN.json"] = """{ "app.play": "游玩" }""",
                ["FakeHost.Unrelated.zh-CN.json"] = """{ "ignored.key": "nope" }""",
                ["FakeHost.Input.Locales.readme.txt"] = "not json",
            });

            Assert.Equal(0, localizer.MergeBuiltInResources(fakeAsm, ".NoSuchMarker."));
            Assert.Equal(0, changedCount);

            int merged = localizer.MergeBuiltInResources(fakeAsm);
            Assert.Equal(3, merged);
            Assert.Equal(1, changedCount); // Rebuilt and notified exactly once

            Assert.Equal("输入", localizer.Get("settings.input.title", "zh-CN"));
            Assert.Equal("重置", localizer.Get("settings.input.reset", "zh-CN"));
            Assert.Equal("Input", localizer.Get("settings.input.title", "en"));
            Assert.Equal("游玩", localizer.Get("app.play", "zh-CN"));
            Assert.Equal("错误", localizer.Get("diag.severity.error", "zh-CN"));
            Assert.False(localizer.TryGetTemplate("ignored.key", "zh-CN", out _));
            Assert.Equal("简体中文", localizer.GetLocaleInfo("zh-CN")!.NativeName);
            Assert.Equal("Simplified Chinese", localizer.GetLocaleInfo("zh-CN")!.EnglishName);

            // External directory overrides Core + merged built-in packs, including after ReloadExternalDirectory()
            string extZh = """
                {
                  "_meta": { "code": "zh-CN" },
                  "diag.severity.error": "社区错误",
                  "settings.input.title": "社区输入",
                  "app.play": "社区游玩"
                }
                """;
            File.WriteAllText(Path.Combine(tempDir, "zh-CN.json"), extZh);
            localizer.LoadExternalDirectory(tempDir, enableWatcher: false);

            Assert.Equal("社区错误", localizer.Get("diag.severity.error", "zh-CN"));
            Assert.Equal("社区输入", localizer.Get("settings.input.title", "zh-CN"));
            Assert.Equal("社区游玩", localizer.Get("app.play", "zh-CN"));
            Assert.Equal("重置", localizer.Get("settings.input.reset", "zh-CN"));

            // Merging another built-in pack while external is mounted keeps external override on top
            localizer.MergeJsonOverlay("""{ "_meta": { "code": "zh-CN" }, "settings.input.title": "后合并内置", "standalone.ok": "好" }""", isBuiltIn: true);
            Assert.Equal("社区输入", localizer.Get("settings.input.title", "zh-CN"));
            Assert.Equal("好", localizer.Get("standalone.ok", "zh-CN"));

            localizer.ReloadExternalDirectory();
            Assert.Equal("社区错误", localizer.Get("diag.severity.error", "zh-CN"));
            Assert.Equal("社区输入", localizer.Get("settings.input.title", "zh-CN"));
            Assert.Equal("社区游玩", localizer.Get("app.play", "zh-CN"));
            Assert.Equal("重置", localizer.Get("settings.input.reset", "zh-CN"));
            Assert.Equal("好", localizer.Get("standalone.ok", "zh-CN"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void TryGetExactTemplate_ResolvesRequestedCultureOnly_WithoutJapaneseFallback()
    {
        using var localizer = new HyperaLocalizer();
        localizer.MergeJsonOverlay("""{ "_meta": { "code": "ja" }, "standalone.jaOnly": "日本語のみ" }""", isBuiltIn: true);
        localizer.MergeJsonOverlay("""{ "_meta": { "code": "en" }, "standalone.enOnly": "English only" }""", isBuiltIn: true);

        // TryGetTemplate retains backward-compatible fallback to "ja"
        Assert.True(localizer.TryGetTemplate("standalone.jaOnly", "en", out string fallbackJa));
        Assert.Equal("日本語のみ", fallbackJa);

        // TryGetExactTemplate does NOT implicitly fall back to "ja"
        Assert.False(localizer.TryGetExactTemplate("standalone.jaOnly", "en", out string missingEn));
        Assert.Equal(string.Empty, missingEn);
        Assert.False(localizer.TryGetExactTemplate("diag.severity.error", "xx-UNKNOWN", out _));
        Assert.False(localizer.TryGetExactTemplate("diag.severity.error", "", out _));
        Assert.False(localizer.TryGetExactTemplate("diag.severity.error", "   ", out _));
        Assert.False(localizer.TryGetExactTemplate("", "en", out _));

        // Exact & region-tag resolution works when key exists in target pack
        Assert.True(localizer.TryGetExactTemplate("standalone.enOnly", "en", out string exactEn));
        Assert.Equal("English only", exactEn);
        Assert.True(localizer.TryGetExactTemplate("standalone.enOnly", "en-US", out string regionEn));
        Assert.Equal("English only", regionEn);
        Assert.True(localizer.TryGetExactTemplate("diag.severity.error", "zh-Hans", out string regionZh));
        Assert.Equal("错误", regionZh);
    }

    private sealed class FakeResourceAssembly(IReadOnlyDictionary<string, string> resources) : Assembly
    {
        public override string[] GetManifestResourceNames() => [.. resources.Keys];

        public override Stream? GetManifestResourceStream(string name) =>
            resources.TryGetValue(name, out string? content)
                ? new MemoryStream(Encoding.UTF8.GetBytes(content))
                : null;
    }
}
