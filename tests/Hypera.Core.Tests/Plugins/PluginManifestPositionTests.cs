using Xunit;
using Hypera.Diagnostics;
using Hypera.Localization;
using Hypera.Plugins;

namespace Hypera.Tests.Plugins;

/// <summary>A problem in <c>plugin.json</c> says where in that file it is.</summary>
public sealed class PluginManifestPositionTests : IDisposable
{
    private readonly PluginTestDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Theory]
    // Wrong JSON: a comma is missing before the second field.
    [InlineData("{\n  \"schema\": 1\n  \"id\": \"a\"\n}", "HPX1001", 3, 3)]
    // Wrong value: the value.
    [InlineData("{\"schema\":1,\n \"id\":\"Bad Id\",\"version\":\"1.0.0\",\"engine\":\"6.0\"}", "HPX1005", 2, 7)]
    // A missing field: the object that should have it.
    [InlineData("{\"schema\":1,\"id\":\"a\",\"version\":\"1.0.0\",\"engine\":\"6.0\",\n \"instructions\":[\n  {\"name\":\"X\"}]}", "HPX1002", 3, 3)]
    // Columns count characters, not bytes.
    [InlineData("{\"schema\":1,\"id\":\"a\",\"version\":\"1.0.0\",\"engine\":\"6.0\",\n\"name\":\"雪雪\",\"priority\":\"high\"}", "HPX1003", 2, 24)]
    [InlineData("{\"schema\":1,\"id\":\"a\",\"version\":\"1.0.0\",\"engine\":\"6.0\",\"instructions\":[{\"name\":\"X\",\"handler\":\"H\",\n \"params\":[\"INT a\",\n  \"NUM b\"]}]}", "HPX1014", 3, 3)]
    public void ProblemPointsAtLineAndColumn(string json, string code, int line, int column)
    {
        string root = PluginTestDirectory.Plugin(_dir.Root, "p", json);

        Diagnostic problem = Assert.Single(PluginPackage.Open(root).Problems, p => p.Code == code);

        Assert.Equal(PluginPackage.ManifestPath(root), problem.FilePath);
        Assert.Equal((line, column), (problem.Span.StartLine, problem.Span.StartColumn));
        foreach (string language in (string[])["en", "ja", "zh-CN"])
        {
            Assert.Contains($"plugin.json({line},{column}): ", problem.FormatFull(HyperaLocalizer.Default, language), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ProblemWithAHandler_PointsAtTheHandlerField()
    {
        string manifest = PluginTestDirectory.Manifest("a.b", instructions: "\n{\"name\":\"FADE\",\n \"handler\":\"NOPE\"}");
        string root = PluginTestDirectory.Plugin(_dir.Root, "p", manifest);

        Diagnostic problem = Assert.Single(PluginPackage.Open(root).Problems, p => p.Code == "HPX1120");

        Assert.EndsWith("p/plugin.json", problem.FilePath!.Replace('\\', '/'), StringComparison.Ordinal);
        Assert.Equal((4, 12), (problem.Span.StartLine, problem.Span.StartColumn));
    }

    [Theory]
    [InlineData("\"returns\":\"FLOAT\",\"params\":[]")]
    [InlineData("\"params\":[\"FLOAT x\"]")]
    public void APluginForANewerInterface_IsReportedAsThatAndNotByItsNewFields(string members)
    {
        string manifest = PluginTestDirectory.Manifest(
            "a.b", engine: "7.0", instructions: "{\"name\":\"GO\",\"handler\":\"A\"," + members + "}");

        Assert.False(PluginManifest.TryParse(System.Text.Encoding.UTF8.GetBytes(manifest), "p", out _, out var problems));

        Diagnostic problem = Assert.Single(problems);
        Assert.Equal(("HPX1201", DiagnosticSeverity.Error), (problem.Code, problem.Severity));
        Assert.Contains("7.0", problem.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LongUnknownFieldWithManyItems_CostsMemoryInProportionToTheFile()
    {
        string name = new('n', 8_000);
        string json = "{\"schema\":1,\"id\":\"a\",\"version\":\"1.0.0\",\"engine\":\"6.0\",\n \"" + name + "\":["
            + string.Join(",", Enumerable.Repeat("0", 8_000)) + "]}";
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
        long before = GC.GetAllocatedBytesForCurrentThread();

        Assert.True(PluginManifest.TryParse(bytes, "p", out _, out var problems));

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 16L << 20);
        Diagnostic warning = Assert.Single(problems);
        Assert.Equal(("HPX1016", 2, 2), (warning.Code, warning.Span.StartLine, warning.Span.StartColumn));
    }
}
