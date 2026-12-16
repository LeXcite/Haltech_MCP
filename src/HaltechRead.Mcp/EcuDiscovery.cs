using HaltechRead.Protocol;
using HaltechRead.Transport;

namespace HaltechRead.Mcp;

/// <summary>Finding the Haltech among whatever else is plugged in. Both strategies are
/// lazy — they run on the first hardware call, never at startup (the lazy-port contract).
/// NSP does its own discovery (c\cF.cs: VID/PID matching, previously-used ports remembered
/// under %APPDATA%); we mirror the cable side and add a wire-level probe for VCP, the path
/// the 2026-10-26 hardware visit proved reliable (D2XX enumeration was broken there).</summary>
public static class EcuDiscovery
{
    /// <summary>Wall-clock budget for one probe's identity read before the port is
    /// judged busy / silent / foreign and skipped.</summary>
    public const int ProbeReadTimeoutMs = 700;

    /// <summary>Probes COM ports one by one with a single identity read (Retries = 0):
    /// the first port answering with a plausible Haltech identity wins. The answer is
    /// the identification — a foreign device cannot pass the NSP frame CRC + identity
    /// parse, and a silent one (ECU off, nothing attached, NSP holding it) times out.</summary>
    public static string FindVcpPort(IEnumerable<string>? ports = null,
        Func<string, IEcuLink>? linker = null, int readTimeoutMs = ProbeReadTimeoutMs)
    {
        var candidates = (ports ?? SerialVcpLink.AvailablePorts).ToArray();
        foreach (var port in candidates)
        {
            IEcuLink? link = null;
            try
            {
                link = linker is not null ? linker(port) : new SerialVcpLink(port, readTimeoutMs: readTimeoutMs);
                link.Open();
                var session = new EcuSession(link) { Retries = 0 };
                var identity = session.ReadIdentity();
                // fw major 1..99: an all-zero blob (or a device without firmware) is not an ECU
                if (identity.Firmware.Major is >= 1 and <= 99) return port;
            }
            catch { /* busy, silent, or foreign — the next candidate */ }
            finally { try { link?.Dispose(); } catch { /* probe handles are best effort */ } }
        }
        throw new InvalidOperationException(
            $"no Haltech answered on {candidates.Length} COM port(s)" +
            (candidates.Length > 0 ? $" ({string.Join(", ", candidates)})" : string.Empty) +
            " — is the ECU awake (ignition ON)? is NSP holding the cable? run --list to see the environment");
    }

    /// <summary>Picks the Haltech cable among FTDI devices by NSP's own VID/PID table
    /// (FtdiNative.KnownCableIds). The 2026-10-26 visit saw D2XX enumeration report an
    /// empty serial and VID_0x0000&amp;PID_0x0008 for the real cable — when no known
    /// cable is visible, the honest advice is VCP.</summary>
    public static string FindD2xxSerial(Func<IReadOnlyList<FtdiDeviceInfo>>? enumerator = null)
    {
        IReadOnlyList<FtdiDeviceInfo> devices;
        try { devices = (enumerator ?? FtdiD2xxLink.Enumerate)(); }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                $"FTDI enumeration failed ({ex.Message}) — D2XX is the fragile path on this cable; prefer transport vcp", ex);
        }
        var known = devices.Where(d => d.SerialNumber.Length > 0 && d.IsKnownHaltechCable()).ToArray();
        return known.Length switch
        {
            1 => known[0].SerialNumber,
            0 => throw new InvalidOperationException(
                $"no known Haltech cable among {devices.Count} FTDI device(s) — the cable may enumerate " +
                "with an unknown VID/PID (empty serial observed [HW 2026-10-26]); prefer transport vcp, " +
                "or pin --serial after checking --list"),
            _ => throw new InvalidOperationException(
                $"ambiguous: {known.Length} known Haltech cables ({string.Join(", ", known.Select(d => d.SerialNumber))}) — pin one with --serial"),
        };
    }
}
