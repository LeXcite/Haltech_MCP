using System.Reflection;
using System.Text;

// nspx — offline helper for Haltech NSP file formats.
// Loads NSP.dll (x86) and invokes its own obfuscated helpers to decrypt
// .hdef definition files (HEPS wrapper -> zip -> zip -> XML). Personal use only.

const string NspDir = @"C:\Program Files (x86)\Haltech\Nexus Software\Haltech NSP";
const string NspDll = NspDir + @"\NSP.dll";

// nspx ships with the repo but NSP.dll does not — say what is missing instead
// of dying in a raw Assembly.LoadFrom stack trace on a machine without NSP.
if (!File.Exists(NspDll))
{
    Console.Error.WriteLine($"nspx: NSP.dll not found at {NspDll} - install Haltech NSP (default path), or edit NspDir at the top of this file.");
    return 2;
}

AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
{
    var name = new AssemblyName(e.Name).Name;
    var candidate = Path.Combine(NspDir, name + ".dll");
    if (File.Exists(candidate)) try { return Assembly.LoadFrom(candidate); } catch { }
    return null;
};

var asm = Assembly.LoadFrom(NspDll);
Type[] types;
try { types = asm.GetTypes(); }
catch (ReflectionTypeLoadException rtle) { types = rtle.Types.Where(t => t != null).ToArray()!; }
Console.WriteLine($"types: {types.Length}");

const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

Type FindType(string namePart, Func<MethodInfo, bool> shape)
{
    var matches = types.Where(t => t.FullName != null && t.FullName.Contains(namePart)
        && t.GetMethods(F).Any(shape)).ToArray();
    if (matches.Length == 0) throw new InvalidOperationException($"type '{namePart}' not found");
    if (matches.Length > 1) Console.WriteLine($"warn: {matches.Length} matches for '{namePart}', using {matches[0].FullName}");
    return matches[0];
}

Type guidType = types.First(t => t.FullName != null && t.FullName.Contains("F28445E4"));
Type sType = FindType(".S", m => m.Name == "a" && typeof(Stream).IsAssignableFrom(m.ReturnType) && m.GetParameters().Length == 2
    && m.GetParameters().All(p => p.ParameterType == typeof(string)));
Type rType = FindType(".R", m => m.Name == "A" && m.ReturnType == typeof(bool) && m.GetParameters().Length == 1
    && m.GetParameters()[0].ParameterType == typeof(Stream));
Type mType = FindType(".M", m => m.Name == "a" && m.ReturnType == typeof(string) && m.GetParameters().Length == 0);

static string Dump(string label, string v)
{
    var hex = BitConverter.ToString(Encoding.UTF8.GetBytes(v)).Replace("-", "");
    return $"{label}: chars={v.Length} utf8hex={hex}";
}

object Call(Type t, string name, params object[] args)
{
    var want = args?.Length ?? 0;
    var mi = t.GetMethods(F).FirstOrDefault(m => m.Name == name && m.GetParameters().Length == want);
    if (mi == null) throw new InvalidOperationException($"{t.FullName}.{name}/{want} missing");
    return mi.Invoke(null, args);
}

if (args.Length == 0 || args[0] == "strings")
{
    foreach (var n in new[] { "aGV", "aGv", "aGW", "aGw", "aGX", "agG", "agg" })
        Console.WriteLine(Dump(n, (string)Call(guidType, n)));
    Console.WriteLine(Dump("M.a", (string)Call(mType, "a")));
    Console.WriteLine(Dump("M.A", (string)Call(mType, "A")));
    return 0;
}

