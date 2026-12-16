using HaltechRead.Core;
using HaltechRead.Protocol;

namespace HaltechRead.Mcp;

/// <summary>Owns the (exclusive) ECU cable, the offline catalog, and the cached region
/// images that back an <see cref="EcuSnapshot"/>. Read-only by construction: the only
/// EcuSession calls here are ReadIdentity/ReadMemory/ReadRegion.
/// The cable is a shared resource: <see cref="ReleaseCable"/> hands the physical port
/// over to Haltech NSP without stopping the application/MCP endpoint; the cached
/// snapshot and the whole catalog keep working meanwhile.</summary>
public sealed class EcuClient : IDisposable
{
    private readonly AppConfig _config;
    private readonly Catalog _catalog;
    private readonly TrafficLog _traffic;
    private readonly object _gate = new();

    private IEcuLink? _link;
    private EcuSession? _session;
    private IdentityBlob? _identity;
    private EcuSnapshot? _snapshot;
    private DateTime? _snapshotAt;
    private byte[]? _calibration; // cached cmd-33 image (partial refreshes merge through it)
    private byte[]? _live;        // cached cmd-35 image
    private bool _cableEnabled = true;
    private string? _releaseError;
    // Idle cable release: the handle is closed after a quiet period so NSP (or any
    // second owner) can take the port; identity + snapshot survive, next read reconnects.
    private readonly int _idleReleaseSeconds;
    private Timer? _idleTimer;
    private DateTime _lastTouchUtc = DateTime.UtcNow;

    public EcuClient(AppConfig config)
    {
        _config = config;
        if (config.CatalogPath is null || !File.Exists(config.CatalogPath))
            throw new FileNotFoundException(
                "settings catalog JSON not found — generate it with tools/extract_nsp_catalog.py and pass --catalog");
        _catalog = Catalog.LoadFile(config.CatalogPath);
        _traffic = new TrafficLog(config.LogDirectory);
        _idleReleaseSeconds = config.IdleReleaseSeconds;
        if (_idleReleaseSeconds > 0)
            _idleTimer = new Timer(_ => MaybeIdleRelease(), null,
                TimeSpan.FromSeconds(_idleReleaseSeconds),
                TimeSpan.FromSeconds(_idleReleaseSeconds));
    }

    public Catalog Catalog => _catalog;
    /// <summary>Where dumps/traffic/record CSVs go (null disables file output).</summary>
    public string? LogDirectory => _config.LogDirectory;
    public bool IsConnected => _session is not null;
    public string TransportDescription => _config.Transport.ToString().ToLowerInvariant();
    /// <summary>The environment address the live link occupies (COM port name / FTDI
    /// serial); null while the cable is closed. status reports it, so a client can
    /// always tell which physical cable it is talking to.</summary>
    public string? LinkAddress { get { lock (_gate) return _link?.Address; } }
    public TimeSpan? SnapshotAge => _snapshotAt is null ? null : DateTime.UtcNow - _snapshotAt;
    public IdentityBlob? Identity => _identity;
    public EcuSession? Session => _session;
    /// <summary>Snapshot staleness threshold from config; status auto-refreshes past it.</summary>
    public int StaleSeconds => _config.StaleSeconds;
    /// <summary>Set when closing the cable handle failed — the port may still be held
    /// (e.g. NSP grabbed it mid-release). The next successful connect clears it.</summary>
    public string? LastReleaseError => _releaseError;

    /// <summary>False while the cable is released for NSP. All cable operations throw a
    /// clear, actionable message in that state — never silently queue or retry.</summary>
    public bool CableEnabled
    {
        get { lock (_gate) return _cableEnabled; }
        set
        {
            lock (_gate)
            {
                if (_cableEnabled == value) return;
                _cableEnabled = value;
                if (!_cableEnabled) CloseLinkLocked();
            }
        }
    }

