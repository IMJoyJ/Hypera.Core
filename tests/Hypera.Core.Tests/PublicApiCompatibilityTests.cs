using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using Hypera.Bytecode;
using Hypera.Compiler;
using Hypera.Diagnostics;
using Hypera.Rendering;
using Hypera.Runtime;
using Hypera.Runtime.Determinism;
using Hypera.VirtualFs;
using SkiaSharp;
using Xunit;

namespace Hypera.Tests;

public sealed class PublicApiCompatibilityTests
{
    private static readonly SourceSpan Span = new(1, 2, 3, 4, 5);

    public static TheoryData<Type, Type[], object?[]> Records => new()
    {
        {
            typeof(VariableSlotDescriptor),
            [
                typeof(int), typeof(string), typeof(VariableValueKind), typeof(VariableScopeKind), typeof(ImmutableArray<int>),
                typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(ImmutableArray<long>), typeof(ImmutableArray<string>),
            ],
            [
                7, "V", VariableValueKind.Str, (VariableScopeKind)1, ImmutableArray.Create(3),
                true, false, true, false, ImmutableArray.Create(9L), ImmutableArray.Create("d"),
            ]
        },
        {
            typeof(DefineMacroSymbol),
            [typeof(string), typeof(ImmutableArray<ErbToken>), typeof(SourceSpan)],
            ["M", ImmutableArray<ErbToken>.Empty, Span]
        },
        {
            typeof(BackgroundImageLayer),
            [typeof(string), typeof(int), typeof(float)],
            ["bg", 4, 0.5f]
        },
        {
            typeof(ConsoleRenderPart),
            [
                typeof(ConsolePartKind), typeof(float), typeof(float), typeof(float), typeof(float), typeof(int), typeof(string),
                typeof(uint), typeof(uint), typeof(string), typeof(int), typeof(FontStyleFlags), typeof(PixelSamplingMode),
                typeof(HtmlButtonContext), typeof(string), typeof(string), typeof(string), typeof(bool), typeof(bool), typeof(DivBoxStyle),
            ],
            [
                (ConsolePartKind)1, 1f, 2f, 3f, 4f, 5, "t",
                6u, 7u, "f", 8, (FontStyleFlags)1, PixelSamplingMode.CrispNearestNeighbor,
                null, "a", "b", "c", true, false, null,
            ]
        },
        {
            typeof(ConsoleScene),
            [
                typeof(LogicalViewport), typeof(uint), typeof(IReadOnlyList<BackgroundImageLayer>), typeof(IReadOnlyList<CbgLayer>),
                typeof(int?), typeof(IReadOnlyList<ConsoleLine>), typeof(IReadOnlyList<HtmlIslandLayer>), typeof(TooltipState),
                typeof(long), typeof(int?), typeof(HtmlButtonContext), typeof(long), typeof(string),
                typeof(IReadOnlyDictionary<string, long>), typeof(uint),
            ],
            [
                LogicalViewport.Default, 1u, new BackgroundImageLayer[0], new CbgLayer[0],
                2, new ConsoleLine[0], new HtmlIslandLayer[0], null,
                3L, 4, null, 5L, "f",
                new Dictionary<string, long>(), 6u,
            ]
        },
        {
            typeof(DisplayOperation),
            [
                typeof(DisplayOperationKind), typeof(LogicalRect), typeof(string), typeof(uint), typeof(string), typeof(int),
                typeof(PixelSamplingMode), typeof(long?), typeof(long?), typeof(string), typeof(string),
            ],
            [
                (DisplayOperationKind)2, new LogicalRect(1f, 2f, 3f, 4f), "t", 5u, "f", 6,
                PixelSamplingMode.CrispNearestNeighbor, 7L, 8L, "s", "r",
            ]
        },
        {
            typeof(HtmlParseStyle),
            [
                typeof(string), typeof(int), typeof(int), typeof(uint), typeof(uint), typeof(TextAlignment), typeof(FontStyleFlags),
                typeof(PixelSamplingMode), typeof(bool), typeof(bool), typeof(bool), typeof(bool), typeof(bool),
            ],
            [
                "f", 1, 2, 3u, 4u, TextAlignment.Center, (FontStyleFlags)1,
                PixelSamplingMode.CrispNearestNeighbor, true, false, true, false, true,
            ]
        },
    };

