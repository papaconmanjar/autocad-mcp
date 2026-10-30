using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.Geometry;

namespace ClaudeBridge;

/// <summary>A user-facing error (bad parameter, missing object...). Reported to Claude without a stack trace.</summary>
internal sealed class BridgeException(string message) : Exception(message);

/// <summary>Reading request parameters and writing geometry as JSON.</summary>
internal static class J
{
    // ------------------------------------------------------------ parameters

    public static bool Has(this JsonObject p, string key) => p[key] is not null;

    public static string Str(this JsonObject p, string key) =>
        p.OptStr(key) ?? throw Missing(key);

    public static string? OptStr(this JsonObject p, string key) => p[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue(out string? s) => s,
        var n => n.ToJsonString(),
    };

    public static double Num(this JsonObject p, string key) => p.OptNum(key) ?? throw Missing(key);

    public static double? OptNum(this JsonObject p, string key) => p[key] is { } n ? ToDouble(n, key) : null;

    public static int? OptInt(this JsonObject p, string key) => p.OptNum(key) is { } d ? (int)Math.Round(d) : null;

    public static bool Bool(this JsonObject p, string key, bool fallback = false) =>
        p[key] is JsonValue v && v.TryGetValue(out bool b) ? b : fallback;

    public static JsonArray? OptArr(this JsonObject p, string key) => p[key] switch
    {
        null => null,
        JsonArray a => a,
        _ => throw new BridgeException($"'{key}' must be a list."),
    };

    public static JsonObject? OptObj(this JsonObject p, string key) => p[key] switch
    {
        null => null,
        JsonObject o => o,
        _ => throw new BridgeException($"'{key}' must be an object."),
    };

    /// <summary>A string or a list of strings.</summary>
    public static List<string> Strings(this JsonObject p, string key)
    {
        var list = new List<string>();
        switch (p[key])
        {
            case null: break;
            case JsonArray a:
                foreach (var n in a)
                    if (n is not null) list.Add(n is JsonValue v && v.TryGetValue(out string? s) ? s : n.ToJsonString());
                break;
            default:
                list.Add(p.OptStr(key)!);
                break;
        }
        return list;
    }

    public static double ToDouble(JsonNode n, string what)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue(out double d)) return d;
            if (v.TryGetValue(out int i)) return i;
            if (v.TryGetValue(out long l)) return l;
            if (v.TryGetValue(out string? s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
        }
        throw new BridgeException($"'{what}' must be a number.");
    }

    public static Point3d Pt(JsonNode? n, string what)
    {
        if (n is not JsonArray a || a.Count is < 2 or > 3)
            throw new BridgeException($"'{what}' must be a point [x, y] or [x, y, z].");
        return new Point3d(ToDouble(a[0]!, what), ToDouble(a[1]!, what), a.Count == 3 ? ToDouble(a[2]!, what) : 0.0);
    }

    public static Point3d Pt(this JsonObject p, string key) => Pt(p[key] ?? throw Missing(key), key);

    public static Point3d? OptPt(this JsonObject p, string key) => p[key] is { } n ? Pt(n, key) : null;

    public static Vector3d Vec(this JsonObject p, string key) => p.Pt(key).GetAsVector();

    public static List<Point3d> Points(this JsonObject p, string key)
    {
        var a = p.OptArr(key) ?? throw Missing(key);
        var list = new List<Point3d>();
        for (int i = 0; i < a.Count; i++) list.Add(Pt(a[i], $"{key}[{i}]"));
        return list;
    }

    static BridgeException Missing(string key) => new($"Missing required parameter '{key}'.");

    // ---------------------------------------------------------------- output

    /// <summary>Rounded number, or null for NaN/infinity (which JSON cannot carry).</summary>
    public static JsonNode? N(double v) => double.IsFinite(v) ? JsonValue.Create(Math.Round(v, 8) + 0.0) : null;

    public static JsonArray Arr(Point3d p) => new(N(p.X), N(p.Y), N(p.Z));
    public static JsonArray Arr(Point2d p) => new(N(p.X), N(p.Y));
    public static JsonArray Arr(Vector3d v) => new(N(v.X), N(v.Y), N(v.Z));

    public static double ToRad(double deg) => deg * Math.PI / 180.0;
    public static JsonNode? Deg(double rad) => N(rad * 180.0 / Math.PI);
}
