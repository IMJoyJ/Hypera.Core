using SkiaSharp;

namespace Hypera.Rendering;

/// <summary>
/// Reusable SkiaSharp <see cref="SKRuntimeEffect"/> (SkSL) post-processing pipeline with pooled offscreen surface
/// and zero-overhead direct bypass when disabled.
/// </summary>
public sealed class ScreenFilterPipeline : IDisposable
{
    private ScreenFilterOptions _options = ScreenFilterOptions.Default;
    private SKRuntimeEffect? _compiledEffect;
    private string? _compiledSource;
    private string? _lastCompileError;
    private HashSet<string> _declaredUniforms = new(StringComparer.Ordinal);
    private HashSet<string> _declaredChildren = new(StringComparer.Ordinal);

    private SKSurface? _offscreenSurface;
    private int _offscreenWidth;
    private int _offscreenHeight;
    private bool _disposed;

    public ScreenFilterOptions Options
    {
        get => _options;
        set
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ScreenFilterOptions next = value ?? ScreenFilterOptions.Default;
            if (Equals(_options, next))
            {
                return;
            }

            _options = next;
            EnsureEffectCompiled();
        }
    }

    /// <summary>Compilation error from the most recent shader compile attempt, or null if valid/disabled.</summary>
    public string? LastCompileError => _lastCompileError;

    /// <summary>True when a valid compiled SkSL effect is currently active and will execute on render.</summary>
    public bool IsEffectReady => _options.IsActive && _compiledEffect is not null;

    /// <summary>
    /// Validates and compiles arbitrary SkSL source code without mutating the active pipeline state.
    /// </summary>
    public static bool TryValidateSksl(string skslSource, out string? errorMessage)
    {
        if (string.IsNullOrWhiteSpace(skslSource))
        {
            errorMessage = "SkSL source is empty.";
            return false;
        }

        using SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(skslSource, out string errors);
        if (effect is null)
        {
            errorMessage = string.IsNullOrWhiteSpace(errors) ? "Unknown SkSL compilation error." : errors.Trim();
            return false;
        }

        errorMessage = null;
        return true;
    }

    /// <summary>
    /// Executes <paramref name="drawLogicalScene"/> either directly onto <paramref name="targetCanvas"/> (fast path)
    /// or through an offscreen surface + SkSL runtime effect composited into <paramref name="box"/>.
    /// </summary>
    internal void RenderWithFilter(
        SKCanvas targetCanvas,
        LetterboxRect box,
        int logicalWidth,
        int logicalHeight,
        long elapsedAnimationMs,
        Action<SKCanvas> drawLogicalScene)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_options.IsActive || _compiledEffect is null || box.Scale <= 0f || logicalWidth <= 0 || logicalHeight <= 0)
        {
            RenderDirect(targetCanvas, box, logicalWidth, logicalHeight, drawLogicalScene);
            return;
        }

        int targetW = Math.Max(1, (int)MathF.Round(box.Width));
        int targetH = Math.Max(1, (int)MathF.Round(box.Height));
        SKSurface? surface = EnsureOffscreenSurface(targetW, targetH);
        if (surface is null)
        {
            RenderDirect(targetCanvas, box, logicalWidth, logicalHeight, drawLogicalScene);
            return;
        }

        SKCanvas offscreen = surface.Canvas;
        offscreen.Clear(SKColors.Black);
        using (new SKAutoCanvasRestore(offscreen, true))
        {
            offscreen.Scale((float)targetW / logicalWidth, (float)targetH / logicalHeight);
            offscreen.ClipRect(new SKRect(0, 0, logicalWidth, logicalHeight));
            drawLogicalScene(offscreen);
        }

        using SKImage snapshot = surface.Snapshot();
        using SKShader? imageShader = snapshot.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        if (imageShader is null)
        {
            RenderDirect(targetCanvas, box, logicalWidth, logicalHeight, drawLogicalScene);
            return;
        }

        var uniforms = new SKRuntimeEffectUniforms(_compiledEffect);
        if (_declaredUniforms.Contains("iResolution"))
        {
            uniforms["iResolution"] = new[] { (float)targetW, (float)targetH };
        }

        if (_declaredUniforms.Contains("iLogicalSize"))
        {
            uniforms["iLogicalSize"] = new[] { (float)logicalWidth, (float)logicalHeight };
        }

        if (_declaredUniforms.Contains("iTime"))
        {
            uniforms["iTime"] = (float)(elapsedAnimationMs * 0.001);
        }

        if (_declaredUniforms.Contains("iIntensity"))
        {
            uniforms["iIntensity"] = _options.NormalizedIntensity;
        }

        if (_declaredUniforms.Contains("iPixelScale"))
        {
            uniforms["iPixelScale"] = _options.NormalizedPixelScale;
        }

        var children = new SKRuntimeEffectChildren(_compiledEffect);
        if (_declaredChildren.Contains("iImage"))
        {
            children["iImage"] = imageShader;
        }
        else if (_compiledEffect.Children.Count > 0)
        {
            children[_compiledEffect.Children[0]] = imageShader;
        }

        using SKShader? effectShader = _compiledEffect.ToShader(uniforms, children);
        if (effectShader is null)
        {
            RenderDirect(targetCanvas, box, logicalWidth, logicalHeight, drawLogicalScene);
            return;
        }

        targetCanvas.Save();
        targetCanvas.Translate(box.OffsetX, box.OffsetY);
        targetCanvas.ClipRect(new SKRect(0, 0, targetW, targetH));
        using var filterPaint = new SKPaint
        {
            Shader = effectShader,
            IsAntialias = false,
        };
        targetCanvas.DrawRect(0, 0, targetW, targetH, filterPaint);
        targetCanvas.Restore();
    }

    private static void RenderDirect(
        SKCanvas targetCanvas,
        LetterboxRect box,
        int logicalWidth,
        int logicalHeight,
        Action<SKCanvas> drawLogicalScene)
    {
        using var restore = new SKAutoCanvasRestore(targetCanvas, true);
        targetCanvas.Translate(box.OffsetX, box.OffsetY);
        targetCanvas.Scale(box.Scale, box.Scale);
        targetCanvas.ClipRect(new SKRect(0, 0, logicalWidth, logicalHeight));
        drawLogicalScene(targetCanvas);
    }

    private void EnsureEffectCompiled()
    {
        if (!_options.IsActive)
        {
            ReleaseCompiledEffect();
            _lastCompileError = null;
            ReleaseOffscreenSurface();
            return;
        }

        string? source = _options.Preset == ScreenFilterPreset.CustomSksl
            ? _options.CustomSkslSource
            : ScreenFilterPresets.GetBuiltInSource(_options.Preset);

        if (string.IsNullOrWhiteSpace(source))
        {
            ReleaseCompiledEffect();
            _lastCompileError = "No SkSL source available for the selected filter preset.";
            return;
        }

        if (string.Equals(_compiledSource, source, StringComparison.Ordinal) && _compiledEffect is not null)
        {
            _lastCompileError = null;
            return;
        }

        ReleaseCompiledEffect();

        SKRuntimeEffect? effect = SKRuntimeEffect.CreateShader(source, out string errors);
        if (effect is null)
        {
            _lastCompileError = string.IsNullOrWhiteSpace(errors) ? "Failed to compile SkSL filter." : errors.Trim();
            return;
        }

        _compiledEffect = effect;
        _compiledSource = source;
        _lastCompileError = null;
        _declaredUniforms = new HashSet<string>(effect.Uniforms, StringComparer.Ordinal);
        _declaredChildren = new HashSet<string>(effect.Children, StringComparer.Ordinal);
    }

    private SKSurface? EnsureOffscreenSurface(int width, int height)
    {
        if (_offscreenSurface is not null && _offscreenWidth == width && _offscreenHeight == height)
        {
            return _offscreenSurface;
        }

        ReleaseOffscreenSurface();
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        _offscreenSurface = SKSurface.Create(info);
        if (_offscreenSurface is not null)
        {
            _offscreenWidth = width;
            _offscreenHeight = height;
        }

        return _offscreenSurface;
    }

    private void ReleaseCompiledEffect()
    {
        _compiledEffect?.Dispose();
        _compiledEffect = null;
        _compiledSource = null;
        _declaredUniforms.Clear();
        _declaredChildren.Clear();
    }

    private void ReleaseOffscreenSurface()
    {
        _offscreenSurface?.Dispose();
        _offscreenSurface = null;
        _offscreenWidth = 0;
        _offscreenHeight = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ReleaseCompiledEffect();
        ReleaseOffscreenSurface();
    }
}
