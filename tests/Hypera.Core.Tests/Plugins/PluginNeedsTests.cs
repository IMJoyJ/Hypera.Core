using System.Globalization;
using System.Text;
using Hypera.Configuration;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Persistence;
using Hypera.Plugins;
using Xunit;

namespace Hypera.Tests.Plugins;

public sealed class PluginNeedsTests : IDisposable
{
    private const string Full = """
        "capabilities":{"network":["api.example.com","https://*.example.org","http://127.0.0.1:11434","config:endpoint"],"storage":true},
        "config":[
          {"key":"endpoint","type":"string","default":"https://api.example.com/v1","label":{"en":"Server","ja":"\u30b5\u30fc\u30d0\u30fc"},"description":"Where to ask"},
          {"key":"apiKey","type":"secret","label":"API key","hosts":["api.example.com","config:endpoint"]},
          {"key":"warmth","type":"int","default":70,"min":0,"max":200,"step":5},
          {"key":"voice","type":"bool","default":true},
          {"key":"tint","type":"color","default":"#ffd080"},
          {"key":"style","type":"enum","default":"short","values":[{"value":"short","label":"Short"},{"value":"long"}]}]
        """;

    private readonly LinkerTestKit _kit = new();

    public void Dispose() => _kit.Dispose();

    private static string Json(string fields, string engine = "6.1") =>
        $$"""{"schema":1,"id":"a","version":"1.0.0","engine":"{{engine}}",{{fields}}}""";

    private static PluginManifest Parsed(string fields)
    {
        bool isRead = PluginManifest.TryParse(Encoding.UTF8.GetBytes(Json(fields)), null, out PluginManifest? manifest, out var problems);
        Assert.Equal("", string.Join("\n", problems.Select(p => p.ToString())));
        Assert.True(isRead);
        return manifest!;
    }

    private static Diagnostic Refused(string json)
    {
        Assert.False(PluginManifest.TryParse(Encoding.UTF8.GetBytes(json), null, out _, out var problems));
        return Assert.Single(problems);
    }

    private static string Shown(PluginHosts hosts) => string.Join(
        " ",
        hosts.Listed.Select(h => $"{(h.IsSecure ? "s" : "p")}:{(h.CoversSubdomains ? "*." : "")}{h.Host}:{h.Port.ToString(CultureInfo.InvariantCulture)}")
            .Concat(hosts.FromConfig.Select(k => "config:" + k)));

    [Fact]
    public void AHost_ReadsEverySettingWithItsTextsLimitsAndChoices()
    {
        PluginManifest manifest = Parsed(Full);

        Assert.Equal(
            "endpoint String [https://api.example.com/v1]|apiKey Secret []|warmth Integer [70]|voice Boolean [1]|tint Color [#FFD080]|style Enum [short]",
            string.Join("|", manifest.Config.Select(f => $"{f.Key} {f.Kind} [{f.Default}]")));
        Assert.Equal(
            ["Server", "API key", null, null, null, null],
            manifest.Config.Select(f => f.Label?.For("en")));
        Assert.Equal("\u30b5\u30fc\u30d0\u30fc", manifest.Config[0].Label!.For("ja"));
        Assert.Equal("Where to ask", manifest.Config[0].Description!.For("ja"));
        Assert.Equal((0L, 200L, 5L), (manifest.Config[2].Minimum, manifest.Config[2].Maximum, manifest.Config[2].Step));
        Assert.Equal("short=Short,long=", string.Join(",", manifest.Config[5].Choices.Select(c => $"{c.Value}={c.Label?.For("en")}")));
        Assert.Equal("s:api.example.com:443 config:endpoint", Shown(manifest.Config[1].Hosts));
        Assert.Equal("s:api.example.com:443 s:*.example.org:443 p:127.0.0.1:11434 config:endpoint", Shown(manifest.Needs.Network));
        Assert.True(manifest.Needs.Storage);
    }

