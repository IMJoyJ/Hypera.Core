namespace Hypera.Runtime;

/// <summary>
/// Ends the callers of a synchronous call whose function changed the flow of the game. The state of the engine is
/// already the new one, so whoever runs the dispatcher goes on from there.
/// </summary>
internal sealed class FlowChangedException : Exception;

/// <summary>What a synchronous call or an evaluation asked for is something that it cannot do.</summary>
internal sealed class EvaluationRefusedException(string message) : InvalidOperationException(message)
{
    public static bool Is(Exception? fault) =>
        fault is EvaluationRefusedException || (fault is PluginFaultException && Is(fault.InnerException));
}
