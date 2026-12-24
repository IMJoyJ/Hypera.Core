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
}