    [Fact]
    public void ASettingWithoutADefault_StartsEmptyOffOrAtTheNearestNumberToZero()
    {
        PluginManifest manifest = Parsed(
            "\"config\":[{\"key\":\"s\",\"type\":\"string\"},{\"key\":\"b\",\"type\":\"bool\"},{\"key\":\"i\",\"type\":\"int\"},"
            + "{\"key\":\"low\",\"type\":\"int\",\"min\":5,\"max\":9},{\"key\":\"high\",\"type\":\"int\",\"max\":-3}]");

        Assert.Equal(["", "0", "0", "5", "-3"], manifest.Config.Select(f => f.Default));
        Assert.Equal((long.MinValue, long.MaxValue, 1L), (manifest.Config[2].Minimum, manifest.Config[2].Maximum, manifest.Config[2].Step));
        Assert.True(manifest.Needs.Network.IsEmpty);
        Assert.False(manifest.Needs.Storage);
    }

    [Theory]
    [InlineData("en,ja,zh-CN", "ja", "ja")]
    [InlineData("en,ja,zh-CN", "JA", "ja")]
    [InlineData("en,ja,zh-CN", "ja-JP", "ja")]
    [InlineData("en,ja,zh-CN", "zh-CN", "zh-CN")]
    [InlineData("en,ja,zh-CN", "zh", "zh-CN")]
    [InlineData("en,zh-CN,zh", "zh-TW", "zh")]
    [InlineData("en,zh-CN", "zh-TW", "zh-CN")]
    [InlineData("ja,en", "fr", "en")]
    [InlineData("ja,en", null, "en")]
    [InlineData("ja,ko", "fr", "ja")]
    [InlineData("ko,ja", "fr", "ko")]
    public void AText_IsGivenInTheBestLanguageItHas(string languages, string? wanted, string expected)
    {
        string texts = string.Join(",", languages.Split(',').Select(l => $"\"{l}\":\"{l}\""));
        PluginManifest manifest = Parsed("\"config\":[{\"key\":\"s\",\"type\":\"string\",\"label\":{" + texts + "}}]");

        Assert.Equal(expected, manifest.Config[0].Label!.For(wanted));
    }

