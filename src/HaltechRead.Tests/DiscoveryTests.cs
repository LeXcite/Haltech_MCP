using HaltechRead.Mcp;
using HaltechRead.Protocol;
using HaltechRead.Transport;
using Xunit;

namespace HaltechRead.Tests;

/// <summary>Finding the Haltech among whatever else is plugged in. VCP probing: the
/// identity answer is the identification — a foreign device fails the frame, a silent
/// one times out; D2XX: NSP's own VID/PID table (FtdiNative.KnownCableIds). The winner
/// is cached into the config for the process lifetime, a dead pin is rediscovered once,
/// and a silent ECU on a live port is NOT (that is the ignition, not the address).
/// All seams (ports/linker/d2xx) keep this hardware-free.</summary>
public class DiscoveryTests
{
    // ------------------------------------------------------------- probe fixtures

    /// <summary>A device that opens fine but never answers — the ECU-off / NSP-holding
    /// case: the identity read times out (wrapped into ProtocolException by the session),
    /// and the probe moves on to the next candidate.</summary>
    private sealed class SilentLink : IEcuLink
    {
        public bool IsOpen { get; private set; }
        public void Open() => IsOpen = true;
        public void Write(ReadOnlySpan<byte> data, EcuCommand? command = null) { }
        public void ReadExactly(Span<byte> buffer) => throw new TimeoutException("device silent");
        public void Purge() { }
        public void Dispose() => IsOpen = false;
    }

    /// <summary>A port that rejects at open time — the stale-pin case (renumbered,
    /// moved to another USB slot, held by NSP). Open-phase IOException means "wrong
    /// address"; unlike the silent link it triggers one rediscovery.</summary>
    private sealed class DeadOpenLink : IEcuLink
    {
        public bool IsOpen => false;
        public void Open() => throw new IOException("Could not find port 'COM5'.");
        public void Write(ReadOnlySpan<byte> data, EcuCommand? command = null) => throw new InvalidOperationException("dead");
        public void ReadExactly(Span<byte> buffer) => throw new InvalidOperationException("dead");
        public void Purge() { }
        public void Dispose() { }
    }

    /// <summary>The fake ECU answering fw 3.13.4 / product 8 (Elite 1500) — a probe's
    /// successful identity read is exactly what makes a port "the Haltech".</summary>
    private static SimulatedLink Haltech() => new([]);

    private static FtdiDeviceInfo Device(string serial, uint id) => new(serial, "USB serial device", id);

    private static readonly FtdiDeviceInfo ForeignDevice = Device("ZZ9999", 0x12345678);
    private static readonly FtdiDeviceInfo KnownCable = Device("FT12345", (0x0403u << 16) | 0x6014); // FT232H — NSP's cable signature

    // ------------------------------------------------------------- FindVcpPort

    [Fact]
    public void FindVcpPort_SkipsSilentPorts_TheAnsweringOneWins()
    {
        var probed = new List<string>();
        IEcuLink Linker(string port)
        {
            probed.Add(port);
            return port == "COM7" ? Haltech() : new SilentLink();
        }

        var found = EcuDiscovery.FindVcpPort(["COM5", "COM7", "COM9"], Linker);

        Assert.Equal("COM7", found);
        Assert.Equal(["COM5", "COM7"], probed); // the winner stops the sweep
    }

    [Fact]
    public void FindVcpPort_NothingAnswers_ThrowsListingEveryTriedPort()
    {
        var ex = Assert.Throws<InvalidOperationException>(
            () => EcuDiscovery.FindVcpPort(["COM5", "COM8"], _ => new SilentLink()));

        Assert.Contains("COM5", ex.Message);
        Assert.Contains("COM8", ex.Message);
        Assert.Contains("ignition", ex.Message); // actionable: the ECU is off or NSP holds the cable
    }

