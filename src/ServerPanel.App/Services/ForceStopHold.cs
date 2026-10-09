namespace ServerPanel.App.Services;

public sealed record ForceStopTarget(string ServiceId, int ProcessId, DateTimeOffset StartedUtc);

/// <summary>One-shot, monotonic hold tied to an exact process identity.</summary>
public sealed class ForceStopHold(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private long _started;
    public ForceStopTarget? Target { get; private set; }
    public int RemainingSeconds => Target is null ? 5 : Math.Max(0,
        (int)Math.Ceiling(5 - _time.GetElapsedTime(_started).TotalSeconds));

    public void Begin(ForceStopTarget target)
    {
        Target = target;
        _started = _time.GetTimestamp();
    }

    public ForceStopTarget? Update(ForceStopTarget? current, bool stillHeld)
    {
        if (!stillHeld || Target != current) { Cancel(); return null; }
        if (Target is null || RemainingSeconds > 0) return null;
        var completed = Target;
        Cancel();
        return completed;
    }

    public void Cancel() => Target = null;
}
