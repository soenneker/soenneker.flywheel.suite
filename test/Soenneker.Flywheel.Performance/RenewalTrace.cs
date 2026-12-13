using System.Diagnostics;
using StackExchange.Redis.Profiling;

namespace Soenneker.Flywheel.Redis.Performance;

internal sealed class RenewalTrace
{
    private readonly TimeSpan _pause = GC.GetTotalPauseDuration();
    private readonly long _start = Stopwatch.GetTimestamp();
    internal ProfilingSession Session { get; } = new();
    public double AtMs { get; private set; }
    public double TotalMs { get; private set; }
    public double GateMs { get; internal set; }
    public double? BatchWaitMs { get; internal set; }
    public double PauseMs { get; private set; }
    public double QueueMs { get; private set; }
    public double ReadMs { get; private set; }
    public double CommitMs { get; private set; }
    public double OtherMs { get; private set; }
    public int Commands { get; private set; }

    internal void Finish(long origin, double elapsed)
    {
        AtMs = Stopwatch.GetElapsedTime(origin, _start).TotalMilliseconds;
        TotalMs = elapsed;
        PauseMs = (GC.GetTotalPauseDuration() - _pause).TotalMilliseconds;
        foreach (var command in Session.FinishProfiling())
        {
            QueueMs += (command.CreationToEnqueued + command.EnqueuedToSending).TotalMilliseconds;
            if (++Commands == 1) ReadMs = command.SentToResponse.TotalMilliseconds;
            else CommitMs += command.SentToResponse.TotalMilliseconds;
        }
        OtherMs = TotalMs - QueueMs - GateMs - (BatchWaitMs ?? 0) - ReadMs - CommitMs;
    }
}