    [Fact]
    public void FindVcpPort_NoPortsAtAll_ThrowsAwakeHint()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => EcuDiscovery.FindVcpPort([], _ => Haltech()));
        Assert.Contains("ignition", ex.Message);
    }

    // ------------------------------------------------------------- FindD2xxSerial

    [Fact]
    public void FindD2xxSerial_UnknownDevicesIgnored_TheKnownCableWins()
    {
        var serial = EcuDiscovery.FindD2xxSerial(() => [ForeignDevice, KnownCable]);
        Assert.Equal("FT12345", serial);
    }

    [Fact]
    public void FindD2xxSerial_NoKnownCable_ThrowsPreferVcpAdvice()
    {
        // [HW 2026-10-26] the real cable enumerated with an empty serial + VID_0x0000&PID_0x0008
        var ex = Assert.Throws<InvalidOperationException>(
            () => EcuDiscovery.FindD2xxSerial(() => [ForeignDevice]));
        Assert.Contains("vcp", ex.Message);
        Assert.Contains("--list", ex.Message);
    }

    [Fact]
    public void FindD2xxSerial_TwoKnownCables_ThrowsAmbiguousWithBoth()
    {
        var other = Device("FT67890", (0x16D0u << 16) | 0x0EC7);
        var ex = Assert.Throws<InvalidOperationException>(
            () => EcuDiscovery.FindD2xxSerial(() => [KnownCable, other]));
        Assert.Contains("FT12345", ex.Message);
        Assert.Contains("FT67890", ex.Message);
    }

    // ------------------------------------------------------------- OpenWithDiscovery

    [Fact]
    public void OpenWithDiscovery_UnpinnedVcp_FindsThePortAndCachesIt()
    {
        var config = new AppConfig { Transport = TransportKind.Vcp };

        var (_, _, identity) = LinkFactory.OpenWithDiscovery(
            config, vcpPorts: ["COM7"], linker: _ => Haltech());

        Assert.Equal("Elite 1500", identity.ProductName); // the probe's answer is the identification
        Assert.Equal("COM7", config.ComPort);            // cached — later connects skip probing
    }

    [Fact]
    public void OpenWithDiscovery_CachedWinner_SkipsProbingEntirely()
    {
        var config = new AppConfig { Transport = TransportKind.Vcp, ComPort = "COM7" };
        var opened = new List<string>();

        var (_, _, identity) = LinkFactory.OpenWithDiscovery(
            config, vcpPorts: [], // empty on purpose: a stray probe would throw on 0 ports
            linker: port => { opened.Add(port); return Haltech(); });

        Assert.NotNull(identity);
        Assert.Equal(["COM7"], opened); // opened at the cached address — zero probes
    }

    [Fact]
    public void OpenWithDiscovery_StalePinnedPort_RediscoveredOnce()
    {
        var config = new AppConfig { Transport = TransportKind.Vcp, ComPort = "COM5" }; // stale pin
        var attempts = new List<string>();
        IEcuLink Linker(string port)
        {
            attempts.Add(port);
            return port == "COM5" ? new DeadOpenLink() : Haltech();
        }

        var (_, _, identity) = LinkFactory.OpenWithDiscovery(config, vcpPorts: ["COM5", "COM7"], linker: Linker);

        Assert.NotNull(identity);
        Assert.Equal("COM7", config.ComPort);            // rediscovered + re-cached
        Assert.Equal("COM5", attempts[0]);
        Assert.DoesNotContain("COM5", attempts.Skip(1)); // the dead pin is not retried
    }

    [Fact]
    public void OpenWithDiscovery_SilentEcuOnLivePort_ThrowsWithoutRediscovery()
    {
        // The port is right, the ignition is the problem: sweeping other ports would
        // only add latency before the same honest error. The session wraps the timeout
        // into ProtocolException — an identity-phase failure, not an address rejection.
        var config = new AppConfig { Transport = TransportKind.Vcp, ComPort = "COM7" };
        var opened = new List<string>();

        var ex = Assert.Throws<ProtocolException>(() =>
            LinkFactory.OpenWithDiscovery(config, vcpPorts: ["COM9"],
                linker: port => { opened.Add(port); return new SilentLink(); }));

        Assert.IsType<TimeoutException>(ex.InnerException);
        Assert.Equal(["COM7"], opened); // single open at the pinned port — no sweep
    }
}