    [Theory]
    [MemberData(nameof(Records))]
    public void OldRecordConstructorAndDeconstructStillWork(Type record, Type[] signature, object?[] values)
    {
        ConstructorInfo? old = record.GetConstructor(signature);
        AssertRequired(old);
        ConstructorInfo current = record.GetConstructors().MaxBy(c => c.GetParameters().Length)!;
        object?[] extended = [.. values, .. current.GetParameters().Skip(values.Length).Select(p => p.DefaultValue)];
        object built = old!.Invoke(values);
        Assert.Equal(current.Invoke(extended), built);

        MethodInfo? deconstruct = record.GetMethod("Deconstruct", [.. signature.Select(t => t.MakeByRefType())]);
        AssertRequired(deconstruct);
        object?[] outputs = new object?[values.Length];
        deconstruct!.Invoke(built, outputs);
        Assert.Equal(values, outputs);
    }

    public static TheoryData<Type, string, Type[]> Methods => new()
    {
        {
            typeof(GlyphMeasurer), "DrawText",
            [
                typeof(SKCanvas), typeof(string), typeof(float), typeof(float), typeof(float), typeof(string),
                typeof(FontStyleFlags), typeof(SKColor), typeof(PixelSamplingMode),
            ]
        },
        {
            typeof(GraphicsSurface), "DrawText",
            [typeof(string), typeof(float), typeof(float), typeof(FontRegistry), typeof(PixelSamplingMode)]
        },
        {
            typeof(HepPackageWriter), "PackDirectoryV2",
            [
                typeof(string), typeof(string), typeof(HepWriteOptions), typeof(ReadOnlyMemory<byte>?), typeof(string),
                typeof(Func<string, bool>), typeof(bool),
            ]
        },
    };

    private static MethodInfo Old(Type type, string name)
    {
        object?[] row = Methods.Select(r => (object?[])r).Single(r => (Type)r[0]! == type && (string)r[1]! == name);
        MethodInfo? method = type.GetMethod(name, (Type[])row[2]!);
        Assert.NotNull(method);
        return method;
    }

    [Theory]
    [MemberData(nameof(Methods))]
    public void OldMethodSignatureExists(Type type, string name, Type[] signature) => AssertRequired(type.GetMethod(name, signature));

    [Fact]
    public void OldDrawTextSignaturesDrawLikeTheNewOnes()
    {
        using var fonts = new FontRegistry();
        using var glyphs = new GlyphMeasurer(fonts);
        using var oldSurface = new GraphicsSurface(1, 64, 32);
        using var newSurface = new GraphicsSurface(2, 64, 32);
        using var oldBitmap = new SKBitmap(64, 32);
        using var newBitmap = new SKBitmap(64, 32);
        using var oldCanvas = new SKCanvas(oldBitmap);
        using var newCanvas = new SKCanvas(newBitmap);

        oldCanvas.Clear();
        newCanvas.Clear();
        Old(typeof(GraphicsSurface), "DrawText").Invoke(oldSurface, ["Ab", 1f, 2f, fonts, PixelSamplingMode.SmoothAntialiased]);
        newSurface.DrawText("Ab", 1f, 2f, fonts);
        object? oldWidth = Old(typeof(GlyphMeasurer), "DrawText").Invoke(
            glyphs,
            [oldCanvas, "Ab", 1f, 2f, 16f, null, FontStyleFlags.Underline, SKColors.White, PixelSamplingMode.Auto]);
        float newWidth = glyphs.DrawText(newCanvas, "Ab", 1f, 2f, 16f, null, FontStyleFlags.Underline, SKColors.White);

        Assert.Equal(newWidth, oldWidth);
        Assert.Contains(newBitmap.Bytes, b => b != 0);
        Assert.Equal(newBitmap.Bytes, oldBitmap.Bytes);
        Assert.Contains(
            Enumerable.Range(0, 64 * 32),
            i => newSurface.GetPixelColor(i % 64, i / 64) != 0);
        for (int y = 0; y < 32; y++)
        {
            for (int x = 0; x < 64; x++)
            {
                Assert.Equal(newSurface.GetPixelColor(x, y), oldSurface.GetPixelColor(x, y));
            }
        }
    }

