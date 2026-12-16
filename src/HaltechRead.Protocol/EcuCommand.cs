namespace HaltechRead.Protocol;

/// <summary>NSP command enum <c>A.f</c> (re\nsp-src\A\F.cs:732-754). Read-only subset is
/// used by us; entries are kept documented but never issued for writing.</summary>
public enum EcuCommand : byte
{
    /// <summary>0 <c>f.au</c> — identity/control block at raw address 0.</summary>
    Identity = 0,
    /// <summary>33 <c>f.aX</c> — calibration image (Elite: base 5120, 32 768 B).</summary>
    Calibration = 33,
    /// <summary>34 <c>f.ax</c> — 16 KB region @ 65 536 (content [UNVERIFIED]).</summary>
    Region34 = 34,
    /// <summary>35 <c>f.aY</c> — live/EE image (Elite: base 131 072, 375 808 B).</summary>
    Live = 35,
    /// <summary>36 <c>f.ay</c> — 112 B @ 651 264 [UNVERIFIED].</summary>
    Region36 = 36,
    /// <summary>37 <c>f.aZ</c> — 1 024 B @ 651 520 [UNVERIFIED].</summary>
    Region37 = 37,
    /// <summary>38 <c>f.az</c> — 335 B @ 652 544 [UNVERIFIED].</summary>
    Region38 = 38,
    /// <summary>40 <c>f.Ba</c> — logger/oscilloscope memory @ 0x40000000, 8 MB.
    /// Protocol-level write-disabled (BG=0, A\F.cs:390-395).</summary>
    LogMemory = 40,
    /// <summary>42 <c>f.Bb</c> — object protocol (sub-commands; DTC directory [UNVERIFIED]).</summary>
    Objects = 42,
}

/// <summary>Per-command memory geometry for Elite-family products (product 8/10),
/// from <c>A\F.cs:330-401</c>. <see cref="BaseAddress"/> is added to a region offset to
/// obtain the absolute frame address (except <see cref="EcuCommand.Identity"/>).</summary>
public readonly record struct MemoryRegion(uint BaseAddress, uint Size, uint MaxReadChunk, bool WriteDisabled)
{
    /// <summary>Read chunks must additionally be multiples of 4 for cmd 33/35 (align
    /// Bg=BH=4, A\F.cs:358-359).</summary>
    public const uint EliteReadAlignment = 4;

    public static MemoryRegion For(EcuCommand cmd) => cmd switch
    {
        EcuCommand.Identity => new MemoryRegion(0, 1024, 2048, WriteDisabled: false),
        EcuCommand.Calibration => new MemoryRegion(5120, 32768, 16384, WriteDisabled: false),
        EcuCommand.Region34 => new MemoryRegion(65536, 16384, 16384, WriteDisabled: false),
        EcuCommand.Live => new MemoryRegion(131072, 375808, 16384, WriteDisabled: false),
        EcuCommand.Region36 => new MemoryRegion(651264, 112, 16384, WriteDisabled: false),
        EcuCommand.Region37 => new MemoryRegion(651520, 1024, 16384, WriteDisabled: false),
        EcuCommand.Region38 => new MemoryRegion(652544, 335, 16384, WriteDisabled: false),
        EcuCommand.LogMemory => new MemoryRegion(0x40000000, 8 * 1024 * 1024, 16384, WriteDisabled: true),
        _ => throw new ArgumentOutOfRangeException(nameof(cmd), cmd, "no Elite memory map for this command"),
    };
}
