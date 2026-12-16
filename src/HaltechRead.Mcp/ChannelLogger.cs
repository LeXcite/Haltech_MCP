using System.Globalization;
using System.Text;
using HaltechRead.Core;

namespace HaltechRead.Mcp;

/// <summary>Phase 2 recorder: on every tick pulls a fresh snapshot (the only live read the
/// protocol does — both region images), decodes the selected channels, appends them to a
/// ring of samples + running stats + the event engine, and appends one CSV row.
/// Read-only by construction: its sole ECU operation is <see cref="EcuClient.Refresh"/>.</summary>
public sealed class ChannelLogger : IDisposable
{
    /// <summary>Chart transfer for logger consumers: timestamped samples (already decimated).</summary>
    public sealed record ChartSeries(int Id, string Name, string? Unit,
        IReadOnlyList<DateTime> Times, IReadOnlyList<double> Values);

    /// <summary>Stop after this many failures in a row (dead cable, ECU off …) — a logger
    /// that silently swallows errors forever is worse than one that halts with a message.</summary>
    public const int MaxConsecutiveErrors = 30;

    /// <summary>Grace period for the logger task to finish inside Stop().</summary>
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

    private sealed class Entry(CatalogSetting setting, string? unit)
    {
        public CatalogSetting Setting { get; } = setting;
        public string? Unit { get; } = unit;
        public List<(DateTime At, double Value)> Samples { get; } = [];
        public StatsAccumulator Stats { get; } = new();
    }

    private readonly EcuClient _client;
    private readonly List<Entry> _entries;
    private readonly bool _needsCalibration, _needsLive; // T11: pull only the windows we log
    private readonly EventEngine _engine = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _task;
    private readonly StreamWriter? _csv;
    private readonly int _periodMs;
    private readonly int _maxSamples;
    private readonly string[] _ruleDescriptions;

    // Written by the logger task and read from the MCP thread (IsRunning, LastError,
    // Status): reads are best-effort — a stale read costs one poll, never correctness.
    private long _samples, _errors;
    private int _consecutiveErrors;
    private DateTime? _startedAtUtc, _stoppedAtUtc;
    private string? _lastError;

    public string? CsvPath { get; }
    public bool IsRunning => _startedAtUtc is not null && _stoppedAtUtc is null;