    [Theory]
    [InlineData("""{"key":"a","type":"bool"},{"key":"A","type":"int"}""", "HPX1017", "config[1].key", "\"A\"")]
    [InlineData("""{"key":"1a","type":"bool"}""", "HPX1011", "config[0].key", "\"1a\"")]
    [InlineData("""{"key":"a b","type":"bool"}""", "HPX1011", "config[0].key", "\"a b\"")]
    [InlineData("""{"type":"bool"}""", "HPX1002", "config[0].key", "{\"type\"")]
    [InlineData("""{"key":"","type":"bool"}""", "HPX1008", "config[0].key", "\"\"")]
    [InlineData("""{"key":"a"}""", "HPX1002", "config[0].type", "{\"key\"")]
    [InlineData("""{"key":"a","type":"float"}""", "HPX1025", "config[0].type", "\"float\"")]
    [InlineData("""{"key":"a","type":"Int"}""", "HPX1025", "config[0].type", "\"Int\"")]
    [InlineData("""{"key":"a","type":"bool","min":1}""", "HPX1026", "config[0].min", "1}")]
    [InlineData("""{"key":"a","type":"string","max":1}""", "HPX1026", "config[0].max", "1}")]
    [InlineData("""{"key":"a","type":"color","default":"#000000","step":1}""", "HPX1026", "config[0].step", "1}")]
    [InlineData("""{"key":"a","type":"int","values":[]}""", "HPX1026", "config[0].values", "[]")]
    [InlineData("""{"key":"a","type":"string","hosts":["a.example.com"]}""", "HPX1026", "config[0].hosts", "[\"a.")]
    [InlineData("""{"key":"a","type":"int","maxLength":5}""", "HPX1026", "config[0].maxLength", "5}")]
    [InlineData("""{"key":"a","type":"string","maxLength":0}""", "HPX1027", "config[0].maxLength", "0}")]
    [InlineData("""{"key":"a","type":"string","maxLength":32769}""", "HPX1027", "config[0].maxLength", "32769")]
    [InlineData("""{"key":"a","type":"string","maxLength":2,"default":"abc"}""", "HPX1027", "config[0].default", "\"abc")]
    [InlineData("""{"key":"a","type":"int","min":2,"max":1}""", "HPX1027", "config[0].max", "1}")]
    [InlineData("""{"key":"a","type":"int","min":"1"}""", "HPX1003", "config[0].min", "\"1\"")]
    [InlineData("""{"key":"a","type":"int","max":1.5}""", "HPX1003", "config[0].max", "1.5")]
    [InlineData("""{"key":"a","type":"int","step":0}""", "HPX1027", "config[0].step", "0}")]
    [InlineData("""{"key":"a","type":"int","step":-5}""", "HPX1027", "config[0].step", "-5")]
    [InlineData("""{"key":"a","type":"int","max":9,"default":10}""", "HPX1027", "config[0].default", "10")]
    [InlineData("""{"key":"a","type":"int","default":1.5}""", "HPX1027", "config[0].default", "1.5")]
    [InlineData("""{"key":"a","type":"int","default":"5"}""", "HPX1027", "config[0].default", "\"5\"")]
    [InlineData("""{"key":"a","type":"bool","default":1}""", "HPX1027", "config[0].default", "1}")]
    [InlineData("""{"key":"a","type":"string","default":null}""", "HPX1027", "config[0].default", "null")]
    [InlineData("""{"key":"a","type":"string","default":"x\u0000"}""", "HPX1027", "config[0].default", "\"x")]
    [InlineData("""{"key":"a","type":"color","default":"#FFF"}""", "HPX1027", "config[0].default", "\"#FFF\"")]
    [InlineData("""{"key":"a","type":"color","default":"#GGGGGG"}""", "HPX1027", "config[0].default", "\"#GG")]
    [InlineData("""{"key":"a","type":"color"}""", "HPX1002", "config[0].default", "{\"key\"")]
    [InlineData("""{"key":"a","type":"enum","values":[{"value":"x"}]}""", "HPX1002", "config[0].default", "{\"key\"")]
    [InlineData("""{"key":"a","type":"enum","default":"y","values":[{"value":"x"}]}""", "HPX1027", "config[0].default", "\"y\"")]
    [InlineData("""{"key":"a","type":"enum","default":"x"}""", "HPX1002", "config[0].values", "{\"key\"")]
    [InlineData("""{"key":"a","type":"enum"}""", "HPX1002", "config[0].values", "{\"key\"")]
    [InlineData("""{"key":"a","type":"enum","default":"x","values":[]}""", "HPX1027", "config[0].values", "[]")]
    [InlineData("""{"key":"a","type":"enum","default":"x","values":"x"}""", "HPX1003", "config[0].values", "\"x\"}")]
    [InlineData("""{"key":"a","type":"enum","default":"x","values":["x"]}""", "HPX1003", "config[0].values[0]", "\"x\"]")]
    [InlineData("""{"key":"a","type":"enum","default":"x","values":[{}]}""", "HPX1002", "config[0].values[0].value", "{}")]
    [InlineData("""{"key":"a","type":"enum","default":"x","values":[{"value":"x"},{"value":"x"}]}""", "HPX1017", "config[0].values[1].value", "\"x\"}]")]
    [InlineData("""{"key":"a","type":"secret","default":"k"}""", "HPX1028", "config[0].default", "\"k\"")]
    [InlineData("""{"key":"a","type":"secret","hosts":["config:none"]}""", "HPX1029", "config[0].hosts[0]", "\"config:none\"")]
    [InlineData("""{"key":"a","type":"secret","hosts":["https://a.example.com/v1"]}""", "HPX1024", "config[0].hosts[0]", "\"https:")]
    [InlineData("""{"key":"a","type":"bool","label":{"e_n":"x"}}""", "HPX1030", "config[0].label.e_n", "\"x\"")]
    [InlineData("""{"key":"a","type":"bool","label":{"en":"x","en":"y"}}""", "HPX1030", "config[0].label.en", "\"y\"")]
    [InlineData("""{"key":"a","type":"bool","description":{"j":"x"}}""", "HPX1030", "config[0].description.j", "\"x\"")]
    [InlineData("""{"key":"a","type":"bool","label":""}""", "HPX1008", "config[0].label", "\"\"")]
    [InlineData("""{"key":"a","type":"bool","label":{"en":"a\u202eb"}}""", "HPX1008", "config[0].label.en", "\"a")]
    [InlineData("""{"key":"a","type":"bool","description":7}""", "HPX1003", "config[0].description", "7}")]
    [InlineData("7", "HPX1003", "config[0]", "7]")]
    public void AWrongSetting_GivesOneProblemAtItsField(string settings, string code, string field, string at) =>
        AssertOneProblem(Json($"\"config\":[{settings}]"), code, field, at);

