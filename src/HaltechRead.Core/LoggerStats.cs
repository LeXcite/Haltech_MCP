namespace HaltechRead.Core;

/// <summary>Running statistics for one channel while logging (Phase 2): count/min/max/avg/last
/// with the timestamps of the extremes. Not thread-safe; callers hold their own lock.</summary>
public sealed class StatsAccumulator
{
    private long _count;
    private double _min, _max, _sum, _last;
    private DateTime? _minAt, _maxAt, _firstAt;

    public void Add(double value, DateTime at)
    {
        if (_count == 0)
            (_min, _max, _minAt, _maxAt) = (value, value, at, at);
        else
        {
            if (value < _min) (_min, _minAt) = (value, at);
            if (value > _max) (_max, _maxAt) = (value, at);
        }
        _firstAt ??= at;
        _sum += value;
        _last = value;
        _count++;
    }

    public ChannelStats Snapshot(string name, string? unit) => new(
        name, unit,
        Count: _count,
        Min: _count == 0 ? null : _min, MinAt: _minAt,
        Max: _count == 0 ? null : _max, MaxAt: _maxAt,
        Avg: _count == 0 ? null : _sum / _count,
        Last: _count == 0 ? null : _last,
        FirstAt: _firstAt);
}

public sealed record ChannelStats(
    string Name, string? Unit, long Count,
    double? Min, DateTime? MinAt,
    double? Max, DateTime? MaxAt,
    double? Avg, double? Last, DateTime? FirstAt);

public enum RuleKind
{
    /// <summary>Event while the value stays strictly below the threshold.</summary>
    Below,
    /// <summary>Event while the value stays strictly above the threshold.</summary>
    Above,
    /// <summary>One event per upward crossing of the threshold (counter increments, flags).</summary>
    Rising,
}

/// <summary>One event-detection rule on a logged channel (lean AFR dip, overheating,
/// knock counter ticks …). Generic on purpose: nothing here encodes [UNVERIFIED] channel
/// semantics, the user supplies channel+threshold at logger start.</summary>
public sealed class EventRule
{
    public required int ChannelId { get; init; }
    /// <summary>Display label (filled from the catalog when the logger starts).</summary>
    public string ChannelLabel { get; init; } = "";
    public required RuleKind Kind { get; init; }
    /// <summary>Crossing level; for <see cref="RuleKind.Rising"/> the default 0 turns
    /// counter increments (0→n) and boolean flags into edge events.</summary>
    public double Threshold { get; init; }
    /// <summary>Below/Above only: the breach must last this long before an event fires,
    /// which rejects single-sample glitches between refreshes.</summary>
    public double MinDurationMs { get; init; }
    /// <summary>Below/Above only: the value must return past threshold∓hysteresis to end
    /// the event (prevents flapping when sitting on the border).</summary>
    public double Hysteresis { get; init; }

    public string Describe() => Kind switch
    {
        RuleKind.Below => $"{ChannelLabel} < {Threshold:0.###} for ≥{MinDurationMs:0} ms",
        RuleKind.Above => $"{ChannelLabel} > {Threshold:0.###} for ≥{MinDurationMs:0} ms",
        _ => $"↑ {ChannelLabel} crosses {Threshold:0.###}",
    };

    private bool Breaching(double value) => Kind switch
    {
        RuleKind.Below => value < Threshold,
        RuleKind.Above => value > Threshold,
        _ => false,
    };
    private bool Cleared(double value) => Kind switch
    {
        RuleKind.Below => value >= Threshold + Hysteresis,
        RuleKind.Above => value <= Threshold - Hysteresis,
        _ => false,
    };
    private double WorseOf(double a, double b) => Kind == RuleKind.Below ? Math.Min(a, b) : Math.Max(a, b);

    /// <summary>Evaluate one sample; returns the event this sample produced, if any.</summary>
    internal LogEvent? Evaluate(Sample sample, RuleState state)
    {
        if (Kind == RuleKind.Rising)
        {
            // latch: fire only on an upward crossing, re-arm once back at/below the level;
            // the very first sample never fires (no previous to cross from).
            if (!state.HasPrevious)
            {
                state.HasPrevious = true;
                state.PreviousRaw = sample.Value;
                return null;
            }
            var fired = state.Armed && sample.Value > Threshold && state.PreviousRaw <= Threshold;
            if (fired) state.Armed = false;
            else if (sample.Value <= Threshold) state.Armed = true;
            state.PreviousRaw = sample.Value;
            return fired
                ? new LogEvent(sample.At, "rising", ChannelId, ChannelLabel, Describe(),
                    sample.Value, null, $"crossed {Threshold:0.###} → {sample.Value:0.###}")
                : null;
        }

        if (!state.Active && Breaching(sample.Value))
        {
            state.Active = true;
            state.Onset = sample.At;
            state.Extreme = sample.Value;
            return null;
        }
        if (!state.Active) return null;

        state.Extreme = WorseOf(state.Extreme, sample.Value);
        if (!Cleared(sample.Value)) return null;

        state.Active = false;
        var durationMs = (sample.At - state.Onset).TotalMilliseconds;
        if (durationMs < MinDurationMs) return null; // glitch shorter than the hold time
        return new LogEvent(state.Onset, Kind == RuleKind.Below ? "below" : "above",
            ChannelId, ChannelLabel, Describe(), state.Extreme, durationMs,
            $"ended {sample.At:HH:mm:ss}, extreme {state.Extreme:0.###}");
    }
}

/// <summary>Per-rule mutable state (kept out of the rule record so rules stay immutable).</summary>
public sealed class RuleState
{
    public bool Active;                 // inside a Below/Above breach
    public DateTime Onset;
    public double Extreme;
    public bool Armed = true;           // Rising latch
    public bool HasPrevious;
    public double PreviousRaw;
}

/// <summary>One emitted event. Kind: "below"/"above" (At = breach onset, DurationMs set)
/// or "rising" (per edge).</summary>
public sealed record LogEvent(
    DateTime At, string Kind, int ChannelId, string Channel, string Rule,
    double? Value, double? DurationMs, string Detail);

public readonly record struct Sample(int ChannelId, DateTime At, double Value);

/// <summary>Evaluates <see cref="EventRule"/>s against logged samples (Phase 2 event
/// detection). Thread-safe: the logger loop feeds it, UI/MCP read the event log.</summary>
public sealed class EventEngine
{
    private readonly object _gate = new();
    private readonly List<(EventRule Rule, RuleState State)> _rules = [];
    private readonly List<LogEvent> _events = [];

    public IReadOnlyList<LogEvent> Events
    {
        get { lock (_gate) return _events.ToArray(); }
    }

    public void AddRule(EventRule rule)
    {
        lock (_gate) _rules.Add((rule, new RuleState()));
    }

    public void Feed(Sample sample)
    {
        lock (_gate)
        {
            foreach (var (rule, state) in _rules)
            {
                if (rule.ChannelId != sample.ChannelId) continue;
                if (rule.Evaluate(sample, state) is { } e)
                    _events.Add(e);
            }
        }
    }
}
