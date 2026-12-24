using System.Text;
using Hypera.Persistence;
using Hypera.Runtime;
using Hypera.VirtualFs;

namespace Hypera.Tests.Persistence;

/// <summary>
/// A folder of frozen <c>.heb</c> samples that every later engine must load and run with the same result. Each
/// sample is a folder holding <c>game.heb</c>, <c>expected.txt</c> and, if the game needs them, its <c>CSV</c> files.
/// </summary>
internal static class HebCorpus
{
    private const string Bytecode = "game.heb";
    private const string Expected = "expected.txt";

    /// <summary>Compiles the game in <paramref name="gameDirectory"/> into a new sample.</summary>
    public static void Add(string corpusDirectory, string name, string gameDirectory)
    {
        string sample = Path.Combine(corpusDirectory, name);
        if (Path.Exists(sample))
        {
            throw new InvalidOperationException($"Sample '{name}' exists. Samples are never changed or regenerated.");
        }

        byte[] heb;
        string fromSource;
        using (HyperaGameHost host = HyperaGameHost.LoadFromDirectory(gameDirectory, Options()))
        {
            heb = BytecodeSerializer.Serialize(host.Module);
            fromSource = Output(host);
        }

        if (fromSource.EndsWith($"[{EngineStepStatus.Faulted}]\n", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Game '{name}' faults, so there is nothing to freeze:\n{fromSource}");
        }

        Directory.CreateDirectory(sample);
        File.WriteAllBytes(Path.Combine(sample, Bytecode), heb);
        string csv = Path.Combine(gameDirectory, "CSV");
        if (Directory.Exists(csv))
        {
            foreach (string file in Directory.EnumerateFiles(csv, "*", SearchOption.AllDirectories))
            {
                string target = Path.Combine(sample, "CSV", Path.GetRelativePath(csv, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
        }

        // What is frozen is what the source does; a file that behaves otherwise is a defect, not a new truth.
        string fromFile = Run(sample);
        if (fromFile != fromSource)
        {
            Directory.Delete(sample, recursive: true);
            throw new InvalidOperationException($"Game '{name}' runs differently from its .heb:\n{fromSource}\n--- file\n{fromFile}");
        }

        File.WriteAllText(Path.Combine(sample, Expected), fromSource, new UTF8Encoding(false));
    }

    /// <summary>Returns one message for every sample that no longer loads or no longer prints what it did.</summary>
    public static List<string> Verify(string corpusDirectory)
    {
        var failures = new List<string>();
        foreach (string sample in Directory.EnumerateDirectories(corpusDirectory).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(sample);
            try
            {
                string expected = File.ReadAllText(Path.Combine(sample, Expected)).ReplaceLineEndings("\n");
                string actual = Run(sample);
                if (actual != expected)
                {
                    failures.Add($"{name}: expected\n{expected}\nbut got\n{actual}");
                }
            }
            catch (Exception ex)
            {
                failures.Add($"{name}: {ex.Message}");
            }
        }

        return failures;
    }

    private static string Run(string sample)
    {
        using HyperaGameHost host = HyperaGameHost.LoadFromHebFile(Path.Combine(sample, Bytecode), Options());
        return Output(host);
    }

    private static string Output(HyperaGameHost host)
    {
        for (int i = 0; i < 100 && host.Engine.Status is EngineStepStatus.Running or EngineStepStatus.Yielded; i++)
        {
            host.Engine.Step(500_000);
        }

        return string.Join('\n', host.Engine.ConsoleBuffer.GetAllPlainTextLines()) + $"\n[{host.Engine.Status}]\n";
    }

    private static HyperaGameLoadOptions Options() => new()
    {
        AutoStartSystemFlow = true,
        RandomSeed = 1,
        WritableStorage = new InMemoryWritableStorage(),
    };
}
