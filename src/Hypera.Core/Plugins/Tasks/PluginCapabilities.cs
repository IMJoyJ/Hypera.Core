namespace Hypera.Plugins;

public interface IPluginNetwork
{
    Task SendAsync(PluginExchange exchange, CancellationToken cancellationToken);

    bool HasSecret(string pluginId, string key);
}

public interface IPluginStorage
{
    Task<string?> LoadAsync(string scope, string key, CancellationToken cancellationToken);

    Task SaveAsync(string scope, string key, string text, CancellationToken cancellationToken);

    Task DeleteAsync(string scope, string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListAsync(string scope, string prefix, CancellationToken cancellationToken);
}

public sealed record PluginCallLimits
{
    public static PluginCallLimits Default { get; } = new();

    public int RunningTasks { get; init; } = 16;

    public int KeptTasks { get; init; } = 64;

    public int RequestBytes { get; init; } = 4 * 1024 * 1024;

    public int AnswerBytes { get; init; } = 8 * 1024 * 1024;

    public int Redirects { get; init; } = 5;

    public TimeSpan CallTime { get; init; } = TimeSpan.FromMinutes(5);

    internal TimeSpan TimeFor(HttpRequest request)
    {
        TimeSpan asked = TimeSpan.FromMilliseconds(Math.Clamp(request.Milliseconds, 0, int.MaxValue));
        return request.IsSocket ? (asked > TimeSpan.Zero ? asked : Timeout.InfiniteTimeSpan)
            : asked > TimeSpan.Zero && asked < CallTime ? asked
            : CallTime;
    }
}

public sealed record PluginCapabilities
{
    public static PluginCapabilities None { get; } = new();

    public IPluginNetwork? Network { get; init; }

    public IPluginStorage? Storage { get; init; }

    public Func<PluginPackage, bool>? MayUseNetwork { get; init; }

    public PluginCallLimits Limits { get; init; } = PluginCallLimits.Default;

    public TimeProvider Time { get; init; } = TimeProvider.System;
}
