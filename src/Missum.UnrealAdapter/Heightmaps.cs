using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Missum.UnrealAdapter;

/// <summary>
/// Höhenkarten für Unreal-Landschaften: aus einer Beschreibung erzeugen (Rauschen plus Formen wie Berg,
/// Tal, Fluss, See, Plateau), aus einer Datei lesen, auf die Auflösung einer Landschaft bringen und als
/// 16-Bit-PNG (Import) oder RG-kodiertes PNG (Umformen per Renderziel) schreiben. Dazu eine geschummerte
/// Farbvorschau, damit die Form vor dem Anwenden angesehen werden kann. Alles in Metern; Höhen werden
/// erst beim Schreiben in Unreals 16-Bit-Werte umgerechnet: z_cm = (wert - 32768) * zScale / 128.
/// </summary>
internal static class Heightmaps
{
    /// <summary>Kantenlängen, die Unreal ohne Beschnitt in Komponenten aufteilt (63 Quads je Abschnitt).</summary>
    internal static readonly int[] RecommendedSizes = [127, 253, 505, 1009, 2017, 4033, 8129];

    internal sealed class Field(int width, int height)
    {
        public int Width { get; } = width;
        public int Height { get; } = height;
        public float[] Values { get; } = new float[width * height];
        public float this[int x, int y]
        {
            get => Values[y * Width + x];
            set => Values[y * Width + x] = value;
        }
        public (float Min, float Max) Range()
        {
            var min = float.MaxValue; var max = float.MinValue;
            foreach (var value in Values) { if (value < min) min = value; if (value > max) max = value; }
            return (min, max);
        }
    }

    // -----------------------------------------------------------------------------------------------
    // Erzeugen
    // -----------------------------------------------------------------------------------------------

    /// <summary>Kleinste empfohlene Kantenlänge, die bei cellMeters Abstand sizeMeters abdeckt.</summary>
    internal static int ResolutionFor(double sizeMeters, double cellMeters)
    {
        var wanted = (int)Math.Ceiling(sizeMeters / Math.Max(cellMeters, 0.1)) + 1;
        foreach (var size in RecommendedSizes) if (size >= wanted) return size;
        return RecommendedSizes[^1];
    }

