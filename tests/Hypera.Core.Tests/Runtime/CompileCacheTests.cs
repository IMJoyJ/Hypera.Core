using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Hypera.Configuration;
using Hypera.Data;
using Hypera.Persistence;
using Hypera.Persistence.Replay;
using Hypera.Runtime;
using Hypera.Runtime.Replay;
using Hypera.Tests.Plugins;
using Xunit;

namespace Hypera.Tests.Runtime;

public sealed class CompileCacheTests : IDisposable
{
    private const string Script = "@MAIN\nINPUT\nA = RESULT\nA == 3\n"
        + "B = SHARED:0 + FLAG:apple + START\nSAVEDATA 1, \"x\"\nPRINTFORML {A} {B} {GETNUM(FLAG, \"ringo\")}\nINPUT\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "hycc-" + Guid.NewGuid().ToString("N"));
    private readonly MemoryCache _cache = new();

    public CompileCacheTests()
    {
        Write("ERB/MAIN.ERB", Script);
        Write("ERB/OTHER.ERB", "@OTHER\nRETURN 0\n");
        Write("ERB/HEAD.ERH", "#DIM START = 40\n#DIM SHARED, 4\n");
        Write("csv/GameBase.csv", "\u30b3\u30fc\u30c9,77\n\u30d0\u30fc\u30b8\u30e7\u30f3,1000\n");
        Write("csv/FLAG.csv", "1,apple\n");
        Write("csv/FLAG.als", "1,ringo\n");
        Write("csv/SHARED.erd", "0,first\n");
        Write("emuera.config", "\uFEFF\u5927\u6587\u5b57\u5c0f\u6587\u5b57\u306e\u9055\u3044\u3092\u7121\u8996\u3059\u308b:YES\n");
    }

