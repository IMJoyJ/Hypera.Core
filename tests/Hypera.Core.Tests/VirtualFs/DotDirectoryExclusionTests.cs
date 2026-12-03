using System.IO.Compression;
using System.Text;
using Hypera.Bytecode;
using Hypera.Persistence;
using Hypera.VirtualFs;
using Xunit;

namespace Hypera.Tests.VirtualFs;

public sealed class DotDirectoryExclusionTests
{
    [Theory]
    [InlineData(".git/HEAD", true)]
    [InlineData(".git/objects/pack/pack-abc.pack", true)]
    [InlineData(".hg/store/00manifest.i", true)]
    [InlineData(".svn/wc.db", true)]
    [InlineData(".github/workflows/ci.yml", true)]
    [InlineData(".vs/solution.suo", true)]
    [InlineData(".vscode/settings.json", true)]
    [InlineData("erb/common/.git/HEAD", true)]
    [InlineData("resources/.cache/thumb.png", true)]
    [InlineData("..hidden/file.txt", true)]
    [InlineData(".a/file.txt", true)]
    [InlineData(".git/", true)]
    [InlineData(".gitignore", false)]
    [InlineData(".gitmodules", false)]
    [InlineData("erb/.hidden.erb", false)]
    [InlineData("csv/.keep", false)]
    [InlineData("./erb/main.erb", false)]
    [InlineData("../erb/main.erb", false)]
    [InlineData("erb/sub/main.erb", false)]
    [InlineData("", false)]
    public void HasDotDirectorySegment_MatchesOnlyDotPrefixedDirectorySegments(string path, bool expected)
    {
        Assert.Equal(expected, HepPackageWriter.HasDotDirectorySegment(path));
    }

    [Theory]
    [InlineData(".git", true)]
    [InlineData(".vscode", true)]
    [InlineData("erb/common/.git", true)]
    [InlineData("resources/.cache/nested", true)]
    [InlineData("..hidden", true)]
    [InlineData("erb/sub", false)]
    [InlineData(".", false)]
    [InlineData("..", false)]
    [InlineData("", false)]
    public void IsDotDirectoryPath_MatchesAnyDotPrefixedDirectorySegment(string dirPath, bool expected)
    {
        Assert.Equal(expected, HepPackageWriter.IsDotDirectoryPath(dirPath));
    }