    /// <summary>
    /// Erzeugt Höhen in Metern über dem Ort der Landschaft. Koordinaten der Formen sind Meter relativ zur
    /// Mitte der Landschaft, x nach vorn und y nach rechts wie in Unreal: Spalte i liegt bei
    /// x = (i - (Breite-1)/2) * Zellgröße, Zeile j bei y = (j - (Höhe-1)/2) * Zellgröße.
    /// </summary>
    internal static Field Generate(JsonObject spec, int width, int height, double cellMeters, List<string> notes)
    {
        var field = new Field(width, height);
        var seed = Int(spec, "seed", 1);
        var baseHeight = (float)Num(spec, "baseHeight", 0);
        var noise = spec["noise"] as JsonObject ?? DefaultNoise(spec);
        var amplitude = Num(noise, "amplitude", 6);
        var wavelength = Math.Max(Num(noise, "wavelength", 150), cellMeters * 2);
        var octaves = Math.Clamp(Int(noise, "octaves", 5), 1, 10);
        var persistence = Math.Clamp(Num(noise, "persistence", 0.5), 0.1, 0.9);
        var ridged = Bool(noise, "ridged");
        var warp = Math.Clamp(Num(noise, "warp", 0.25), 0, 2);
        var halfW = (width - 1) / 2.0; var halfH = (height - 1) / 2.0;
        Parallel.For(0, height, j =>
        {
            for (var i = 0; i < width; i++)
            {
                var x = (i - halfW) * cellMeters; var y = (j - halfH) * cellMeters;
                var value = 0.0;
                if (amplitude > 0)
                {
                    var u = x / wavelength; var v = y / wavelength;
                    if (warp > 0)
                    {
                        u += warp * Gradient(u * 0.5 + 17.1, v * 0.5 - 3.7, seed + 101);
                        v += warp * Gradient(u * 0.5 - 9.3, v * 0.5 + 21.4, seed + 202);
                    }
                    value = Fbm(u, v, seed, octaves, persistence, ridged) * amplitude;
                }
                field[i, j] = baseHeight + (float)value;
            }
        });
        if (spec["features"] is JsonArray features)
            foreach (var feature in features.OfType<JsonObject>().Take(64))
                ApplyFeature(field, feature, cellMeters, seed, notes);
        if (spec["erosion"] is JsonObject erosion) Erode(field, erosion, cellMeters, notes);
        else if (spec["erosion"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on) Erode(field, new JsonObject(), cellMeters, notes);
        if (Num(spec, "smooth", 0) is var smooth and > 0) Smooth(field, (int)Math.Clamp(smooth, 1, 8));
        if (spec["edge"] is JsonObject edge) Edge(field, edge, cellMeters);
        if (spec["terraces"] is JsonObject terraces) Terrace(field, terraces);
        return field;
    }

    private static JsonObject DefaultNoise(JsonObject spec) => (String(spec, "style")) switch
    {
        "flat" => new JsonObject { ["amplitude"] = 0.5, ["wavelength"] = 60, ["octaves"] = 3 },
        "mountains" or "alpine" => new JsonObject { ["amplitude"] = 60, ["wavelength"] = 400, ["octaves"] = 7, ["ridged"] = true, ["warp"] = 0.4 },
        "dunes" => new JsonObject { ["amplitude"] = 8, ["wavelength"] = 90, ["octaves"] = 3, ["warp"] = 0.8 },
        "canyon" or "mesa" => new JsonObject { ["amplitude"] = 4, ["wavelength"] = 120, ["octaves"] = 5 },
        _ => new JsonObject { ["amplitude"] = 6, ["wavelength"] = 160, ["octaves"] = 5 },
    };

    private static void ApplyFeature(Field field, JsonObject feature, double cell, int seed, List<string> notes)
    {
        var type = String(feature, "type").ToLowerInvariant();
        var halfW = (field.Width - 1) / 2.0; var halfH = (field.Height - 1) / 2.0;
        // Lage als x/y oder als Punkt at/center [x, y]: beides ist naheliegend, und eine ignorierte Lage
        // setzte früher jedes Merkmal still in die Mitte.
        var (cx, cy) = (Point(feature["at"]) ?? Point(feature["center"])) is { } at ? at : (Num(feature, "x", 0), Num(feature, "y", 0));
        var radius = Math.Max(Num(feature, "radius", 60), cell);
        var limitX = halfW * cell; var limitY = halfH * cell;
        if (feature["radius"] is not null && (Math.Abs(cx) + radius > limitX || Math.Abs(cy) + radius > limitY))
            notes.Add($"{type} bei ({cx:0}, {cy:0}) mit Radius {radius:0} m reicht über den Rand (±{limitX:0} m × ±{limitY:0} m) und wird abgeschnitten.");
        switch (type)
        {
            case "hill" or "mountain" or "peak" or "volcano":
            {
                var height = Num(feature, "height", type == "hill" ? 12 : 60);
                var sharp = Math.Clamp(Num(feature, "sharpness", type == "hill" ? 0.3 : 0.65), 0, 1);
                var roughness = Num(feature, "roughness", type == "hill" ? 0.1 : 0.25);
                var crater = type == "volcano" ? Math.Clamp(Num(feature, "craterRadius", radius * 0.18), 0, radius * 0.6) : 0;
                ForArea(field, cx, cy, radius * 1.05, cell, (i, j, x, y, d) =>
                {
                    var t = d / radius;
                    if (t >= 1) return;
                    // Glocke (sanft) bis Kegel (scharf); Rauschen bricht die runde Silhouette auf.
                    var bell = 0.5 + 0.5 * Math.Cos(Math.PI * t);
                    var cone = 1 - t;
                    var shape = bell * (1 - sharp) + Math.Pow(cone, 1.4) * sharp;
                    if (roughness > 0) shape *= 1 + roughness * Fbm(x / (radius * 0.35), y / (radius * 0.35), seed + 7, 4, 0.5, true) * (1 - t);
                    var add = height * shape;
                    if (crater > 0 && d < crater) add -= height * 0.35 * (1 - d / crater);
                    field[i, j] += (float)add;
                });
                break;
            }
            case "lake" or "crater" or "basin" or "pit":
            {
                var depth = Num(feature, "depth", 6);
                var level = feature["level"] is not null ? (float?)Num(feature, "level", 0) : null;
                ForArea(field, cx, cy, radius, cell, (i, j, _, _, d) =>
                {
                    var t = d / radius;
                    var shape = 0.5 + 0.5 * Math.Cos(Math.PI * t);
                    if (level is { } floor)
                        field[i, j] = (float)(field[i, j] + (Math.Min(field[i, j], floor - depth) - field[i, j]) * Smoothstep(shape));
                    else field[i, j] -= (float)(depth * Smoothstep(shape));
                    if (type == "crater" && t is > 0.8 and < 1.15) field[i, j] += (float)(depth * 0.25 * (1 - Math.Abs(t - 0.95) / 0.2));
                });
                break;
            }
            case "plateau" or "flatten" or "mesa" or "clearing":
            {
                var falloff = Math.Max(Num(feature, "falloff", radius * 0.35), cell);
                var target = feature["height"] is not null ? Num(feature, "height", 0) : SampleMean(field, cx, cy, radius, cell);
                ForArea(field, cx, cy, radius + falloff, cell, (i, j, _, _, d) =>
                {
                    var w = d <= radius ? 1 : Smoothstep(1 - (d - radius) / falloff);
                    field[i, j] = (float)(field[i, j] + (target - field[i, j]) * w);
                });
                if (feature["height"] is null) notes.Add($"{type} bei ({cx:0}, {cy:0}) auf mittlere Höhe {target:0.0} m eingeebnet.");
                break;
            }
            case "river" or "valley" or "canyon" or "road" or "path" or "ridge" or "wall":
            {
                if (Points(feature) is not { Count: >= 2 } points) { notes.Add($"{type} ohne points übersprungen."); break; }
                var width = Math.Max(Num(feature, "width", type is "road" or "path" ? 8 : type == "river" ? 14 : 40), cell);
                var depth = Num(feature, "depth", type switch { "road" or "path" => 0.3, "river" => 3, "canyon" => 30, "ridge" or "wall" => -20, _ => 12 });
                if (feature["height"] is not null && type is "ridge" or "wall") depth = -Num(feature, "height", 20);
                var bank = Math.Max(Num(feature, "bank", type is "road" or "path" ? width * 0.6 : type == "canyon" ? width * 0.25 : width), cell);
                var meander = Num(feature, "meander", type == "river" ? 0.35 : 0);
                var flatten = type is "road" or "path";
                var copy = flatten ? (float[])field.Values.Clone() : null;
                var minX = points.Min(p => p.X) - width - bank; var maxX = points.Max(p => p.X) + width + bank;
                var minY = points.Min(p => p.Y) - width - bank; var maxY = points.Max(p => p.Y) + width + bank;
                var i0 = Math.Max(0, (int)Math.Floor(minX / cell + halfW)); var i1 = Math.Min(field.Width - 1, (int)Math.Ceiling(maxX / cell + halfW));
                var j0 = Math.Max(0, (int)Math.Floor(minY / cell + halfH)); var j1 = Math.Min(field.Height - 1, (int)Math.Ceiling(maxY / cell + halfH));
                Parallel.For(j0, j1 + 1, j =>
                {
                    for (var i = i0; i <= i1; i++)
                    {
                        var x = (i - halfW) * cell; var y = (j - halfH) * cell;
                        var wobble = meander > 0 ? meander * width * Gradient(x / (width * 4), y / (width * 4), seed + 33) : 0;
                        var (d, along) = DistanceToPolyline(points, x + wobble, y - wobble);
                        if (d > width / 2 + bank) continue;
                        var w = d <= width / 2 ? 1 : Smoothstep(1 - (d - width / 2) / bank);
                        if (flatten)
                        {
                            // Wege folgen dem Gelände entlang, sind aber quer eben: Höhe der Mittellinie.
                            var (px, py) = (along.X, along.Y);
                            var ci = Math.Clamp((int)Math.Round(px / cell + halfW), 0, field.Width - 1);
                            var cj = Math.Clamp((int)Math.Round(py / cell + halfH), 0, field.Height - 1);
                            var center = copy![cj * field.Width + ci] - depth;
                            field[i, j] = (float)(field[i, j] + (center - field[i, j]) * w);
                        }
                        else
                        {
                            // Ein Grat steigt bis zur Mittellinie an; Mauer, Fluss und Tal haben eine ebene Sohle bzw. Krone.
                            var profile = type == "canyon" ? (d <= width / 2 ? 1 : w)
                                : type == "ridge" ? Smoothstep(1 - d / (width / 2 + bank)) : Smoothstep(w);
                            field[i, j] -= (float)(depth * profile);
                        }
                    }
                });
                break;
            }
            case "ramp" or "slope" or "tilt":
            {
                // Lineare Neigung über die ganze Karte: from/to als Punkte, rise in Metern.
                var from = Point(feature["from"]) ?? (-(field.Width - 1) * cell / 2, 0);
                var to = Point(feature["to"]) ?? ((field.Width - 1) * cell / 2, 0);
                var rise = Num(feature, "rise", 20);
                var dx = to.X - from.X; var dy = to.Y - from.Y; var len2 = Math.Max(dx * dx + dy * dy, 1);
                Parallel.For(0, field.Height, j =>
                {
                    for (var i = 0; i < field.Width; i++)
                    {
                        var x = (i - halfW) * cell; var y = (j - halfH) * cell;
                        var t = Math.Clamp(((x - from.X) * dx + (y - from.Y) * dy) / len2, 0, 1);
                        field[i, j] += (float)(rise * t);
                    }
                });
                break;
            }
            case "noise" or "detail":
            {
                var amp = Num(feature, "amplitude", 2); var wl = Math.Max(Num(feature, "wavelength", 30), cell * 2);
                ForArea(field, cx, cy, feature["radius"] is null ? 1e9 : radius, cell, (i, j, x, y, d) =>
                {
                    var w = feature["radius"] is null ? 1 : Smoothstep(1 - d / radius);
                    field[i, j] += (float)(amp * w * Fbm(x / wl, y / wl, seed + 55, 4, 0.5, Bool(feature, "ridged")));
                });
                break;
            }
            default:
                notes.Add($"Unbekannte Form '{type}' übersprungen. Bekannt: hill, mountain, peak, volcano, lake, crater, basin, plateau, flatten, clearing, river, valley, canyon, road, path, ridge, wall, ramp, noise.");
                break;
        }
    }

    private delegate void AreaAction(int i, int j, double x, double y, double distance);

    private static void ForArea(Field field, double cx, double cy, double radius, double cell, AreaAction action)
    {
        var halfW = (field.Width - 1) / 2.0; var halfH = (field.Height - 1) / 2.0;
        var i0 = Math.Max(0, (int)Math.Floor((cx - radius) / cell + halfW)); var i1 = Math.Min(field.Width - 1, (int)Math.Ceiling((cx + radius) / cell + halfW));
        var j0 = Math.Max(0, (int)Math.Floor((cy - radius) / cell + halfH)); var j1 = Math.Min(field.Height - 1, (int)Math.Ceiling((cy + radius) / cell + halfH));
        if (i0 > i1 || j0 > j1) return;
        Parallel.For(j0, j1 + 1, j =>
        {
            for (var i = i0; i <= i1; i++)
            {
                var x = (i - halfW) * cell; var y = (j - halfH) * cell;
                var d = Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy));
                if (d <= radius) action(i, j, x, y, d);
            }
        });
    }

    private static double SampleMean(Field field, double cx, double cy, double radius, double cell)
    {
        double sum = 0; var count = 0;
        var halfW = (field.Width - 1) / 2.0; var halfH = (field.Height - 1) / 2.0;
        var step = Math.Max(1, (int)(radius / cell / 16));
        for (var j = Math.Max(0, (int)((cy - radius) / cell + halfH)); j <= Math.Min(field.Height - 1, (int)((cy + radius) / cell + halfH)); j += step)
            for (var i = Math.Max(0, (int)((cx - radius) / cell + halfW)); i <= Math.Min(field.Width - 1, (int)((cx + radius) / cell + halfW)); i += step)
            { sum += field[i, j]; count++; }
        return count == 0 ? 0 : sum / count;
    }

    /// <summary>Thermische Erosion: Material rutscht ab, wo der Hang steiler als der Schüttwinkel ist.</summary>
    private static void Erode(Field field, JsonObject erosion, double cell, List<string> notes)
    {
        var iterations = Math.Clamp(Int(erosion, "iterations", 40), 1, 200);
        var pixels = (long)field.Width * field.Height;
        if (pixels > 2100L * 2100L) { iterations = Math.Min(iterations, 20); notes.Add("Erosion bei dieser Auflösung auf 20 Durchgänge begrenzt."); }
        var talus = Math.Tan(Math.Clamp(Num(erosion, "talus", 33), 5, 80) * Math.PI / 180) * cell;
        var rate = (float)Math.Clamp(Num(erosion, "strength", 0.4), 0.05, 0.5);
        var delta = new float[field.Values.Length];
        for (var pass = 0; pass < iterations; pass++)
        {
            Array.Clear(delta);
            Parallel.For(1, field.Height - 1, j =>
            {
                for (var i = 1; i < field.Width - 1; i++)
                {
                    var h = field[i, j];
                    float steepest = 0; var target = -1;
                    for (var n = 0; n < 4; n++)
                    {
                        var (ni, nj) = n switch { 0 => (i - 1, j), 1 => (i + 1, j), 2 => (i, j - 1), _ => (i, j + 1) };
                        var drop = h - field[ni, nj];
                        if (drop > steepest) { steepest = drop; target = nj * field.Width + ni; }
                    }
                    if (target >= 0 && steepest > talus)
                    {
                        var moved = (float)((steepest - talus) * rate * 0.5);
                        AddAtomic(ref delta[j * field.Width + i], -moved);
                        AddAtomic(ref delta[target], moved);
                    }
                }
            });
            for (var k = 0; k < delta.Length; k++) field.Values[k] += delta[k];
        }
    }

    private static void AddAtomic(ref float location, float value)
    {
        float initial, computed;
        do { initial = location; computed = initial + value; }
        while (Interlocked.CompareExchange(ref location, computed, initial) != initial);
    }

    private static void Smooth(Field field, int passes)
    {
        var copy = new float[field.Values.Length];
        for (var pass = 0; pass < passes; pass++)
        {
            Array.Copy(field.Values, copy, copy.Length);
            Parallel.For(0, field.Height, j =>
            {
                for (var i = 0; i < field.Width; i++)
                {
                    float sum = 0; var count = 0;
                    for (var dj = -1; dj <= 1; dj++)
                        for (var di = -1; di <= 1; di++)
                        {
                            var x = i + di; var y = j + dj;
                            if (x < 0 || y < 0 || x >= field.Width || y >= field.Height) continue;
                            sum += copy[y * field.Width + x]; count++;
                        }
                    field[i, j] = sum / count;
                }
            });
        }
    }

    private static void Edge(Field field, JsonObject edge, double cell)
    {
        var width = Math.Max(Num(edge, "width", 40), cell);
        var target = (float)Num(edge, "height", 0);
        Parallel.For(0, field.Height, j =>
        {
            for (var i = 0; i < field.Width; i++)
            {
                var d = Math.Min(Math.Min(i, field.Width - 1 - i), Math.Min(j, field.Height - 1 - j)) * cell;
                if (d >= width) continue;
                var w = Smoothstep(d / width);
                field[i, j] = (float)(target + (field[i, j] - target) * w);
            }
        });
    }

    private static void Terrace(Field field, JsonObject terraces)
    {
        var step = Math.Max(Num(terraces, "step", 5), 0.1);
        var sharp = Math.Clamp(Num(terraces, "sharpness", 0.7), 0, 1);
        Parallel.For(0, field.Values.Length, k =>
        {
            var h = field.Values[k] / step;
            var floor = Math.Floor(h); var frac = h - floor;
            var shaped = floor + Math.Pow(frac, 1 + sharp * 6);
            field.Values[k] = (float)(shaped * step);
        });
    }

    // -----------------------------------------------------------------------------------------------
    // Rauschen
    // -----------------------------------------------------------------------------------------------

    private static double Fbm(double x, double y, int seed, int octaves, double persistence, bool ridged)
    {
        double sum = 0, amplitude = 1, total = 0, frequency = 1;
        for (var o = 0; o < octaves; o++)
        {
            var n = Gradient(x * frequency, y * frequency, seed + o * 1013);
            if (ridged) n = 1 - Math.Abs(n) * 2;
            sum += n * amplitude; total += amplitude;
            amplitude *= persistence; frequency *= 2.03;
        }
        return sum / total;
    }

    /// <summary>Gradientenrauschen (Perlin) in etwa [-0.5, 0.5], deterministisch über seed.</summary>
    private static double Gradient(double x, double y, int seed)
    {
        var x0 = (int)Math.Floor(x); var y0 = (int)Math.Floor(y);
        var fx = x - x0; var fy = y - y0;
        var u = fx * fx * fx * (fx * (fx * 6 - 15) + 10); var v = fy * fy * fy * (fy * (fy * 6 - 15) + 10);
        var a = Dot(x0, y0, fx, fy, seed); var b = Dot(x0 + 1, y0, fx - 1, fy, seed);
        var c = Dot(x0, y0 + 1, fx, fy - 1, seed); var d = Dot(x0 + 1, y0 + 1, fx - 1, fy - 1, seed);
        return (a + (b - a) * u + (c - a) * v + (a - b - c + d) * u * v) * 0.7;
    }

    private static double Dot(int ix, int iy, double dx, double dy, int seed)
    {
        unchecked
        {
            var h = (uint)(ix * 374761393 + iy * 668265263 + seed * 362437);
            h = (h ^ (h >> 13)) * 1274126177u; h ^= h >> 16;
            var angle = (h & 0xFFFF) / 65536.0 * Math.PI * 2;
            return Math.Cos(angle) * dx + Math.Sin(angle) * dy;
        }
    }

    private static double Smoothstep(double t) { t = Math.Clamp(t, 0, 1); return t * t * (3 - 2 * t); }

    private static (double Distance, (double X, double Y) Closest) DistanceToPolyline(List<(double X, double Y)> points, double x, double y)
    {
        var best = double.MaxValue; var closest = points[0];
        for (var k = 0; k < points.Count - 1; k++)
        {
            var (ax, ay) = points[k]; var (bx, by) = points[k + 1];
            var dx = bx - ax; var dy = by - ay; var len2 = dx * dx + dy * dy;
            var t = len2 < 1e-9 ? 0 : Math.Clamp(((x - ax) * dx + (y - ay) * dy) / len2, 0, 1);
            var px = ax + t * dx; var py = ay + t * dy;
            var d = Math.Sqrt((x - px) * (x - px) + (y - py) * (y - py));
            if (d < best) { best = d; closest = (px, py); }
        }
        return (best, closest);
    }

    private static List<(double X, double Y)>? Points(JsonObject feature)
    {
        if (feature["points"] is not JsonArray array) return null;
        var points = new List<(double X, double Y)>();
        foreach (var item in array.Take(256)) if (Point(item) is { } point) points.Add(point);
        return points;
    }

    private static (double X, double Y)? Point(JsonNode? node) => node switch
    {
        JsonArray { Count: >= 2 } pair when Value(pair[0]) is { } x && Value(pair[1]) is { } y => (x, y),
        JsonObject obj when obj["x"] is not null && obj["y"] is not null => (Num(obj, "x", 0), Num(obj, "y", 0)),
        _ => null,
    };

    // -----------------------------------------------------------------------------------------------
    // Umrechnen, Auflösung, Dateien
    // -----------------------------------------------------------------------------------------------

    /// <summary>Kleinster zScale, mit dem alle Höhen (Meter, relativ zum Ort der Landschaft) in 16 Bit passen.</summary>
    internal static double ZScaleFor(Field field)
    {
        var (min, max) = field.Range();
        var extreme = Math.Max(Math.Abs(min), Math.Abs(max)) * 100.0;
        // 32000 statt 32767 lässt Luft für spätere Anhebungen.
        return Math.Max(1.0, Math.Ceiling(extreme * 128.0 / 32000.0 * 100.0) / 100.0);
    }

    internal static ushort[] ToUnreal(Field field, double zScale, double offsetMeters, out int clipped)
    {
        var values = new ushort[field.Values.Length];
        var count = 0;
        for (var k = 0; k < values.Length; k++)
        {
            var raw = 32768.0 + (field.Values[k] - offsetMeters) * 100.0 * 128.0 / zScale;
            if (raw < 0 || raw > 65535) count++;
            values[k] = (ushort)Math.Clamp(Math.Round(raw), 0, 65535);
        }
        clipped = count;
        return values;
    }

    internal static Field FromUnreal(ushort[] values, int width, int height, double zScale, double offsetMeters)
    {
        var field = new Field(width, height);
        for (var k = 0; k < values.Length; k++) field.Values[k] = (float)(offsetMeters + (values[k] - 32768.0) * zScale / 128.0 / 100.0);
        return field;
    }

    internal static ushort[] Resample(ushort[] source, int sw, int sh, int width, int height)
    {
        if (sw == width && sh == height) return source;
        var result = new ushort[width * height];
        Parallel.For(0, height, j =>
        {
            var fy = height == 1 ? 0 : j * (sh - 1.0) / (height - 1); var y0 = (int)Math.Floor(fy); var y1 = Math.Min(y0 + 1, sh - 1); var ty = fy - y0;
            for (var i = 0; i < width; i++)
            {
                var fx = width == 1 ? 0 : i * (sw - 1.0) / (width - 1); var x0 = (int)Math.Floor(fx); var x1 = Math.Min(x0 + 1, sw - 1); var tx = fx - x0;
                var a = source[y0 * sw + x0] + (source[y0 * sw + x1] - source[y0 * sw + x0]) * tx;
                var b = source[y1 * sw + x0] + (source[y1 * sw + x1] - source[y1 * sw + x0]) * tx;
                result[j * width + i] = (ushort)Math.Clamp(Math.Round(a + (b - a) * ty), 0, 65535);
            }
        });
        return result;
    }

    /// <summary>Liest eine Höhenkarte: PNG (Graustufen 8/16 Bit oder der erste Farbkanal) oder RAW/R16 (quadratisch, 16 Bit LE).</summary>
    internal static (ushort[] Values, int Width, int Height) Read(string path)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var bytes = File.ReadAllBytes(path);
        if (extension is ".r16" or ".raw")
        {
            var count = bytes.Length / 2;
            var side = (int)Math.Round(Math.Sqrt(count));
            if (side * side != count) throw new InvalidDataException("RAW-Höhenkarten müssen quadratisch sein (Kantenlänge² × 2 Byte).");
            var values = new ushort[count];
            for (var k = 0; k < count; k++) values[k] = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(k * 2));
            return (values, side, side);
        }
        return Png.ReadHeights(bytes);
    }

    internal static void WriteGray16(string path, ushort[] values, int width, int height)
    {
        var rows = new byte[height * (1 + width * 2)];
        for (var j = 0; j < height; j++)
        {
            var offset = j * (1 + width * 2);
            for (var i = 0; i < width; i++) BinaryPrimitives.WriteUInt16BigEndian(rows.AsSpan(offset + 1 + i * 2), values[j * width + i]);
        }
        Png.Write(path, width, height, 16, 0, rows);
    }

    /// <summary>RGBA8 mit R = oberes, G = unteres Byte; so liest die Laufzeit es über ein Renderziel in die Landschaft.</summary>
    internal static void WriteRg(string path, ushort[] values, int width, int height)
    {
        var rows = new byte[height * (1 + width * 4)];
        for (var j = 0; j < height; j++)
        {
            var offset = j * (1 + width * 4);
            for (var i = 0; i < width; i++)
            {
                var v = values[j * width + i]; var p = offset + 1 + i * 4;
                rows[p] = (byte)(v >> 8); rows[p + 1] = (byte)(v & 0xFF); rows[p + 2] = 0; rows[p + 3] = 255;
            }
        }
        Png.Write(path, width, height, 8, 6, rows);
    }

    /// <summary>
    /// Geschummerte Höhenstufenkarte (höchstens 768 Pixel): Wasser unter waterLevel blau, dann Grün, Braun, Grau, Weiß;
    /// Licht von links oben; Höhenlinien alle contourMeters. Ausgerichtet wie eine Karte: oben ist vorn (+X), rechts ist +Y.
    /// </summary>
    internal static void WritePreview(string path, Field field, double cell, double? waterLevel, double contourMeters)
    {
        var scale = Math.Max(1, (int)Math.Ceiling(Math.Max(field.Width, field.Height) / 768.0));
        // Bildspalte folgt y (Feldzeile), Bildzeile folgt -x (Feldspalte rückwärts).
        var width = (field.Height + scale - 1) / scale; var height = (field.Width + scale - 1) / scale;
        var (min, max) = field.Range();
        var span = Math.Max(max - min, 0.01f);
        var rows = new byte[height * (1 + width * 3)];
        Parallel.For(0, height, py =>
        {
            var offset = py * (1 + width * 3);
            for (var px = 0; px < width; px++)
            {
                var i = Math.Max(field.Width - 1 - py * scale, 0); var j = Math.Min(px * scale, field.Height - 1);
                var h = field[i, j];
                var dx = (field[Math.Min(i + 1, field.Width - 1), j] - field[Math.Max(i - 1, 0), j]) / (2 * cell);
                var dy = (field[i, Math.Min(j + 1, field.Height - 1)] - field[i, Math.Max(j - 1, 0)]) / (2 * cell);
                // Bildkoordinaten: rechts = +y, unten = -x. Licht von links oben im Bild.
                var nx = -dy; var ny = -dx; var nz = 1.0; var length = Math.Sqrt(nx * nx + ny * ny + nz * nz);
                var light = Math.Clamp((nx * -0.5 + ny * 0.5 + nz * 0.7) / length / 0.9, 0.25, 1.15);
                var t = (h - min) / span;
                var slope = Math.Atan(Math.Sqrt(dx * dx + dy * dy)) * 180 / Math.PI;
                var (r, g, b) = waterLevel is { } water && h < water ? (40.0, 90.0, 160.0)
                    : slope > 38 ? (120.0, 110.0, 100.0)
                    : t < 0.35 ? Lerp((70, 120, 50), (120, 150, 70), t / 0.35)
                    : t < 0.7 ? Lerp((120, 150, 70), (140, 110, 80), (t - 0.35) / 0.35)
                    : t < 0.88 ? Lerp((140, 110, 80), (150, 150, 150), (t - 0.7) / 0.18)
                    : Lerp((150, 150, 150), (245, 245, 250), (t - 0.88) / 0.12);
                if (contourMeters > 0)
                {
                    var band = Math.Floor((h - min) / contourMeters);
                    var right = Math.Floor((field[i, Math.Min(j + scale, field.Height - 1)] - min) / contourMeters);
                    var down = Math.Floor((field[Math.Max(i - scale, 0), j] - min) / contourMeters);
                    if (band != right || band != down) light *= 0.72;
                }
                var p = offset + 1 + px * 3;
                rows[p] = (byte)Math.Clamp(r * light, 0, 255); rows[p + 1] = (byte)Math.Clamp(g * light, 0, 255); rows[p + 2] = (byte)Math.Clamp(b * light, 0, 255);
            }
        });
        Png.Write(path, width, height, 8, 2, rows);
    }

    private static (double, double, double) Lerp((double R, double G, double B) a, (double R, double G, double B) b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return (a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
    }

    internal static JsonObject Stats(Field field, double cell)
    {
        var (min, max) = field.Range();
        double sum = 0; foreach (var value in field.Values) sum += value;
        var steep = 0;
        for (var j = 1; j < field.Height - 1; j += 2)
            for (var i = 1; i < field.Width - 1; i += 2)
            {
                var dx = (field[i + 1, j] - field[i - 1, j]) / (2 * cell); var dy = (field[i, j + 1] - field[i, j - 1]) / (2 * cell);
                if (Math.Sqrt(dx * dx + dy * dy) > 0.7) steep++;
            }
        var samples = Math.Max(1, ((field.Width - 2) / 2) * ((field.Height - 2) / 2));
        return new JsonObject
        {
            ["minMeters"] = Math.Round(min, 2), ["maxMeters"] = Math.Round(max, 2),
            ["meanMeters"] = Math.Round(sum / field.Values.Length, 2),
            ["steepShare"] = Math.Round((double)steep / samples, 3),
        };
    }

    // -----------------------------------------------------------------------------------------------
    // Hilfen
    // -----------------------------------------------------------------------------------------------

    private static double? Value(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number) ? number
        : node is JsonValue text && text.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ? parsed
        : null;
    internal static double Num(JsonObject? obj, string key, double fallback) => Value(obj?[key]) ?? fallback;
    private static int Int(JsonObject? obj, string key, int fallback) => Value(obj?[key]) is { } v ? (int)Math.Round(v) : fallback;
    private static bool Bool(JsonObject? obj, string key) => obj?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
    private static string String(JsonObject? obj, string key) => obj?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

    /// <summary>Kleiner PNG-Kodierer und -Leser ohne Abhängigkeiten (nicht verschachtelt, Filter 0–4).</summary>
    internal static class Png
    {
        private static readonly byte[] Signature = [137, 80, 78, 71, 13, 10, 26, 10];
        private static readonly uint[] CrcTable = BuildCrc();

        internal static void Write(string path, int width, int height, int bitDepth, int colorType, byte[] filteredRows)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var stream = File.Create(path);
            stream.Write(Signature);
            var header = new byte[13];
            BinaryPrimitives.WriteInt32BigEndian(header, width);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
            header[8] = (byte)bitDepth; header[9] = (byte)colorType;
            Chunk(stream, "IHDR", header);
            using (var compressed = new MemoryStream())
            {
                using (var zlib = new ZLibStream(compressed, CompressionLevel.Fastest, leaveOpen: true)) zlib.Write(filteredRows);
                Chunk(stream, "IDAT", compressed.ToArray());
            }
            Chunk(stream, "IEND", []);
        }

        internal static (ushort[] Values, int Width, int Height) ReadHeights(byte[] bytes)
        {
            if (bytes.Length < 33 || !bytes.AsSpan(0, 8).SequenceEqual(Signature)) throw new InvalidDataException("Keine PNG-Datei.");
            var position = 8; int width = 0, height = 0, depth = 0, color = 0;
            using var data = new MemoryStream();
            while (position + 8 <= bytes.Length)
            {
                var length = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(position));
                var type = System.Text.Encoding.ASCII.GetString(bytes, position + 4, 4);
                var body = bytes.AsSpan(position + 8, length);
                if (type == "IHDR")
                {
                    width = BinaryPrimitives.ReadInt32BigEndian(body); height = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
                    depth = body[8]; color = body[9];
                    if (body[12] != 0) throw new InvalidDataException("Verschachtelte (interlaced) PNG werden nicht unterstützt.");
                }
                else if (type == "IDAT") data.Write(body);
                else if (type == "IEND") break;
                position += 12 + length;
            }
            var channels = color switch { 0 => 1, 2 => 3, 4 => 2, 6 => 4, _ => throw new InvalidDataException("Palettenbilder taugen nicht als Höhenkarte.") };
            if (depth is not (8 or 16)) throw new InvalidDataException("Nur 8- oder 16-Bit-PNG.");
            if ((long)width * height is <= 0 or > 8200L * 8200L) throw new InvalidDataException("Ungültige Bildgröße.");
            var bpp = channels * depth / 8; var stride = width * bpp;
            var raw = new byte[height * (stride + 1)];
            data.Position = 0;
            using (var zlib = new ZLibStream(data, CompressionMode.Decompress)) zlib.ReadExactly(raw);
            var current = new byte[stride]; var previous = new byte[stride];
            var values = new ushort[width * height];
            for (var j = 0; j < height; j++)
            {
                var filter = raw[j * (stride + 1)];
                Array.Copy(raw, j * (stride + 1) + 1, current, 0, stride);
                for (var k = 0; k < stride; k++)
                {
                    int left = k >= bpp ? current[k - bpp] : 0, up = previous[k], corner = k >= bpp ? previous[k - bpp] : 0;
                    current[k] = (byte)(current[k] + filter switch
                    {
                        0 => 0, 1 => left, 2 => up, 3 => (left + up) / 2,
                        4 => Paeth(left, up, corner),
                        _ => throw new InvalidDataException("Unbekannter PNG-Filter."),
                    });
                }
                for (var i = 0; i < width; i++)
                    values[j * width + i] = depth == 16
                        ? (ushort)(current[i * bpp] << 8 | current[i * bpp + 1])
                        : (ushort)(current[i * bpp] * 257);
                (previous, current) = (current, previous);
            }
            return (values, width, height);
        }

        private static int Paeth(int a, int b, int c)
        {
            var p = a + b - c; var pa = Math.Abs(p - a); var pb = Math.Abs(p - b); var pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }

        private static void Chunk(Stream stream, string type, byte[] body)
        {
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, body.Length); stream.Write(number);
            var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
            stream.Write(typeBytes); stream.Write(body);
            var crc = 0xFFFFFFFFu;
            foreach (var b in typeBytes) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            foreach (var b in body) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
            BinaryPrimitives.WriteUInt32BigEndian(number, crc ^ 0xFFFFFFFFu); stream.Write(number);
        }

        private static uint[] BuildCrc()
        {
            var table = new uint[256];
            for (uint n = 0; n < 256; n++)
            {
                var c = n;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                table[n] = c;
            }
            return table;
        }
    }
}
