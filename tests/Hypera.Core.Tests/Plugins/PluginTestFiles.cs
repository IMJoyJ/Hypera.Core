using System.Text;
using Hypera.Plugins;

namespace Hypera.Tests.Plugins;

/// <summary>A temporary directory in which tests lay out plugin folders.</summary>
internal sealed class PluginTestDirectory : IDisposable
{
    public PluginTestDirectory()
    {
        Root = Path.Combine(Path.GetTempPath(), "hpx-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Root);
    }

    public string Root { get; }

    public string Sub(string name)
    {
        string path = Path.Combine(Root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    public static string Manifest(string id, string version = "1.0.0", int priority = 0, string engine = "6.0", string? instructions = null) =>
        $$"""
        {"schema":1,"id":"{{id}}","version":"{{version}}","engine":"{{engine}}","priority":{{priority}},
         "instructions":[{{instructions ?? """{"name":"FADE","params":["INT color","INT ms?"],"handler":"FADE_MAIN"}"""}}]}
        """;

    public const string Script = "@FADE_MAIN(ARG, ARG:1)\nRESULT = ARG + ARG:1\n";

    public static string Plugin(string parent, string folder, string manifest, string script = Script)
    {
        string root = Path.Combine(parent, folder);
        Directory.CreateDirectory(Path.Combine(root, "ERB"));
        File.WriteAllText(Path.Combine(root, "plugin.json"), manifest, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(root, "ERB", "main.ERB"), script, new UTF8Encoding(true));
        return root;
    }

    public void Dispose() => Directory.Delete(Root, recursive: true);
}
