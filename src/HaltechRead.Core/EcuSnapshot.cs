using HaltechRead.Protocol;

namespace HaltechRead.Core;

/// <summary>Decoded value of one setting/channel cell.</summary>
public sealed record Reading(
    CatalogSetting Setting,
    long Raw,
    double Value,
    string? Unit,
    string Text,
    EcuCommand Region,
    int Addr)
{
    public int? Id => Setting.Id;
    public string? Name => Setting.Name;
    public string Label => Setting.Label;
    /// <summary>Enum label from the catalog (ListItem_*) if the value has one.</summary>
    public string? EnumLabel => Setting.Enum is not null && Setting.Enum.TryGetValue(Raw.ToString(), out var t) ? t : null;
    /// <summary>True when the raw cell is outside the catalog Min/Max. The catalog thresholds
    /// are RAW values — the hdef keys literally read MIN_RAW_VALUE / MAX_RAW_VALUE
    /// (e.g. Coolant [2331;6231] = −40…350 °C in dezi-Kelvin, BAT_V_mv [0;18000], wideband
    /// λ [−110;1600]). Comparing them against the scaled Value instead flagged every valid
    /// temperature (51.1 °C &lt; 2331); comparing against Raw catches the ECU's not-ready
    /// sentinels — wideband not-ready raw (INT32_MIN in the fixture; the 2026-10-26 visit
    /// log recorded −2147483644, equally out of range) and raw 0 ECU_INT_TEMP — while
    /// leaving live values alone.</summary>
    public bool OutOfRange =>
        (Setting.Min.HasValue && Raw < Setting.Min.Value) || (Setting.Max.HasValue && Raw > Setting.Max.Value);

    /// <summary>Sentinel/out-of-range cells render as an em dash; the raw stays available.</summary>
    public string Display => OutOfRange ? "—" : Text;
}

/// <summary>Read-side façade: catalog + the two memory images pulled from the ECU →
/// decoded values. Mirrors NSP's Framework/Setting read path (docs/protocol/02 §4):
/// catalog <c>addr</c> is an OFFSET INTO the region image (frame address = region base +
/// addr). [HW 2026-10-26, Elite 1500 fw 3.13.4] hdef carries NO region attribute — the
/// address magnitude alone picks the window: addr &lt; 32768 → cmd-33 RAM window
/// (base 0x1400), which holds BOTH calibration tables AND every live output channel
/// (BAT_V_mv@204=12199, RPM@872=0, TPS@11484=27, VREF@8 drifting with ADC noise);
/// addr ≥ 32768 → cmd-35 window (base 0x20000) — live settings/scratch, plus static
/// scaling tables, byte-identical across 34 reads in 12 min with ignition ON.</summary>
public sealed class EcuSnapshot
{
    private readonly Catalog _catalog;
    private readonly UnitScale _scale;
    private readonly byte[]? _calibration; // cmd 33 image (32 768 B)
    private readonly byte[]? _live;        // cmd 35 image (375 808 B)

    /// <summary>Addrs at or above this value are fetched from the cmd-35 window
    /// (see <see cref="PickImage"/>); below it — from cmd 33. Public so pollers
    /// (ChannelLogger) can decide which windows they actually need.</summary>
    public const int LiveRegionAddr = 32768;

    public EcuSnapshot(Catalog catalog, byte[]? calibrationImage, byte[]? liveImage)
    {
        _catalog = catalog;
        _scale = new UnitScale(catalog.Units);
        _calibration = calibrationImage;
        _live = liveImage;
    }

    public Catalog Catalog => _catalog;
    public UnitScale Scale => _scale;
    public bool HasCalibration => _calibration is not null;
    public bool HasLive => _live is not null;

    public Reading? Read(int dataId) => _catalog.FindById(dataId) is { } s ? Read(s) : null;
    public Reading? Read(string name) => _catalog.FindByName(name) is { } s ? Read(s) : null;

    /// <summary>Decode one scalar/multi-cell setting from the images. Multi-cell
    /// (array/table) settings return the first cell — use <see cref="ReadCells"/> for all.</summary>
    public Reading? Read(CatalogSetting setting) => ReadCells(setting).FirstOrDefault();

    /// <summary>All cells of a scalar (1 cell), array or table setting, in
    /// slice→row→col order (cell traversal per c\CC.cs:303+, docs/protocol/02 §6).</summary>
    public IReadOnlyList<Reading> ReadCells(CatalogSetting setting)
    {
        if (setting.Addr is null || setting.Type is null) return [];
        var (region, image) = PickImage(setting);
        if (image is null) return [];

        var result = new List<Reading>(Math.Max(1, setting.Dims?.CellCount ?? 1));
        var cellBytes = setting.Type.Bytes;
        var cells = Math.Max(1, setting.Dims?.CellCount ?? 1);
        for (var i = 0; i < cells; i++)
        {
            // Cells are densely packed (u8/u16/i32…); the 4-byte alignment constraint of
            // Elite reads applies to bus requests only (handled in EcuSession).
            var addr = setting.Addr.Value + i * cellBytes;
            if (addr + cellBytes > image.Length) break;
            var raw = ValueDecoder.Decode(image, addr, setting.Type);
            var value = _scale.Convert(setting.UnitType, raw);
            result.Add(new Reading(setting, raw, value, _scale.UnitLabel(setting.UnitType),
                _scale.Format(setting.UnitType, raw), region, addr));
        }
        return result;
    }

    private (EcuCommand Region, byte[]? Image) PickImage(CatalogSetting setting)
    {
        // [HW 2026-10-26] addr magnitude is the ONLY region selector (hdef has no region
        // attribute; the old Global-flag rule made every live channel read region 35 and
        // show garbage — BAT 0 V, coolant −273 °C). Region-33 window is verified live:
        // VREF@8 drifted 4875→4860 across the 12-minute ignition-ON capture.
        var addr = setting.Addr!.Value;
        return addr >= LiveRegionAddr
            ? (EcuCommand.Live, _live)
            : (EcuCommand.Calibration, _calibration);
    }
}
