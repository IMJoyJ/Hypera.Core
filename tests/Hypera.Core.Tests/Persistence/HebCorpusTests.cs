using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;
using System.Runtime.CompilerServices;

namespace Hypera.Tests.Persistence;

public sealed class HebCorpusTests
{
    [Fact]
    public void EverySampleStillLoadsAndPlaysTheSame()
    {
        string corpus = Path.Combine(AppContext.BaseDirectory, "Fixtures", "HebCorpus");
        List<string> failures = Directory.Exists(corpus) ? HebCorpus.Verify(corpus) : [];
        failures.AddRange(Directory.EnumerateDirectories(GamesDirectory())
            .Select(static game => Path.GetFileName(game))
            .Where(name => !Directory.Exists(Path.Combine(corpus, name)))
            .Order(StringComparer.Ordinal)
            .Select(static name => $"{name}: the test game has no sample."));
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }

    /// <summary>
    /// Plays every test game from its folder and from its compiled-only package, and then checks that the sample
    /// made of it repeats itself, so that the samples can be written at any time.
    /// </summary>
    [Theory]
    [MemberData(nameof(Games))]
    public void EveryTestGamePlaysTheSameFromItsPackage(string name)
    {
        string corpus = Directory.CreateTempSubdirectory("hypera_corpus_").FullName;
        try
        {
            HebCorpus.Add(corpus, name, Path.Combine(GamesDirectory(), name));
            Assert.Empty(HebCorpus.Verify(corpus));
        }
        finally
        {
            Directory.Delete(corpus, recursive: true);
        }
    }

    /// <summary>
    /// What the samples do not execute, a later engine can change without a test noticing. A new instruction of the
    /// bytecode therefore needs a test game that uses it.
    /// </summary>
    [Fact]
    public void TheTestGamesUseEveryInstructionOfTheBytecodeThatCanBePublished()
    {
        var used = new HashSet<OpCode>();
        string work = Directory.CreateTempSubdirectory("hypera_opcodes_").FullName;
        try
        {
            foreach (string game in Directory.EnumerateDirectories(GamesDirectory()))
            {
                string package = Path.Combine(work, Path.GetFileName(game) + ".hep");
                HebCorpus.Pack(game, package);
                using var archive = new HepArchiveVfs(package);
                used.UnionWith(BytecodeSerializer.Deserialize(archive.ReadAllBytes("game.heb").AsSpan())
                    .Instructions.Select(static i => i.Op));
            }
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }

        Assert.Equal(string.Join(" ", NotUsed), string.Join(" ", Enum.GetValues<OpCode>().Where(op => !used.Contains(op))));
    }

    // No script that the compiler was found to translate into these.
    private static readonly OpCode[] NotUsed =
    [
        OpCode.Nop,
        OpCode.Halt,
        OpCode.MoveStr,
        OpCode.StrFormAppendFormatted,
        OpCode.StoreCharaInt1DImm,
        OpCode.BindRefSlot,
        OpCode.CallSharpPlugin,
        OpCode.CallBase,
        OpCode.YieldFrame,
        OpCode.PrintImg,
        OpCode.PrintShape,
        OpCode.GraphicsCreate,
        OpCode.GraphicsDispose,
        OpCode.GraphicsClear,
        OpCode.GraphicsDrawSprite,
        OpCode.GraphicsDrawText,
        OpCode.GraphicsDrawRect,
        OpCode.GraphicsCompose,
        OpCode.SpriteCreate,
        OpCode.SpriteDispose,
        OpCode.CbgSetGraphics,
        OpCode.CbgSetButtonMap,
        OpCode.CbgSetSprite,
        OpCode.CbgClear,
        OpCode.DynamicEvalExprInt,
        OpCode.DynamicEvalExprStr,
    ];

    public static TheoryData<string> Games() =>
        new(Directory.EnumerateDirectories(GamesDirectory()).Select(static d => Path.GetFileName(d)).Order(StringComparer.Ordinal));

    /// <summary>
    /// The switch that writes the samples into the source tree. Run once, when everything that changes what a
    /// file does is merged:
    /// <code>HYPERA_HEB_CORPUS_BUILD=1 dotnet test tests/Hypera.Core.Tests -c Release --filter HebCorpusTests.BuildTheSamples</code>
    /// It adds the test games that have no sample yet. <c>HYPERA_HEB_CORPUS_ADD</c> names one more game folder,
    /// of which a sample with the folder's name is made. An existing sample is never written again.
    /// </summary>
    [Fact]
    public void BuildTheSamples()
    {
        string corpus = Path.Combine(FixturesDirectory(), "HebCorpus");
        if (Environment.GetEnvironmentVariable("HYPERA_HEB_CORPUS_BUILD") == "1")
        {
            foreach (string game in Directory.EnumerateDirectories(GamesDirectory()).Order(StringComparer.Ordinal))
            {
                string name = Path.GetFileName(game);
                if (!Directory.Exists(Path.Combine(corpus, name)))
                {
                    HebCorpus.Add(corpus, name, game);
                }
            }
        }

        string? one = Environment.GetEnvironmentVariable("HYPERA_HEB_CORPUS_ADD");
        if (!string.IsNullOrEmpty(one))
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(one));
            HebCorpus.Add(corpus, Path.GetFileName(full), full);
        }
    }

    [Fact]
    public void Harness_ReportsChangedColorsAndButtons()
    {
        string work = Directory.CreateTempSubdirectory("hypera_corpus_").FullName;
        try
        {
            string game = Path.Combine(work, "game");
            string corpus = Path.Combine(work, "corpus");
            Directory.CreateDirectory(Path.Combine(game, "ERB"));
            File.WriteAllText(
                Path.Combine(game, "ERB", "MAIN.ERB"),
                "@SYSTEM_TITLE\nSETCOLOR 0x00FF00\nSETBGCOLOR 0x000080\nPRINTBUTTON \"go\", 7\nPRINTL\nQUIT\n");

            HebCorpus.Add(corpus, "looks", game);

            string expected = File.ReadAllText(Path.Combine(corpus, "looks", "expected.txt"));
            Assert.Contains("[looks on 000080FF]", expected, StringComparison.Ordinal);
            Assert.Contains("Left: [Text 00FF00FF 00000000 Regular button 7 'go']", expected, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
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
            File.WriteAllText(Path.Combine(game, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTFORML sample {6 * 7}\nQUIT\n");

            HebCorpus.Add(corpus, "answer", game);
            Assert.Empty(HebCorpus.Verify(corpus));

            string expected = Path.Combine(corpus, "answer", "expected.txt");
            Assert.Contains("sample 42", File.ReadAllText(expected));
            byte[] frozen = File.ReadAllBytes(Path.Combine(corpus, "answer", "game.hep"));

            File.WriteAllText(Path.Combine(game, "ERB", "MAIN.ERB"), "@SYSTEM_TITLE\nPRINTL changed\nQUIT\n");
            Assert.Throws<InvalidOperationException>(() => HebCorpus.Add(corpus, "answer", game));
            Assert.Equal(frozen, File.ReadAllBytes(Path.Combine(corpus, "answer", "game.hep")));

            File.WriteAllText(expected, "something else\n");
            Assert.StartsWith("answer:", Assert.Single(HebCorpus.Verify(corpus)));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    private static string GamesDirectory() => Path.Combine(FixturesDirectory(), "HebGames");

    private static string FixturesDirectory([CallerFilePath] string thisFile = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "Fixtures"));
}