if (args[0] == "dump" && args.Length >= 3)
{
    var inFile = args[1];
    var outFile = args[2];

    var stream = (Stream)Call(sType, "a", inFile, (string)Call(mType, "a"));
    var rIsZip = rType.GetMethods(F).First(mi => mi.Name == "A" && mi.ReturnType == typeof(bool)
        && mi.GetParameters().Length == 1 && mi.GetParameters()[0].ParameterType == typeof(Stream));
    var isZip = (bool)rIsZip.Invoke(null, new object[] { stream });
    Console.WriteLine($"after HEPS unwrap, isZip={isZip}");

    var entry1 = (string)Call(guidType, "aGv");
    var rOpen = rType.GetMethods(F).First(mi =>
    {
        var ps = mi.GetParameters();
        return mi.Name == "A" && ps.Length == 4 && ps[0].ParameterType == typeof(Stream)
            && ps[1].ParameterType == typeof(string) && ps[2].IsOut && ps[2].ParameterType.GetElementType() == typeof(Stream)
            && ps[3].ParameterType == typeof(string);
    });

    var a1 = new object?[] { stream, entry1, null, null };
    var ok1 = (bool)rOpen.Invoke(null, a1!);
    Console.WriteLine($"layer1 ok={ok1}");
    if (!ok1) return 2;
    var s2 = (Stream)a1[2]!;

    var entry2 = (string)Call(guidType, "aGW");
    var pw = (string)Call(mType, "A");
    var a2 = new object?[] { s2, entry2, null, pw };
    var ok2 = (bool)rOpen.Invoke(null, a2!);
    Console.WriteLine($"layer2 ok={ok2}");
    if (!ok2) return 3;
    var s3 = (Stream)a2[2]!;

    using var fs = File.Create(outFile);
    s3.Position = 0;
    s3.CopyTo(fs);
    Console.WriteLine($"wrote {outFile} ({new FileInfo(outFile).Length} bytes)");
    return 0;
}

if (args[0] == "allstrings")
{
    // dump the whole obfuscated string pool: index<TAB>value
    var arrF = guidType.GetField("_5", BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Public);
    var getters = guidType.GetMethods(F).Where(m => m.GetParameters().Length == 0 && m.ReturnType == typeof(string)).ToArray();
    using var w = new StreamWriter(args.Length >= 2 ? args[1] : "allstrings.txt", false);
    int i = 0;
    foreach (var m in getters)
    {
        string v = null;
        try { v = (string)m.Invoke(null, null); } catch { }
        w.WriteLine($"{i++}\t{m.Name}\t{v?.Replace("\n", "\\n").Replace("\r", "")}");
    }
    Console.WriteLine($"getters: {i}, field _5 = {arrF?.GetValue(null)?.GetType().Name}");
    return 0;
}

if (args[0] == "raw" && args.Length >= 3)
{
    // HEPS-unwrap only; dump the inner (probably zip) stream to file
    using var raw = (Stream)Call(sType, "a", args[1], (string)Call(mType, "a"));
    using var fs = File.Create(args[2]);
    raw.Position = 0;
    raw.CopyTo(fs);
    Console.WriteLine($"raw written: {new FileInfo(args[2]).Length} bytes");
    return 0;
}

if (args[0] == "layer1" && args.Length >= 3)
{
    var stream = (Stream)Call(sType, "a", args[1], (string)Call(mType, "a"));
    var entry1 = (string)Call(guidType, "aGv");
    var rOpen = rType.GetMethods(F).First(mi =>
    {
        var ps = mi.GetParameters();
        return mi.Name == "A" && ps.Length == 4 && ps[0].ParameterType == typeof(Stream)
            && ps[1].ParameterType == typeof(string) && ps[2].IsOut && ps[2].ParameterType.GetElementType() == typeof(Stream)
            && ps[3].ParameterType == typeof(string);
    });
    var a1 = new object?[] { stream, entry1, null, null };
    var ok1 = (bool)rOpen.Invoke(null, a1!);
    if (!ok1) return 2;
    using var fs = File.Create(args[2]);
    ((Stream)a1[2]!).Position = 0;
    ((Stream)a1[2]!).CopyTo(fs);
    Console.WriteLine($"layer1 written: {new FileInfo(args[2]).Length} bytes");
    return 0;
}

