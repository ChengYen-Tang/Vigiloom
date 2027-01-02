using System.Diagnostics;
using System.Reflection;
using Vigiloom.Contracts.Agent.Diagnostics;

namespace Vigiloom.Agent.Hosting.Diagnostics;

// Never include exception text, arbitrary log arguments, request bodies, paths or credentials.
internal sealed record DiagnosticEntry(DateTimeOffset At, string Event, string? Error = null,
    int? Code = null, string[]? Frames = null, AgentPulse? Pulse = null)
{
    public static DiagnosticEntry Failure(DateTimeOffset at, string operation, Exception? error)
    {
        if (error is null) return new(at, operation);
        StackTrace trace = new(error, false);
        List<string> frames = [];
        for (int index = 0; index < Math.Min(12, trace.FrameCount); ++index)
        {
            if (trace.GetFrame(index)?.GetMethod() is not MethodBase method) continue;
            string symbol = $"{method.DeclaringType?.Name}.{method.Name}";
            frames.Add(symbol[..Math.Min(symbol.Length, 160)]);
        }
        return new(at, operation, error.GetType().Name, error.HResult, [.. frames]);
    }
}