    [Fact]
    public void PhysicalDirectoryVfs_ExcludesAllDotDirectoriesByDefault_AndIncludesWhenOptedIn()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_dotdir_vfs_{Guid.NewGuid():N}");
        try
        {
            CreateSampleProjectWithDotDirectories(workDir);

            // Mark .git as Hidden on Windows to ensure includeDotDirectories: true still discovers hidden directories.
            if (OperatingSystem.IsWindows())
            {
                string gitDir = Path.Combine(workDir, ".git");
                File.SetAttributes(gitDir, File.GetAttributes(gitDir) | FileAttributes.Hidden);
            }

            using (var defaultVfs = new PhysicalDirectoryVfs(workDir))
            {
                Assert.False(defaultVfs.IncludeDotDirectories);
                Assert.True(defaultVfs.FileExists("ERB/Main.erb"));
                Assert.True(defaultVfs.FileExists("CSV/GameBase.csv"));
                Assert.True(defaultVfs.FileExists(".gitignore"));
                Assert.True(defaultVfs.FileExists("resources/.keep"));

                Assert.False(defaultVfs.FileExists(".git/HEAD"));
                Assert.False(defaultVfs.FileExists(".git/objects/pack/data.pack"));
                Assert.False(defaultVfs.FileExists(".hg/requires"));
                Assert.False(defaultVfs.FileExists(".svn/wc.db"));
                Assert.False(defaultVfs.FileExists(".github/workflows/build.yml"));
                Assert.False(defaultVfs.FileExists(".vs/config.xml"));
                Assert.False(defaultVfs.FileExists(".vscode/settings.json"));
                Assert.False(defaultVfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.False(defaultVfs.DirectoryExists(".git"));
                Assert.False(defaultVfs.DirectoryExists(".vscode"));
                Assert.False(defaultVfs.DirectoryExists("ERB/sub/.git"));
            }

            using (var optInVfs = new PhysicalDirectoryVfs(workDir, includeDotDirectories: true))
            {
                Assert.True(optInVfs.IncludeDotDirectories);
                Assert.True(optInVfs.FileExists(".git/HEAD"));
                Assert.True(optInVfs.FileExists(".git/objects/pack/data.pack"));
                Assert.True(optInVfs.FileExists(".hg/requires"));
                Assert.True(optInVfs.FileExists(".svn/wc.db"));
                Assert.True(optInVfs.FileExists(".github/workflows/build.yml"));
                Assert.True(optInVfs.FileExists(".vs/config.xml"));
                Assert.True(optInVfs.FileExists(".vscode/settings.json"));
                Assert.True(optInVfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.True(optInVfs.DirectoryExists(".git"));
                Assert.True(optInVfs.DirectoryExists(".vscode"));
            }
        }
        finally
        {
            ForceDeleteDirectory(workDir);
        }
    }

    [Fact]
    public void HepPackageWriter_PackVfsAndCompiledDistributionFilter_RespectIncludeDotDirectories()
    {
        string workDir = Path.Combine(Path.GetTempPath(), $"hypera_dotdir_pack_{Guid.NewGuid():N}");
        try
        {
            string gameDir = Path.Combine(workDir, "Game");
            CreateSampleProjectWithDotDirectories(gameDir);
            Directory.CreateDirectory(Path.Combine(gameDir, ".empty_dot_dir"));
            Directory.CreateDirectory(Path.Combine(gameDir, "resources", "EMPTY_ASSET_DIR"));

            // 1. PackDirectory default excludes all dot-directories (including empty ones) while keeping normal empty dirs.
            string defaultHep = Path.Combine(workDir, "default.hep");
            HepPackageWriter.PackDirectory(gameDir, defaultHep);
            using (var vfs = new HepArchiveVfs(defaultHep))
            {
                Assert.True(vfs.FileExists("ERB/Main.erb"));
                Assert.True(vfs.FileExists(".gitignore"));
                Assert.True(vfs.DirectoryExists("resources/EMPTY_ASSET_DIR"));
                Assert.False(vfs.FileExists(".git/HEAD"));
                Assert.False(vfs.FileExists(".vscode/settings.json"));
                Assert.False(vfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.False(vfs.DirectoryExists(".empty_dot_dir"));
            }

            // 2. PackDirectory with includeDotDirectories: true preserves dot-directories.
            string optInHep = Path.Combine(workDir, "optin.hep");
            HepPackageWriter.PackDirectory(gameDir, optInHep, includeDotDirectories: true);
            using (var vfs = new HepArchiveVfs(optInHep))
            {
                Assert.True(vfs.FileExists(".git/HEAD"));
                Assert.True(vfs.FileExists(".vscode/settings.json"));
                Assert.True(vfs.FileExists("ERB/sub/.git/HEAD"));
                Assert.True(vfs.DirectoryExists(".empty_dot_dir"));
            }

            // 3. PackVfs from a ZipArchiveVfs containing .git/ strips dot-directories by default!
            string zipPath = Path.Combine(workDir, "source.zip");
            ZipFile.CreateFromDirectory(gameDir, zipPath);
            using (var zipVfs = new ZipArchiveVfs(zipPath))
            {
                using var msDefault = new MemoryStream();
                HepPackageWriter.PackVfs(zipVfs, msDefault);
                msDefault.Position = 0;
                using var hepFromZip = new HepArchiveVfs(msDefault, "from_zip.hep");
                Assert.True(hepFromZip.FileExists("ERB/Main.erb"));
                Assert.False(hepFromZip.FileExists(".git/HEAD"));
                Assert.False(hepFromZip.FileExists(".github/workflows/build.yml"));

                using var msOptIn = new MemoryStream();
                HepPackageWriter.PackVfs(zipVfs, msOptIn, includeDotDirectories: true);
                msOptIn.Position = 0;
                using var hepOptIn = new HepArchiveVfs(msOptIn, "from_zip_optin.hep");
                Assert.True(hepOptIn.FileExists(".git/HEAD"));
                Assert.True(hepOptIn.FileExists(".github/workflows/build.yml"));
            }

            // 4. CreateCompiledDistributionFilter excludes dot-directories by default and allows them when opted in.
            Func<string, bool> defaultFilter = HepPackageWriter.CreateCompiledDistributionFilter();
            Assert.False(defaultFilter(".git/HEAD"));
            Assert.False(defaultFilter(".vscode/settings.json"));
            Assert.False(defaultFilter("resources/.cache/data.bin"));
            Assert.True(defaultFilter("resources/sprite.png"));

            Func<string, bool> optInFilter = HepPackageWriter.CreateCompiledDistributionFilter(includeDotDirectories: true);
            Assert.True(optInFilter(".git/HEAD"));
            Assert.True(optInFilter(".vscode/settings.json"));
            Assert.True(optInFilter("resources/.cache/data.bin"));
            Assert.False(optInFilter("erb/Main.erb"));
        }
        finally
        {
            ForceDeleteDirectory(workDir);
        }
    }

    private static void CreateSampleProjectWithDotDirectories(string gameDir)
    {
        Directory.CreateDirectory(Path.Combine(gameDir, "ERB", "sub", ".git"));
        Directory.CreateDirectory(Path.Combine(gameDir, "CSV"));
        Directory.CreateDirectory(Path.Combine(gameDir, "resources"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".git", "objects", "pack"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".hg"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".svn"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".github", "workflows"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".vs"));
        Directory.CreateDirectory(Path.Combine(gameDir, ".vscode"));

        File.WriteAllText(Path.Combine(gameDir, "ERB", "Main.erb"), "@SYSTEM_TITLE\nPRINTL Hello\nQUIT\n");
        File.WriteAllText(Path.Combine(gameDir, "CSV", "GameBase.csv"), "タイトル,DotDirTest\nコード,100\nバージョン,1\n");
        File.WriteAllText(Path.Combine(gameDir, ".gitignore"), "*.sav\n");
        File.WriteAllText(Path.Combine(gameDir, "resources", ".keep"), "keep");
        File.WriteAllText(Path.Combine(gameDir, ".git", "HEAD"), "ref: refs/heads/main\n");
        File.WriteAllBytes(Path.Combine(gameDir, ".git", "objects", "pack", "data.pack"), Encoding.ASCII.GetBytes("PACK_DATA"));
        File.WriteAllText(Path.Combine(gameDir, ".hg", "requires"), "revlogv1\n");
        File.WriteAllText(Path.Combine(gameDir, ".svn", "wc.db"), "sqlite");
        File.WriteAllText(Path.Combine(gameDir, ".github", "workflows", "build.yml"), "name: CI\n");
        File.WriteAllText(Path.Combine(gameDir, ".vs", "config.xml"), "<vs/>");
        File.WriteAllText(Path.Combine(gameDir, ".vscode", "settings.json"), "{}");
        File.WriteAllText(Path.Combine(gameDir, "ERB", "sub", ".git", "HEAD"), "ref: refs/heads/main\n");
    }

    private static void ForceDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(entry, FileAttributes.Normal);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