    /// <summary>Opens the exclusive cable handle (unless released) and reads identity.
    /// Address resolution is on-demand (EcuDiscovery): a pinned comPort/serial wins;
    /// an unpinned transport probes the environment on this first hardware call and
    /// caches the winner into the config for the process lifetime.</summary>
    public IdentityBlob Connect()
    {
        Touch();
        lock (_gate)
        {
            if (!_cableEnabled)
                throw new InvalidOperationException(
                    "cable is released for NSP — re-enable the cable to read the ECU again");
            if (_session is not null) return _identity!;
            // Open fully before publishing: a failed open must not leave a session
            // without an identity behind, or IsConnected would lie about the cable.
            // OpenWithDiscovery disposes the half-open link itself on every failure.
            var (link, session, identity) = LinkFactory.OpenWithDiscovery(_config, _catalog, _traffic.Record);
            _link = link;
            _session = session;
            _identity = identity;
            _releaseError = null;
        }
        return _identity;
    }

    /// <summary>Closes the cable handle but keeps identity/snapshot for display. Safe to
    /// call at any time; NSP can open the port right after this returns.</summary>
    public void ReleaseCable()
    {
        lock (_gate)
        {
            _cableEnabled = false;
            CloseLinkLocked();
        }
    }

    private void CloseLinkLocked()
    {
        try { _link?.Dispose(); }
        catch (Exception ex) { _releaseError = ex.Message; } // the port may still be held by us
        _link = null;
        _session = null;
    }

    /// <summary>Records activity; the idle timer only releases a cable that has been
    /// quiet for the whole configured period. Every cable-touching read calls this
    /// (directly or through Connect).</summary>
    private void Touch() => _lastTouchUtc = DateTime.UtcNow;

    private void MaybeIdleRelease()
    {
        lock (_gate)
        {
            if (_session is null || !_cableEnabled) return; // nothing open, or released for NSP
            if ((DateTime.UtcNow - _lastTouchUtc).TotalSeconds < _idleReleaseSeconds) return;
            CloseLinkLocked(); // identity + snapshot + cableEnabled survive; next read reconnects
            Console.Error.WriteLine(
                $"cable auto-released after {_idleReleaseSeconds}s idle — the next read reconnects");
        }
    }

    /// <summary>Pull both region images (cmd 33 + cmd 35) and rebuild the snapshot.
    /// ~400 KB over the cable — the one operation with a real cost, so it is explicit.</summary>
    public EcuSnapshot Refresh() => Refresh(calibration: true, live: true);

    /// <summary>Pull only the requested regions; the image cache of the skipped region
    /// stays as-is (a later full read merges it back in). [HW 2026-10-26 visit] the
    /// cmd-35 window is byte-identical for hours at ignition-ON, while every live output
    /// sits in cmd 33 — a logger on live channels only needs 32 KB/cycle, not 400 KB:
    /// 1.71 s cycles drop to ~0.15 s (2 chunk reads vs 25).</summary>
    public EcuSnapshot Refresh(bool calibration, bool live)
    {
        if (!calibration && !live)
            throw new ArgumentException("nothing to refresh — pass calibration and/or live");
        Connect();
        EcuSnapshot snapshot;
        lock (_gate)
        {
            var session = _session ?? throw new InvalidOperationException("cable was released during refresh");
            if (calibration) _calibration = session.ReadRegion(EcuCommand.Calibration);
            if (live) _live = session.ReadRegion(EcuCommand.Live);
            snapshot = new EcuSnapshot(_catalog, _calibration, _live);
            _snapshot = snapshot;
            _snapshotAt = DateTime.UtcNow;
        }
        return snapshot;
    }

    /// <summary>Cached snapshot without touching the bus (null when nothing pulled yet).</summary>
    public EcuSnapshot? PeekSnapshot() => _snapshot;

    public byte[] ReadLogMemory(uint offset, uint length)
    {
        Connect();
        lock (_gate)
        {
            var session = _session ?? throw new InvalidOperationException("cable was released during log read");
            return session.ReadMemory(EcuCommand.LogMemory, offset, length);
        }
    }

    /// <summary>Best-effort identity for status: never throws, reports why not.</summary>
    public (IdentityBlob? Identity, string? Error) TryIdentity()
    {
        Touch(); // a status call is activity even when the cached identity answers
        if (_identity is not null && (_session is not null || !CableEnabled))
            return (_identity, CableEnabled ? null : "cable released — cached identity shown");
        try { return (Connect(), null); }
        catch (Exception ex) { return (_identity, ex.Message); }
    }

    public void Dispose()
    {
        _idleTimer?.Dispose();
        lock (_gate) CloseLinkLocked();
        _traffic.Dispose();
    }
}
