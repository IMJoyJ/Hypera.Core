using Xunit;
using System.Runtime.CompilerServices;

namespace Hypera.Tests.Persistence;

public sealed class HebCorpusTests
{
    [Fact]
    public void EverySampleStillLoadsAndPrintsTheSame()
    {
        string corpus = Path.Combine(AppContext.BaseDirectory, "Fixtures", "HebCorpus");
        List<string> failures = Directory.Exists(corpus) ? HebCorpus.Verify(corpus) : [];
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// The switch that adds a sample: set <c>HYPERA_HEB_CORPUS_ADD</c> to a game folder and run this test. The
    /// sample is named after the folder and written into the source tree. Existing samples are refused.
    /// </summary>
    [Fact]
    public void AddSampleWhenAsked()
    {
        string? game = Environment.GetEnvironmentVariable("HYPERA_HEB_CORPUS_ADD");
        if (string.IsNullOrEmpty(game))
        {
            return;
        }

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(game));
        HebCorpus.Add(SourceCorpusDirectory(), Path.GetFileName(full), full);
    }

    [Fact]
    public void Harness_ReportsChangedOutput_AndRefusesToTouchAnExistingSample()
    {
        string work = Directory.CreateTempSubdirectory("hypera_corpus_").FullName;
        try
        {
            string game = Path.Combine(work, "game");
            string corpus = Path.Combine(work, "corpus");
            Directory.CreateDirectory(Path.Combine(game, "ERB"));
            Directory.CreateDirectory(corpus);
            File.WriteAllText(Path.Combine(game, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTFORML sample {6 * 7}\nQUIT\n");

            HebCorpus.Add(corpus, "answer", game);
            Assert.Empty(HebCorpus.Verify(corpus));

            string expected = Path.Combine(corpus, "answer", "expected.txt");
            Assert.Contains("sample 42", File.ReadAllText(expected));
            byte[] frozen = File.ReadAllBytes(Path.Combine(corpus, "answer", "game.heb"));

            File.WriteAllText(Path.Combine(game, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL changed\nQUIT\n");
            Assert.Throws<InvalidOperationException>(() => HebCorpus.Add(corpus, "answer", game));
            Assert.Equal(frozen, File.ReadAllBytes(Path.Combine(corpus, "answer", "game.heb")));

            File.WriteAllText(expected, "something else\n");
            Assert.StartsWith("answer:", Assert.Single(HebCorpus.Verify(corpus)));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string SourceCorpusDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "Fixtures", "HebCorpus"));
}
