using System.Text;
using Hypera.Plugins;
using Hypera.Runtime;
using Hypera.VirtualFs;
using Xunit;
using static Hypera.Tests.Plugins.TaskTestKit;

namespace Hypera.Tests.Plugins;

public sealed class PluginFileStorageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hypera-plugin-storage-").FullName;
    private readonly LinkerTestKit _kit = new();

    public void Dispose()
    {
        _kit.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Never => CancellationToken.None;

    [Fact]
    public async Task AnyKey_IsFoundAgain_InOneFileForEachScope()
    {
        string[] keys = ["", " ", "../../x", "/", "A", "CON", "a", "a\"b\\", "a/b", "k".PadRight(128, 'k'), "\u3042", "\u30A2", "\uD83D\uDE00"];
        var storage = new PluginFileStorage(new WritableSaveDirectory(_root));
        foreach (string key in keys)
        {
            await storage.SaveAsync("alice.memory", key, $"<{key}>\n", Never);
        }

        await storage.SaveAsync("alice.memory-2", "a", "other", Never);
        var later = new PluginFileStorage(new WritableSaveDirectory(_root));

        Assert.Equal(keys, await later.ListAsync("alice.memory", "", Never));
        Assert.Equal(["a", "a\"b\\", "a/b"], await later.ListAsync("alice.memory", "a", Never));
        foreach (string key in keys)
        {
            Assert.Equal($"<{key}>\n", await later.LoadAsync("alice.memory", key, Never));
        }

        Assert.Equal("other", await later.LoadAsync("alice.memory-2", "a", Never));
        Assert.Null(await later.LoadAsync("alice.memory", "b", Never));
        Assert.Equal(
            ["plugin_alice.memory-2.json", "plugin_alice.memory.json"],
            Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task WhatIsDeleted_IsNoLongerInTheFile()
    {
        var files = new InMemoryWritableStorage();
        var storage = new PluginFileStorage(files);
        await storage.SaveAsync("a", "k", "private", Never);
        await storage.SaveAsync("a", "l", "stays", Never);

        await storage.DeleteAsync("a", "k", Never);
        await storage.DeleteAsync("a", "none", Never);

        string path = Assert.Single(files.EnumerateFiles());
        Assert.Equal("""{"l":"stays"}""", Encoding.UTF8.GetString(files.ReadAllBytes(path)));
    }

    [Fact]
    public async Task AWriteThatStopsAnywhere_AlsoTwice_LeavesTheOldOrTheNewText()
    {
        bool stopped = true;
        for (int first = 0; stopped; first++)
        {
            bool stoppedAgain = true;
            for (int second = 0; stoppedAgain; second++)
            {
                var disk = new InMemoryWritableStorage();
                await new PluginFileStorage(disk).SaveAsync("a", "kept", "1", Never);
                await new PluginFileStorage(disk).SaveAsync("a", "k", "one", Never);

                stopped = await Stops(disk, first, "two");
                string? between = await new PluginFileStorage(Copy(disk)).LoadAsync("a", "k", Never);
                Assert.Contains(between, (string[])["one", "two"]);
                stoppedAgain = await Stops(disk, second, "three");

                var after = new PluginFileStorage(disk);
                Assert.Contains(await after.LoadAsync("a", "k", Never), (string?[])[between, "three"]);
                Assert.Equal("1", await after.LoadAsync("a", "kept", Never));
                await after.SaveAsync("a", "k", "four", Never);
                Assert.Equal("four", await new PluginFileStorage(disk).LoadAsync("a", "k", Never));
                Assert.Single(disk.EnumerateFiles());
            }
        }
    }

    private static async Task<bool> Stops(InMemoryWritableStorage disk, int budget, string text)
    {
        try
        {
            await new PluginFileStorage(new StoppingFiles(disk, budget)).SaveAsync("a", "k", text, Never);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static InMemoryWritableStorage Copy(InMemoryWritableStorage disk)
    {
        var copy = new InMemoryWritableStorage();
        foreach (string path in disk.EnumerateFiles())
        {
            copy.SeedFile(path, disk.ReadAllBytes(path));
        }

        return copy;
    }

    [Fact]
    public async Task MoreThanTheLimit_IsRefused_AndWhatWasStoredStays()
    {
        var storage = new PluginFileStorage(new InMemoryWritableStorage()) { MaxBytes = 24 };
        await storage.SaveAsync("a", "k", "0123456789", Never);

        PluginCallException refused = await Assert.ThrowsAsync<PluginCallException>(() => storage.SaveAsync("a", "l", "0123456789", Never));

        Assert.Equal(PluginTaskState.TooLarge, refused.State);
        Assert.Equal(["k"], await storage.ListAsync("a", "", Never));
        await storage.SaveAsync("b", "k", "0123456789", Never);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{\"k\":\"v\"")]
    [InlineData("[]")]
    [InlineData("{\"k\":1}")]
    public async Task ADamagedFile_IsReported_AndNeverOverwritten(string content)
    {
        var files = new InMemoryWritableStorage();
        files.SeedFile("dat/plugin_a.json", Encoding.UTF8.GetBytes(content));
        var storage = new PluginFileStorage(files);

        await Assert.ThrowsAsync<PluginCallException>(() => storage.LoadAsync("a", "k", Never));
        await Assert.ThrowsAsync<PluginCallException>(() => storage.SaveAsync("a", "k", "new", Never));
        await Assert.ThrowsAsync<PluginCallException>(() => storage.DeleteAsync("a", "k", Never));
        await Assert.ThrowsAsync<PluginCallException>(() => storage.ListAsync("a", "", Never));

        Assert.Equal(content, Encoding.UTF8.GetString(files.ReadAllBytes("dat/plugin_a.json")));
        Assert.Null(await storage.LoadAsync("b", "k", Never));
    }

    [Fact]
    public async Task GamesThatRunAtTheSameTime_DoNotLoseEachOthersTexts()
    {
        var storage = new PluginFileStorage(new InMemoryWritableStorage());

        await Parallel.ForAsync(0, 200, async (i, token) => await storage.SaveAsync("a", $"k{i:000}", "v", token));

        Assert.Equal(200, (await storage.ListAsync("a", "k", Never)).Count);
    }

    [Theory]
    [InlineData("en", "is damaged")]
    [InlineData("zh-CN", "\u5DF2\u635F\u574F")]
    public void AScript_FindsItsTextInTheNextGame_AndReadsAProblemInItsLanguage(string language, string expected)
    {
        var files = new InMemoryWritableStorage();
        PluginPackage plugin = _kit.Plugin(
            "alice.memory",
            "@GO\nHPR_STORE_LOAD \"a\"\nPRINTFORML {RESULT} %RESULTS%\nHPR_STORE_SAVE \"a\", \"one\"\nPRINTFORML {RESULT} %RESULTS%\n",
            ["GO()=GO"], fields: "\"capabilities\":{\"storage\":true}");
        string Played()
        {
            using HyperaGameHost host = Play(
                "@MAIN\nGO\n", "#HPR_INSTR GO()\n", new() { Storage = new PluginFileStorage(files) }, [plugin]);
            host.Engine.Language = language;
            return Finish(host);
        }

        Assert.Equal("0 \n1 ", Played());
        Assert.Equal("1 one\n1 ", Played());
        files.WriteAllBytes("dat/plugin_alice.memory.json", "{"u8);
        Assert.Equal(2, Played().Split(expected).Length - 1);
    }

    private sealed class StoppingFiles(InMemoryWritableStorage disk, int budget) : IWritableUserStorage
    {
        private int _left = budget;

        public string StorageDescription => disk.StorageDescription;

        public IReadOnlyCollection<string> ValidTextExtensions => disk.ValidTextExtensions;

        public void WriteAllBytes(string relativePath, ReadOnlySpan<byte> data)
        {
            int written = Math.Min(_left, data.Length);
            disk.WriteAllBytes(relativePath, data[..written]);
            Spend(data.Length);
        }

        public void DeleteFile(string relativePath)
        {
            Spend(1);
            disk.DeleteFile(relativePath);
        }

        public bool IsExtensionAllowed(string virtualPath) => disk.IsExtensionAllowed(virtualPath);

        public bool FileExists(string relativePath) => disk.FileExists(relativePath);

        public bool DirectoryExists(string relativeDirectoryPath) => disk.DirectoryExists(relativeDirectoryPath);

        public byte[] ReadAllBytes(string relativePath) => disk.ReadAllBytes(relativePath);

        public void SaveText(string relativePath, string content, Encoding? encoding = null) => throw new NotSupportedException();

        public string LoadText(string relativePath, Encoding? overrideEncoding = null) => throw new NotSupportedException();

        public IEnumerable<string> EnumerateFiles(string directoryRelativePath = "", string searchPattern = "*", bool recursive = true) =>
            disk.EnumerateFiles(directoryRelativePath, searchPattern, recursive);

        public string GetSaveSlotVirtualPath(int saveNo, bool useSaveFolder) => disk.GetSaveSlotVirtualPath(saveNo, useSaveFolder);

        public string GetGlobalSaveVirtualPath(bool useSaveFolder) => disk.GetGlobalSaveVirtualPath(useSaveFolder);

        public string GetDatVirtualPath(string name, bool isCharaVar) => disk.GetDatVirtualPath(name, isCharaVar);

        private void Spend(int amount)
        {
            _left -= amount;
            if (_left < 0)
            {
                throw new IOException("The computer was switched off.");
            }
        }
    }
}