    private ChannelLogger(EcuClient client, IReadOnlyList<CatalogSetting> settings,
        IReadOnlyList<EventRule> rules, int periodMs, string? csvPath, int maxSamples)
    {
        _client = client;
        _periodMs = periodMs;
        _maxSamples = maxSamples;
        var catalog = client.Catalog;
        var scale = new UnitScale(catalog.Units);
        _entries = settings.Select(s => new Entry(s, scale.UnitLabel(s.UnitType))).ToList();
        // Live outputs (addr < 32768) all live in the cmd-33 window [HW 2026-10-26]; logging
        // only those skips the static 375 KB cmd-35 pull — 25 chunk reads become 2, and the
        // real cycle drops from the measured 1.71 s to ~0.15 s on the VCP cable.
        _needsCalibration = settings.Any(s => s.Addr is null || s.Addr < EcuSnapshot.LiveRegionAddr);
        _needsLive = settings.Any(s => s.Addr >= EcuSnapshot.LiveRegionAddr);
        foreach (var rule in rules) _engine.AddRule(rule);
        _ruleDescriptions = rules.Select(r => r.Describe()).ToArray();

        if (csvPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(csvPath))!);
            _csv = new StreamWriter(csvPath, append: false, Encoding.UTF8) { AutoFlush = true };
            CsvPath = Path.GetFullPath(csvPath);
            var header = new StringBuilder("time_utc");
            foreach (var e in _entries)
                header.Append(',').Append(CsvField(e.Setting.Name ?? e.Setting.Id?.ToString() ?? "?"));
            _csv.WriteLine(header.ToString());
        }

        _startedAtUtc = DateTime.UtcNow;
        _task = Task.Run(RunAsync);
    }

    /// <summary>Spawns the background loop. Settings/rules were resolved against the
    /// catalog by the caller; nothing here touches the bus yet.</summary>
    public static ChannelLogger Start(EcuClient client, IReadOnlyList<CatalogSetting> settings,
        IReadOnlyList<EventRule> rules, int periodMs, string? csvPath, int maxSamples = 36000)
    {
        if (settings.Count == 0) throw new ArgumentException("nothing to log — pass channel ids/names");
        return new ChannelLogger(client, settings, rules, periodMs, csvPath, maxSamples);
    }

    private async Task RunAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            var began = DateTime.UtcNow;
            try
            {
                var snapshot = _client.Refresh(_needsCalibration, _needsLive);
                var at = DateTime.UtcNow;
                lock (_gate)
                {
                    var row = new StringBuilder(at.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture));
                    foreach (var entry in _entries)
                    {
                        row.Append(',');
                        var reading = snapshot.Read(entry.Setting);
                        if (reading is null) continue; // empty field — the channel vanished mid-run
                        if (reading.OutOfRange) continue; // ECU not-ready sentinel (INT32_MIN λ, raw-0
                                                          // temps): empty CSV field, out of chart/stats/events
                        row.Append(reading.Value.ToString("0.######", CultureInfo.InvariantCulture));
                        entry.Samples.Add((at, reading.Value));
                        if (entry.Samples.Count > _maxSamples)
                            entry.Samples.RemoveRange(0, entry.Samples.Count - _maxSamples);
                        entry.Stats.Add(reading.Value, at);
                        if (entry.Setting.Id is { } id)
                            _engine.Feed(new Sample(id, at, reading.Value));
                    }
                    _csv?.WriteLine(row.ToString());
                    _samples++;
                }
                _consecutiveErrors = 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _lastError = ex.Message;
                Interlocked.Increment(ref _errors);
                if (++_consecutiveErrors >= MaxConsecutiveErrors) break;
                // user released the cable for NSP — the logger must not fight over the port
                if (!_client.CableEnabled) break;
            }
            if (_cts.IsCancellationRequested) break;

            var remaining = _periodMs - (int)(DateTime.UtcNow - began).TotalMilliseconds;
            try { await Task.Delay(Math.Max(0, remaining), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
        _stoppedAtUtc = DateTime.UtcNow;
        lock (_gate) _csv?.Dispose();
    }

    public void Stop()
    {
        _cts.Cancel();
        try { _task.Wait(StopTimeout); }
        catch (AggregateException) { /* cancellation races are expected */ }
        // a fault after the loop (e.g. the final CSV flush) would otherwise vanish
        if (_task.IsFaulted && _task.Exception is { } fault)
            _lastError = fault.GetBaseException().Message;
    }

    // ------------------------------------------------------------------ readers

    public (bool Running, long Samples, long Errors) Status() => (IsRunning, Interlocked.Read(ref _samples), Interlocked.Read(ref _errors));

    public IReadOnlyList<ChannelStats> Stats()
    {
        lock (_gate)
            return _entries.Select(e => e.Stats.Snapshot(
                e.Setting.Name ?? e.Setting.Id?.ToString() ?? "?", e.Unit)).ToList();
    }

    public IReadOnlyList<LogEvent> Events(int limit = 200)
    {
        var all = _engine.Events;
        return all.Count <= limit ? all : all.Skip(all.Count - limit).ToList();
    }

    /// <summary>Decimated copy of the ring for chart consumers (≤ maxPoints per series).</summary>
    public IReadOnlyList<ChartSeries> GetSeries(int maxPoints = 800)
    {
        lock (_gate)
        {
            return _entries.Select(e =>
            {
                var step = Math.Max(1, (int)Math.Ceiling(e.Samples.Count / (double)maxPoints));
                var times = new List<DateTime>((e.Samples.Count + step - 1) / step);
                var values = new List<double>(times.Capacity);
                for (var i = 0; i < e.Samples.Count; i += step)
                {
                    times.Add(e.Samples[i].At);
                    values.Add(e.Samples[i].Value);
                }
                return new ChartSeries(e.Setting.Id ?? -1,
                    e.Setting.LongName ?? e.Setting.Name ?? e.Setting.Id?.ToString() ?? "?",
                    e.Unit, times, values);
            }).ToList();
        }
    }

    public string[] RuleDescriptions => _ruleDescriptions;
    public DateTime? StartedAtUtc => _startedAtUtc;
    public DateTime? StoppedAtUtc => _stoppedAtUtc;
    public string? LastError => _lastError;
    public int PeriodMs => _periodMs;

    private static string CsvField(string field) =>
        field.Contains(',') || field.Contains('"') ? '"' + field.Replace("\"", "\"\"") + '"' : field;

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }
}