    [Fact]
    public void OldPackDirectorySignatureWritesTheSamePackage()
    {
        DirectoryInfo root = Directory.CreateTempSubdirectory();
        try
        {
            string source = root.CreateSubdirectory("src").FullName;
            File.WriteAllText(Path.Combine(source, "a.txt"), "a");
            string oldPath = Path.Combine(root.FullName, "old.hep");
            string newPath = Path.Combine(root.FullName, "new.hep");

            Old(typeof(HepPackageWriter), "PackDirectoryV2").Invoke(
                null,
                [source, oldPath, null, null, HepPackageWriter.DefaultPrebuiltBytecodePath, null, false]);
            HepPackageWriter.PackDirectoryV2(source, newPath);

            Assert.Equal(File.ReadAllBytes(newPath), File.ReadAllBytes(oldPath));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void RegexCacheKeepsBothConstructors()
    {
        ConstructorInfo? old = typeof(RegexCache).GetConstructor([typeof(int)]);

        AssertRequired(old);
        Assert.Equal(0, ((RegexCache)old!.Invoke([32])).CachedPatternCount);
        Assert.Equal(0, new RegexCache().CachedPatternCount);
    }

    private sealed record Leaf(VariableValueKind Kind, SourceSpan Where) : ExprNode(Kind, Where);

    [Fact]
    public void ExprNodeKeepsItsTwoValueShape()
    {
        ConstructorInfo? old = typeof(ExprNode).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            [typeof(VariableValueKind), typeof(SourceSpan)]);
        Assert.NotNull(old);
        Assert.True(old.IsFamily);
        Assert.DoesNotContain(old.GetParameters(), p => p.IsOptional);
        MethodInfo? deconstruct = typeof(ExprNode).GetMethod(
            "Deconstruct",
            [typeof(VariableValueKind).MakeByRefType(), typeof(SourceSpan).MakeByRefType()]);
        AssertRequired(deconstruct);

        ExprNode node = new Leaf(VariableValueKind.Str, Span);
        object?[] outputs = new object?[2];
        deconstruct!.Invoke(node, outputs);

        Assert.Equal(1, node.Height);
        Assert.Equal([VariableValueKind.Str, Span], outputs);
    }

    [Fact]
    public void DisplayOperationSurvivesJson()
    {
        var operation = new DisplayOperation(
            DisplayOperationKind.PrintTextSpan,
            new LogicalRect(1f, 2f, 3f, 4f),
            "t",
            OutlineColorRgba: 9u,
            OutlineWidth: 2,
            BackgroundRgba: 8u);

        Assert.Equal(operation, JsonSerializer.Deserialize<DisplayOperation>(JsonSerializer.Serialize(operation)));
    }

    [Fact]
    public void ConsoleRenderPartSurvivesJson()
    {
        var part = new ConsoleRenderPart(
            ConsolePartKind.Text,
            1f,
            2f,
            3f,
            4f,
            Text: "t",
            OutlineColorRgba: 9u,
            OutlineWidth: 2,
            BackgroundRgba: 8u);

        Assert.Equal(part, JsonSerializer.Deserialize<ConsoleRenderPart>(JsonSerializer.Serialize(part)));
    }

    [Fact]
    public void BoundaryWithoutAudioStateReturnsTheLiveValue()
    {
        INondeterministicBoundary boundary = new BoundaryWithoutAudio();

        Assert.True(boundary.ReadAudioPlaying(0, true));
        Assert.False(boundary.ReadAudioPlaying(3, false));
    }

    private static void AssertRequired(MethodBase? member)
    {
        Assert.NotNull(member);
        Assert.True(member.IsPublic);
        Assert.DoesNotContain(member.GetParameters(), p => p.IsOptional);
    }

    private sealed class BoundaryWithoutAudio : INondeterministicBoundary
    {
        public ITimeProvider TimeProvider => throw new NotSupportedException();

        public bool InterceptsNewRandomDraws => false;

        public DateTime ReadLocalNow() => default;

        public long ReadUnixTimeMilliseconds() => 0;

        public long ReadUnixTimeSeconds() => 0;

        public long ReadDataTableRowId(long lastRowId) => lastRowId;

        public long ReadInitialRandomSeed() => 0;

        public long ReadUnseededRandomizeSeed() => 0;

        public bool TryReplayNewRandomDraw(out long value)
        {
            value = 0;
            return false;
        }

        public void RecordNewRandomDraw(long value)
        {
        }

        public long ReadMemoryUsageBytes() => 0;

        public bool ReadWindowActive(bool liveValue) => liveValue;

        public bool ReadSkipFlag(BoundarySkipKind kind, bool liveValue) => liveValue;

        public bool ReadKeyState(int virtualKeyCode, bool isTriggeredQuery, bool liveValue) => liveValue;

        public int ReadMouseCoordinate(bool isY, int liveValue) => liveValue;

        public long ReadElapsedAnimationMs(long liveValue) => liveValue;
    }
}
