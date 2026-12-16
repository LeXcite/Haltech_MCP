using HaltechRead.Core;
using Xunit;

namespace HaltechRead.Tests;

/// <summary>Phase 2 analytics: running stats + event rules, driven by synthetic sample
/// streams (hardware-independent, unlike the logger end-to-end tests).</summary>
public class AnalyticsTests
{
    private static readonly DateTime T0 = new(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);

    private static DateTime T(double seconds) => T0.AddSeconds(seconds);

    // ---------------------------------------------------------------- stats

    [Fact]
    public void Stats_Track_Min_Max_Avg_Last_With_Timestamps()
    {
        var stats = new StatsAccumulator();
        stats.Add(10, T(0));
        stats.Add(2, T(1));
        stats.Add(20, T(2));
        stats.Add(8, T(3));

        var s = stats.Snapshot("RPM", "RPM");
        Assert.Equal(4, s.Count);
        Assert.Equal(2, s.Min);
        Assert.Equal(T(1), s.MinAt);
        Assert.Equal(20, s.Max);
        Assert.Equal(T(2), s.MaxAt);
        Assert.Equal(10.0, s.Avg!.Value, 6);
        Assert.Equal(8, s.Last);
        Assert.Equal(T(0), s.FirstAt);
    }

    [Fact]
    public void Stats_Empty_Snapshot_Has_Null_Aggregates()
    {
        var s = new StatsAccumulator().Snapshot("X", null);
        Assert.Equal(0, s.Count);
        Assert.Null(s.Min);
        Assert.Null(s.Avg);
        Assert.Null(s.Last);
    }

    // ---------------------------------------------------------------- below/above

    [Fact]
    public void Below_Fires_Once_Per_Breach_With_Onset_Extreme_And_Duration()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule { ChannelId = 1, ChannelLabel = "AFR", Kind = RuleKind.Below, Threshold = 12 });

        engine.Feed(new Sample(1, T(0), 14.7));   // fine
        engine.Feed(new Sample(1, T(1), 11.5));   // breach starts
        engine.Feed(new Sample(1, T(2), 11.0));   // deeper extreme
        engine.Feed(new Sample(1, T(3), 11.8));
        engine.Feed(new Sample(1, T(4), 13.0));   // cleared → one event

        var events = engine.Events;
        var e = Assert.Single(events);
        Assert.Equal("below", e.Kind);
        Assert.Equal(T(1), e.At);
        Assert.Equal(11.0, e.Value!.Value, 6);
        Assert.Equal(3000, e.DurationMs!.Value, 3);
    }

    [Fact]
    public void Below_Rejects_Glitches_Shorter_Than_MinDuration()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule
        {
            ChannelId = 1,
            Kind = RuleKind.Below,
            Threshold = 12,
            MinDurationMs = 1500,
        });

        engine.Feed(new Sample(1, T(0), 11.9)); // one-sample dip at 200 ms cadence
        engine.Feed(new Sample(1, T(0.2), 14.7));
        Assert.Empty(engine.Events);
    }

    [Fact]
    public void Hysteresis_Keeps_Event_Alive_Until_Past_Threshold_Plus_Margin()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule
        {
            ChannelId = 1,
            Kind = RuleKind.Below,
            Threshold = 12,
            Hysteresis = 0.5,
        });

        engine.Feed(new Sample(1, T(0), 11.0));
        engine.Feed(new Sample(1, T(1), 12.2)); // above threshold but inside the hysteresis band
        engine.Feed(new Sample(1, T(2), 11.5)); // …so the breach is still ongoing
        engine.Feed(new Sample(1, T(3), 12.6)); // past 12.5 → finally cleared

        var e = Assert.Single(engine.Events);
        Assert.Equal(3000, e.DurationMs!.Value, 3); // started at T(0), ended at T(3), not at T(1)
    }

    [Fact]
    public void Below_Breaches_Must_Clear_For_The_Event_To_Appear()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule { ChannelId = 1, Kind = RuleKind.Above, Threshold = 100 });
        engine.Feed(new Sample(1, T(0), 150));
        engine.Feed(new Sample(1, T(1), 160));
        Assert.Empty(engine.Events); // never cleared → still in progress
    }

    // ---------------------------------------------------------------- rising

    [Fact]
    public void Rising_Fires_Per_Upward_Crossing_And_Latches()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule { ChannelId = 7, ChannelLabel = "KNOCK", Kind = RuleKind.Rising });

        engine.Feed(new Sample(7, T(0), 0));   // first sample never fires
        engine.Feed(new Sample(7, T(1), 5));   // 0→5: one edge
        engine.Feed(new Sample(7, T(2), 9));   // still above: latched, no event
        engine.Feed(new Sample(7, T(3), 9));
        engine.Feed(new Sample(7, T(4), 0));   // re-arm
        engine.Feed(new Sample(7, T(5), 3));   // second edge

        var events = engine.Events;
        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal("rising", e.Kind));
        Assert.Equal(T(1), events[0].At);
        Assert.Equal(5, events[0].Value!.Value, 6);
        Assert.Equal(T(5), events[1].At);
    }

    [Fact]
    public void Rising_Honours_Explicit_Threshold()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule { ChannelId = 1, Kind = RuleKind.Rising, Threshold = 20 });

        engine.Feed(new Sample(1, T(0), 10));
        engine.Feed(new Sample(1, T(1), 15)); // below 20: nothing
        engine.Feed(new Sample(1, T(2), 25)); // crosses 20
        engine.Feed(new Sample(1, T(3), 30));
        var e = Assert.Single(engine.Events);
        Assert.Equal(25, e.Value!.Value, 6);
    }

    [Fact]
    public void Rules_Ignore_Other_Channels()
    {
        var engine = new EventEngine();
        engine.AddRule(new EventRule { ChannelId = 1, Kind = RuleKind.Rising });
        engine.Feed(new Sample(2, T(0), 0));
        engine.Feed(new Sample(2, T(1), 999));
        Assert.Empty(engine.Events);
    }
}