if (args[0] == "catalog" && args.Length >= 3)
{
    // HEPS unwrap -> zip -> `structure.xml` (entry name via agg())
    using var stream = (Stream)Call(sType, "a", args[1], (string)Call(mType, "a"));
    var entry = (string)Call(guidType, "agg");
    var rOpen = rType.GetMethods(F).First(mi =>
    {
        var ps = mi.GetParameters();
        return mi.Name == "A" && ps.Length == 4 && ps[0].ParameterType == typeof(Stream)
            && ps[1].ParameterType == typeof(string) && ps[2].IsOut && ps[2].ParameterType.GetElementType() == typeof(Stream)
            && ps[3].ParameterType == typeof(string);
    });
    var a1 = new object?[] { stream, entry, null, null };
    var ok1 = (bool)rOpen.Invoke(null, a1!);
    Console.WriteLine($"open '{entry}' ok={ok1}");
    if (!ok1) return 2;
    using var fs = File.Create(args[2]);
    ((Stream)a1[2]!).Position = 0;
    ((Stream)a1[2]!).CopyTo(fs);
    Console.WriteLine($"catalog written: {new FileInfo(args[2]).Length} bytes");
    return 0;
}

if (args[0] == "units")
{
    // Dump the built-in unit-scale table (class bS, static List<bK> aCY) as one JSON line.
    // bK: abq=UnitType, abR=UnitsGroup, abr=index-in-group, abS/abs=short/long unit strings,
    //     abW=decimal places, abw=piecewise-linear scale points (BRX raw -> BRx scaled, BRY label).
    var bSType = types.First(t => t.FullName == "b.bS");
    // table is built lazily in static void b() guarded by `aCY == null`
    var init = bSType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        .First(m => m.Name == "b" && m.GetParameters().Length == 0 && m.ReturnType == typeof(void))
        ?? throw new InvalidOperationException("b.bS.b() not found");
    init.Invoke(null, null);
    var listFld = bSType.GetField("aCY", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("b.bS.aCY not found");
    var units = (System.Collections.IEnumerable)(listFld.GetValue(null)
        ?? throw new InvalidOperationException("aCY is null after cctor"));
    const BindingFlags I = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    string S(object? o) => o == null ? "" : System.Text.Json.JsonSerializer.Serialize(o.ToString() ?? "");
    var sb = new StringBuilder("[");
    int n = 0;
    foreach (var u in units)
    {
        var t = u.GetType();
        var pts = t.GetField("abw", I)!.GetValue(u) as System.Collections.IEnumerable;
        var pj = new List<string>();
        foreach (var p in pts!)
        {
            var pt = p.GetType();
            int raw = (int)pt.GetField("BRX", I)!.GetValue(p)!;
            double scaled = (double)pt.GetField("BRx", I)!.GetValue(p)!;
            string label = (string?)pt.GetField("BRY", I)!.GetValue(p) ?? "";
            pj.Add($"{{\"raw\":{raw},\"scaled\":{scaled},\"label\":{S(label)}}}");
        }
        int ut = System.Convert.ToInt32(t.GetField("abq", I)!.GetValue(u)!);
        string utName = t.GetField("abq", I)!.GetValue(u)!.ToString()!;
        int grp = System.Convert.ToInt32(t.GetField("abR", I)!.GetValue(u)!);
        if (n > 0) sb.Append(',');
        sb.Append($"{{\"unitType\":{ut},\"unitTypeName\":{S(utName)},\"group\":{grp},"
            + $"\"indexInGroup\":{t.GetField("abr", I)!.GetValue(u)},"
            + $"\"unit\":{S(t.GetField("abS", I)!.GetValue(u))},\"longUnit\":{S(t.GetField("abs", I)!.GetValue(u))},"
            + $"\"decimals\":{t.GetField("abW", I)!.GetValue(u)},"
            + $"\"rangeHint\":{t.GetField("abu", I)!.GetValue(u)},"
            + $"\"points\":[{string.Join(",", pj)}]}}");
        n++;
    }
    sb.Append(']');
    Console.WriteLine(sb.ToString());
    Console.Error.WriteLine($"units: {n}");
    return 0;
}

Console.WriteLine("usage: nspx strings | allstrings [out.tsv] | catalog <in.hdef> <out.xml> | dump <in.hdef> <out.xml> | layer1 <in.hdef> <out.bin> | raw <in.hdef> <out.bin> | units");
return 1;
