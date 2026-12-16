namespace HaltechRead.Core;

/// <summary>Piecewise-linear raw→engineering conversion, mirroring NSP's b.bS
/// (re\nsp-src\B\BS.cs:2502-2585): find the bracketing scale points and interpolate;
/// below/above the ends use the end segment (linear extrapolation, as NSP does).
/// Unit table facts (docs/protocol/02 §5): Temperature is stored in deci-Kelvin
/// (raw 2731 = 0 °C), Time_us has 1e6 raw = 1 s, etc.</summary>
public sealed class UnitScale
{
    private readonly Dictionary<int, CatalogUnit> _defaultByType;

    public UnitScale(IEnumerable<CatalogUnit> units)
    {
        // First entry per unitType = the group's default unit (metric default in NSP).
        _defaultByType = units
            .GroupBy(u => u.UnitType)
            .ToDictionary(g => g.Key, g => g.OrderBy(u => u.IndexInGroup).First());
        // Convert/Inverse walk the point list in order, but some hdef units list their
        // scale points descending. Sort once at load so interpolation always sees
        // ascending raw order.
        foreach (var unit in _defaultByType.Values)
            unit.Points = unit.Points.OrderBy(p => p.Raw).ToList();
    }

    public CatalogUnit? UnitFor(int unitType) => _defaultByType.GetValueOrDefault(unitType);

    public string? UnitLabel(int? unitType)
    {
        if (unitType is null) return null;
        var unit = _defaultByType.GetValueOrDefault(unitType.Value);
        return unit?.LongUnit ?? unit?.Unit;
    }

    public int DecimalsFor(int? unitType) =>
        unitType is null ? 0 : _defaultByType.GetValueOrDefault(unitType.Value)?.Decimals ?? 0;

    /// <summary>Engineering value for a raw ECU integer. Missing unit entry or a
    /// degenerate scale ⇒ pass-through (raw value).</summary>
    public double Convert(int? unitType, long raw)
    {
        if (unitType is null) return raw;
        // Hex(102) and h:m-formatted time (118) are display-only formats — keep raw.
        if (unitType is 102 or 118) return raw;
        var unit = UnitFor(unitType.Value);
        if (unit is null || unit.Points.Count < 2) return raw;
        return Interpolate(unit.Points, raw);
    }

    /// <summary>Formatted engineering value + unit label, e.g. "850 RPM", "92.5 °C".</summary>
    public string Format(int? unitType, long raw, IFormatProvider? provider = null)
    {
        provider ??= System.Globalization.CultureInfo.InvariantCulture;
        var value = Convert(unitType, raw);
        var decimals = DecimalsFor(unitType);
        var text = value.ToString($"F{decimals}", provider);
        if (unitType == 102) text = "0x" + raw.ToString("X8");
        var label = UnitLabel(unitType);
        return label is null ? text : $"{text} {label}";
    }

    private static double Interpolate(IReadOnlyList<ScalePoint> pts, long raw)
    {
        // below first / above last segment → extrapolate with that segment (NSP does the same)
        var i = 1;
        while (i < pts.Count - 1 && pts[i].Raw < raw) i++;
        return Segment(pts[i - 1], pts[i]).Apply(raw);
    }

    /// <summary>Engineering → raw (the simulation/fixture counterpart of
    /// <see cref="Convert"/>): pick the segment whose scaled range contains the value and
    /// invert it; outside the ends extrapolate like NSP does. Non-monotonic or missing
    /// scales ⇒ pass-through.</summary>
    public double Inverse(int? unitType, double value)
    {
        if (unitType is null || unitType is 102 or 118) return value;
        var unit = UnitFor(unitType.Value);
        if (unit is null || unit.Points.Count < 2) return value;
        var pts = unit.Points;
        static double Invert(Line s, double y) =>
            Math.Abs(s.Slope) < 1e-12 ? y : (y - s.Intercept) / s.Slope;
        for (var i = 1; i < pts.Count; i++)
        {
            var (lo, hi) = (Math.Min(pts[i - 1].Scaled, pts[i].Scaled),
                            Math.Max(pts[i - 1].Scaled, pts[i].Scaled));
            if (value >= lo && value <= hi) return Invert(Segment(pts[i - 1], pts[i]), value);
        }
        return value < pts[0].Scaled
            ? Invert(Segment(pts[0], pts[1]), value)
            : Invert(Segment(pts[^2], pts[^1]), value);
    }

    private readonly record struct Line(double Slope, double Intercept)
    {
        public double Apply(double x) => Slope * x + Intercept;
    }

    private static Line Segment(ScalePoint a, ScalePoint b)
    {
        var dx = (double)b.Raw - a.Raw;
        if (Math.Abs(dx) < double.Epsilon) return new Line(0, a.Scaled);
        var m = (b.Scaled - a.Scaled) / dx;
        return new Line(m, a.Scaled - m * a.Raw);
    }
}