    [Theory]
    [InlineData("\"config\":{}", "HPX1003", "config", "{}")]
    [InlineData("\"capabilities\":[]", "HPX1003", "capabilities", "[]")]
    [InlineData("\"capabilities\":{\"storage\":\"yes\"}", "HPX1003", "capabilities.storage", "\"yes\"")]
    [InlineData("\"capabilities\":{\"network\":\"a.example.com\"}", "HPX1003", "capabilities.network", "\"a.")]
    [InlineData("\"capabilities\":{\"network\":[1]}", "HPX1003", "capabilities.network[0]", "1]")]
    [InlineData("\"capabilities\":{\"network\":[\"config:none\"]}", "HPX1029", "capabilities.network[0]", "\"config:none\"")]
    [InlineData("\"config\":[{\"key\":\"n\",\"type\":\"int\"}],\"capabilities\":{\"network\":[\"config:n\"]}", "HPX1029", "capabilities.network[0]", "\"config:n\"")]
    [InlineData("\"config\":[{\"key\":\"k\",\"type\":\"secret\"}],\"capabilities\":{\"network\":[\"config:k\"]}", "HPX1029", "capabilities.network[0]", "\"config:k\"")]
    [InlineData("\"config\":[{\"key\":\"Url\",\"type\":\"string\"}],\"capabilities\":{\"network\":[\"config:url\"]}", "HPX1029", "capabilities.network[0]", "\"config:url\"")]
    [InlineData("\"config\":[{\"key\":\"u\",\"type\":\"string\",\"default\":5}],\"capabilities\":{\"network\":[\"config:u\"]}", "HPX1027", "config[0].default", "5}")]
    [InlineData("\"config\":[{\"key\":\"u\",\"type\":\"strin\"}],\"capabilities\":{\"network\":[\"config:u\"]}", "HPX1025", "config[0].type", "\"strin\"")]
    [InlineData("\"config\":{},\"capabilities\":{\"network\":[\"config:u\"]}", "HPX1003", "config", "{},")]
    [InlineData("\"config\":[7],\"capabilities\":{\"network\":[\"config:u\"]}", "HPX1003", "config[0]", "7]")]
    public void AWrongCapability_GivesOneProblemAtItsField(string fields, string code, string field, string at) =>
        AssertOneProblem(Json(fields), code, field, at);

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("a..b")]
    [InlineData("*")]
    [InlineData("*.com")]
    [InlineData("*.127.0.0.1")]
    [InlineData("[::1")]
    [InlineData("ftp://a.example.com")]
    [InlineData("https://")]
    [InlineData("https://user@a.example.com")]
    [InlineData("a.example.com:0")]
    [InlineData("a.example.com:70000")]
    [InlineData("\\ud800.example.com")]
    [InlineData("LONG")]
    public void AWrongHost_GivesOneProblem_AndNoException(string host)
    {
        host = host == "LONG" ? new string('\u00e9', 5000) + ".example.com" : host;
        Diagnostic problem = Refused(Json($"\"capabilities\":{{\"network\":[\"{host}\"]}}"));

        Assert.Contains(problem.Code, (string[])["HPX1024", "HPX1001"]);
    }

    private static string Many(int count, Func<int, string> item) =>
        string.Join(",", Enumerable.Range(0, count).Select(item));

    private static string Setting(int i) => $$"""{"key":"k{{i.ToString(CultureInfo.InvariantCulture)}}","type":"bool"}""";

    private static string Host(int i) => $"\"h{i.ToString(CultureInfo.InvariantCulture)}.example.com\"";

    private static string Sized(string what, int size) => what switch
    {
        "settings" => $$"""
            "config":[{{Many(size, Setting)}}],"capabilities":{"network":["config:u"]}
            """,
        "hosts" => $$"""
            "capabilities":{"network":[{{Many(size, Host)}}]}
            """,
        "secret hosts" => $$"""
            "config":[{"key":"k","type":"secret","hosts":[{{Many(size, Host)}}]}]
            """,
        "choices" => $$"""
            "config":[{"key":"k","type":"enum","default":"v0","values":[{{Many(size, i => $"{{\"value\":\"v{i.ToString(CultureInfo.InvariantCulture)}\"}}")}}]}]
            """,
        "languages" => "\"config\":[{\"key\":\"k\",\"type\":\"bool\",\"label\":{"
            + Many(size, i => $"\"l{i.ToString(CultureInfo.InvariantCulture)}\":\"x\"") + "}}]",
        "key" => $$"""
            "config":[{"key":"{{new string('k', size)}}","type":"bool"}]
            """,
        "label" => $$"""
            "config":[{"key":"k","type":"bool","label":"{{new string('x', size)}}"}]
            """,
        "description" => $$"""
            "config":[{"key":"k","type":"bool","description":"{{new string('x', size)}}"}]
            """,
        "choice value" => $$"""
            "config":[{"key":"k","type":"enum","default":"{{new string('v', size)}}","values":[{"value":"{{new string('v', size)}}"}]}]
            """,
        "choice label" => $$"""
            "config":[{"key":"k","type":"enum","default":"v","values":[{"value":"v","label":"{{new string('x', size)}}"}]}]
            """,
        "text default" => $$"""
            "config":[{"key":"k","type":"string","default":"{{new string('x', size)}}"}]
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(what)),
    };

    [Theory]
    [InlineData("settings", 128, "HPX1009", "config")]
    [InlineData("hosts", 64, "HPX1009", "capabilities.network")]
    [InlineData("secret hosts", 64, "HPX1009", "config[0].hosts")]
    [InlineData("choices", 64, "HPX1009", "config[0].values")]
    [InlineData("languages", 32, "HPX1030", "config[0].label.l32")]
    [InlineData("key", 128, "HPX1008", "config[0].key")]
    [InlineData("label", 80, "HPX1008", "config[0].label")]
    [InlineData("description", 512, "HPX1008", "config[0].description")]
    [InlineData("choice value", 128, "HPX1008", "config[0].values[0].value")]
    [InlineData("choice label", 80, "HPX1008", "config[0].values[0].label")]
    [InlineData("text default", 32 * 1024, "HPX1027", "config[0].default")]
    public void AManifest_HoldsSoMuchAndNoMore(string what, int most, string code, string field)
    {
        string allowed = Sized(what, most).Replace("\"config:u\"", "", StringComparison.Ordinal);
        Parsed(allowed);

        Diagnostic problem = Refused(Json(Sized(what, most + 1)));

        Assert.Equal((code, field), (problem.Code, problem.Arguments[0]));
    }

    [Theory]
    [InlineData("\"config\":[]", "config")]
    [InlineData("\"capabilities\":{}", "capabilities")]
    public void AnEngine60Plugin_CannotAskForSettingsOrCapabilities(string fields, string field)
    {
        Diagnostic problem = Refused(Json(fields, "6.0"));

        Assert.Equal(("HPX1019", field), (problem.Code, problem.Arguments[0]));
        Assert.Contains("6.1", problem.FormatMessage(HyperaLocalizer.Default, "en"), StringComparison.Ordinal);
        Parsed(fields);
    }

    private static void AssertOneProblem(string json, string code, string field, string at)
    {
        Diagnostic problem = Refused(json);

        Assert.Equal((code, field), (problem.Code, problem.Arguments[0]));
        Assert.Equal(1, problem.Span.StartLine);
        Assert.StartsWith(at, json[(problem.Span.StartColumn - 1)..], StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("LOCAL = HPR_HTTP(\"GET\", \"https://api.example.com/\")", "HPX1145", "HPR_HTTP")]
    [InlineData("HPR_STORE_LOAD \"a\"", "HPX1146", "HPR_STORE_LOAD")]
    [InlineData("HPR_STORE_LIST", "HPX1146", "HPR_STORE_LIST")]
    [InlineData("PRINTFORML {HPR_CFG_GET(\"nothing\")}", "HPX1147", "nothing")]
    [InlineData("PRINTFORML {HPR_CFG_GET(\"Warmth\")}", "HPX1147", "Warmth")]
    [InlineData("PRINTFORML {HPR_CFG_GET(\"endpoint\")}", "HPX1148", "endpoint")]
    [InlineData("PRINTFORML %HPR_CFG_GETS(\"warmth\")%", "HPX1148", "warmth")]
    [InlineData("PRINTFORML %HPR_CFG_GETS(\"key\")%", "HPX1148", "key")]
    [InlineData("HPR_HTTP_SECRET LOCAL, \"A\", \"\", \"nothing\"", "HPX1149", "nothing")]
    [InlineData("HPR_HTTP_SECRET LOCAL, \"A\", \"\", \"warmth\"", "HPX1149", "warmth")]
    public void CodeThatCannotWork_IsFoundWhenThePluginIsBuilt_WhereItStands(string line, string code, string named)
    {
        PluginLoadResult loaded = _kit.Open("alice.cfg", "@H\nPRINTL first\n" + line + "\n", ["GO()=H"], fields: Checked);

        Diagnostic problem = Assert.Single(loaded.Problems);
        Assert.Equal((code, 3), (problem.Code, problem.Span.StartLine));
        Assert.EndsWith("main.ERB", problem.FilePath, StringComparison.Ordinal);
        Assert.Contains($"'{named}'", problem.FormatMessage(HyperaLocalizer.Default, "en"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PRINTFORML {HPR_CFG_GET(\"style\")} %HPR_CFG_GETS(\"style\")% {HPR_CFG_GET(\"key\")} {HPR_CFG_GET(\"warmth\")} %HPR_CFG_GETS(\"endpoint\")%")]
    [InlineData("PRINTFORML {HPR_CFG_GET(LOCALS)} %HPR_CFG_GETS(\"no\" + LOCALS)%")]
    [InlineData("LOCALS = nothing\nPRINTFORML {HPR_CFG_GET(\"warm\" + \"th\")}")]
    [InlineData("HPR_HTTP_SECRET LOCAL, \"warmth\", \"warmth\", \"key\"")]
    public void CodeThatMayWork_IsLeftAlone(string line) =>
        Assert.Empty(_kit.Open("alice.cfg", "@H\n" + line + "\n", ["GO()=H"], fields: Checked).Problems);

    [Theory]
    [InlineData("HPR_STORE_LOAD \"a\"", "HPX1146")]
    [InlineData("LOCAL = HPR_HTTP(\"GET\", \"https://api.example.com/\")", "HPX1145")]
    public void APackage_ThatDoesNotSayWhatItsCodeNeeds_IsRefused(string line, string code)
    {
        byte[] bytecode = BytecodeSerializer.Serialize(LinkerTestKit.Module(CompilerOptions.Default, "@H\n" + line + "\n"));
        byte[] package = LinkerTestKit.Hpx(Encoding.UTF8.GetBytes(PluginTestDirectory.Manifest("a.b", instructions: "")), bytecode);

        PluginLoadResult loaded = PluginPackage.Open(new MemoryStream(package), "a.hpx");

        Assert.Null(loaded.Package);
        Assert.Equal(code, Assert.Single(loaded.Problems).Code);
    }

    private const string Checked = """
        "config":[{"key":"endpoint","type":"string"},{"key":"key","type":"secret"},{"key":"warmth","type":"int"},
        {"key":"style","type":"enum","default":"a","values":[{"value":"a"}]}]
        """;
}