    private string Game => Path.Combine(_root, "game");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private void Write(string path, string text)
    {
        string full = Path.Combine(Game, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
    }

    private HyperaGameHost Load(ICompileCache? cache, HyperaGameLoadOptions? options = null, string? game = null) =>
        HyperaGameHost.LoadFromDirectory(game ?? Game, new HyperaGameLoadOptions
        {
            CompileCache = cache,
            RandomSeed = 1,
            SaveDirectory = Path.Combine(_root, "saves-" + Guid.NewGuid().ToString("N")),
            CompilerOptionsOverride = options?.CompilerOptionsOverride,
            IsDebugMode = options?.IsDebugMode ?? false,
            EngineBuild = options?.EngineBuild,
        });

    private bool Hits(HyperaGameLoadOptions? options = null)
    {
        using HyperaGameHost host = Load(_cache, options);
        return host.LoadedFromCompileCache;
    }

    private static void Answer(HyperaGameHost host, long value)
    {
        host.Engine.SubmitInput(new InputResponse(host.Engine.PendingInputRequest!.GenerationId, IntValue: value));
        host.Engine.Step(2_000_000);
    }

    [Fact]
    public void TheSecondStart_ReadsTheCache_AndIsTheSameGame()
    {
        using HyperaGameHost plain = Load(cache: null);
        using HyperaGameHost first = Load(_cache);
        using HyperaGameHost second = Load(_cache);

        Assert.False(plain.LoadedFromCompileCache);
        Assert.False(first.LoadedFromCompileCache);
        Assert.True(second.LoadedFromCompileCache);
        Assert.False(second.LoadedFromPrebuiltBytecode);
        Assert.Equal(plain.GameFingerprint, first.GameFingerprint);
        Assert.Equal(plain.GameFingerprint, second.GameFingerprint);
        Assert.Equal(plain.Module.CompilerOptions, second.Module.CompilerOptions);
        Assert.Contains(plain.CompilationDiagnostics, static d => d.Code == "ERA1555");
        Assert.Equal(
            plain.CompilationDiagnostics.Select(static d => (d.ToString(), d.MessageKey, d.RawLineText, string.Join('|', d.Arguments))),
            second.CompilationDiagnostics.Select(static d => (d.ToString(), d.MessageKey, d.RawLineText, string.Join('|', d.Arguments))));

        var seen = new List<(string, string)>();
        foreach (HyperaGameHost host in new[] { plain, second })
        {
            LinkerTestKit.Start(host);
            Answer(host, 5);
            seen.Add((
                LinkerTestKit.Output(host.Engine),
                Convert.ToHexString(SHA256.HashData(host.SaveDirectory!.ReadAllBytes("save01.sav")))));
        }

        Assert.Contains("3 40 1", seen[0].Item1);
        Assert.Equal(seen[0].Item1, seen[1].Item1);
        Assert.Equal(seen[0].Item2, seen[1].Item2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StatesAndReplays_CrossBetweenACompiledAndACachedStart(bool recordOnCached)
    {
        using HyperaGameHost compiled = Load(_cache);
        using HyperaGameHost cached = Load(_cache);
        Assert.True(cached.LoadedFromCompileCache);
        HyperaGameHost source = recordOnCached ? cached : compiled;
        HyperaGameHost target = recordOnCached ? compiled : cached;

        LinkerTestKit.Start(source);
        ReplayTape tape;
        byte[] state;
        using (var recorder = new ReplayRecorder(source.Engine))
        {
            Answer(source, 7);
            state = source.Engine.ExportSaveState();
            tape = ReplayCodec.Deserialize(ReplayCodec.Serialize(recorder.BuildTape()));
        }

        LinkerTestKit.Start(target);
        using (var player = new ReplayPlayer(target.Engine, tape))
        {
            ReplayRunResult result = player.RunToEnd();
            Assert.True(result.Succeeded, result.Divergence?.ToString());
        }

        SaveStateRestoreResult restored = target.Engine.ImportSaveState(state);
        Assert.True(restored.Succeeded, restored.ToString());
    }

    [Theory]
    [InlineData("change", "ERB/MAIN.ERB")]
    [InlineData("change", "ERB/HEAD.ERH")]
    [InlineData("change", "csv/FLAG.csv")]
    [InlineData("change", "csv/FLAG.als")]
    [InlineData("change", "csv/SHARED.erd")]
    [InlineData("change", "csv/GameBase.csv")]
    [InlineData("change", "emuera.config")]
    [InlineData("add", "ERB/NEW.ERB")]
    [InlineData("add", "ERB/NEW.ERH")]
    [InlineData("add", "csv/CFLAG.csv")]
    [InlineData("rename", "ERB/OTHER.ERB")]
    [InlineData("remove", "ERB/OTHER.ERB")]
    [InlineData("remove", "csv/FLAG.als")]
    public void AFileThatIsChangedAddedRenamedOrRemoved_MissesTheCache(string what, string path)
    {
        if (path == "csv/FLAG.als" && what == "remove")
        {
            Write("ERB/MAIN.ERB", Script.Replace("{GETNUM(FLAG, \"ringo\")}", ""));
        }

        Assert.False(Hits());
        Assert.True(Hits());
        string full = Path.Combine(Game, path);
        switch (what)
        {
            case "change":
                string more = path switch
                {
                    "ERB/MAIN.ERB" => "@MORE\nRETURN 1\n",
                    "ERB/HEAD.ERH" => "#DIM MORE\n",
                    "csv/FLAG.csv" => "2,pear\n",
                    "csv/FLAG.als" => "1,pomme\n",
                    "csv/SHARED.erd" => "1,second\n",
                    "emuera.config" => "\n;\n",
                    _ => "\u4f5c\u8005,someone\n",
                };
                File.AppendAllText(full, more);
                break;
            case "add":
                Write(path, path.EndsWith(".ERB", StringComparison.Ordinal) ? "@NEW\nRETURN 0\n" : path.EndsWith(".ERH", StringComparison.Ordinal) ? "#DIM NEW\n" : "1,x\n");
                break;
            case "rename":
                File.Move(full, Path.Combine(Game, "ERB/RENAMED.ERB"));
                break;
            default:
                File.Delete(full);
                break;
        }

        Assert.False(Hits());
        Assert.True(Hits());
    }

    [Fact]
    public void AChangedOptionModeOrEngineBuild_MissesTheCache()
    {
        Assert.False(Hits());
        CompilerOptions configured;
        using (HyperaGameHost host = Load(cache: null))
        {
            configured = host.Config.CompilerOptions;
        }

        foreach (HyperaGameLoadOptions options in new[]
        {
            new HyperaGameLoadOptions { CompilerOptionsOverride = configured with { CompatiRAND = true } },
            new HyperaGameLoadOptions { CompilerOptionsOverride = configured with { DisplayWarningLevel = 3 } },
            new HyperaGameLoadOptions { IsDebugMode = true },
            new HyperaGameLoadOptions { EngineBuild = Guid.NewGuid() },
        })
        {
            Assert.False(Hits(options));
            using HyperaGameHost cached = Load(_cache, options);
            Assert.True(cached.LoadedFromCompileCache);
            if (options.CompilerOptionsOverride is { } expected)
            {
                Assert.Equal(expected, cached.Module.CompilerOptions);
            }
        }

        Assert.True(Hits());
    }

    [Fact]
    public void AGameFolderThatMoved_StillHits()
    {
        Assert.False(Hits());
        string moved = Path.Combine(_root, "moved");
        Directory.Move(Game, moved);
        using HyperaGameHost host = Load(_cache, game: moved);
        Assert.True(host.LoadedFromCompileCache);
    }

    [Theory]
    [InlineData("truncate", 0)]
    [InlineData("truncate", 1)]
    [InlineData("flip", 0)]
    [InlineData("flip", 1)]
    [InlineData("empty", 0)]
    [InlineData("foreign", 0)]
    [InlineData("refused", 0)]
    [InlineData("oversized_heb", 0)]
    [InlineData("endless", 1)]
    public void AnEntryThatCannotBeUsed_IsCompiledAgain_AndReplaced(string damage, int which)
    {
        string fingerprint;
        using (HyperaGameHost first = Load(_cache))
        {
            fingerprint = first.GameFingerprint;
        }

        Assert.Equal(2, _cache.Written.Count);
        string key = _cache.Written[which];
        byte[] bytes = _cache.Entries[key];
        _cache.Entries[key] = damage switch
        {
            "truncate" => bytes[..(bytes.Length / 2)],
            "flip" => [.. bytes[..^40], (byte)(bytes[^40] ^ 1), .. bytes[^39..]],
            "empty" => [],
            "foreign" => _cache.Entries[_cache.Written[1]],
            "oversized_heb" => Resealed(bytes, 0, bytes.Length),
            "endless" => Resealed(bytes, 0, int.MaxValue),
            _ => Resealed(bytes, 4, 0),
        };

        using (HyperaGameHost again = Load(_cache))
        {
            Assert.False(again.LoadedFromCompileCache);
            Assert.Equal(fingerprint, again.GameFingerprint);
        }

        Assert.True(Hits());
    }

    private static byte[] Resealed(byte[] entry, int offset, int value)
    {
        int start = 4 + 1 + 64;
        byte[] changed = [.. entry];
        BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(start + offset), value);
        SHA256.HashData(changed.AsSpan(start, changed.Length - start - 32)).CopyTo(changed.AsSpan(changed.Length - 32));
        return changed;
    }

    [Fact]
    public void AnEngineBuildThatCannotBeTold_UsesNoCache()
    {
        var options = new HyperaGameLoadOptions { EngineBuild = Guid.Empty };

        Assert.False(Hits(options));
        Assert.False(Hits(options));
        Assert.Empty(_cache.Entries);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ACacheThatFails_NeverStopsTheGame(bool failRead, bool failWrite)
    {
        _cache.FailRead = failRead;
        _cache.FailWrite = failWrite;
        using HyperaGameHost first = Load(_cache);
        using HyperaGameHost second = Load(_cache);
        Assert.False(second.LoadedFromCompileCache);
        Assert.Equal(first.GameFingerprint, second.GameFingerprint);
    }

    [Fact]
    public void TheDirectoryCache_KeepsWholeFilesOnly_AndSurvivesADirectoryItCannotMake()
    {
        string directory = Path.Combine(_root, "cache");
        var cache = new DirectoryCompileCache(directory);
        using (Load(cache))
        {
        }

        using (HyperaGameHost second = Load(cache))
        {
            Assert.True(second.LoadedFromCompileCache);
        }

        Assert.Equal(2, Directory.GetFiles(directory).Length);
        Assert.All(Directory.GetFiles(directory), static f => Assert.EndsWith(".hycc", f));

        string file = Path.Combine(_root, "file");
        File.WriteAllText(file, "x");
        using HyperaGameHost host = Load(new DirectoryCompileCache(Path.Combine(file, "cache")));
        Assert.False(host.LoadedFromCompileCache);
    }

    private sealed class MemoryCache : ICompileCache
    {
        public Dictionary<string, byte[]> Entries { get; } = [];
        public List<string> Written { get; } = [];
        public bool FailRead { get; set; }
        public bool FailWrite { get; set; }

        public bool TryRead(string key, out byte[] bytes)
        {
            if (FailRead)
            {
                throw new IOException("read");
            }

            return Entries.TryGetValue(key, out bytes!);
        }

        public void Write(string key, byte[] bytes)
        {
            if (FailWrite)
            {
                throw new UnauthorizedAccessException("write");
            }

            Entries[key] = bytes;
            Written.Add(key);
        }
    }
}
