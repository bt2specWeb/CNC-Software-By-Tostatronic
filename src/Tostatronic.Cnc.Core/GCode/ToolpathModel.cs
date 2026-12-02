using Tostatronic.Cnc.Core.Motion;

namespace Tostatronic.Cnc.Core.GCode;

/// <summary>
/// Tramo recto del recorrido en mm. Rapid = G00. SourceIndex = línea fuente (base 0) que lo
/// genera; en los ciclos de taladrado todos los tramos comparten la línea del ciclo.
/// </summary>
public readonly record struct ToolpathSegment(
    double X0, double Y0, double X1, double Y1, double Z0, double Z1, bool Rapid, int SourceIndex)
{
    /// <summary>Movimiento solo en Z (bajada/subida, taladro).</summary>
    public bool IsPureZ => X0 == X1 && Y0 == Y1;
}

/// <summary>
/// Recorrido del programa en tramos rectos para la vista en vivo. Se recorre igual que lo
/// ejecuta JobRunner: GCodeStream (ciclos expandidos), arcos teselados con ArcTessellator y
/// fin en M47/M02/M30. Arranca en 0,0,0; las coordenadas ausentes conservan el valor anterior.
/// </summary>
public sealed class ToolpathModel
{
    private readonly ToolpathSegment[] _segments;

    public IReadOnlyList<ToolpathSegment> Segments => _segments;
    public double MinX { get; }
    public double MinY { get; }
    public double MaxX { get; }
    public double MaxY { get; }
    public bool IsEmpty => _segments.Length == 0;

    private ToolpathModel(ToolpathSegment[] segments)
    {
        _segments = segments;
        double minX = 0, minY = 0, maxX = 0, maxY = 0; // incluye el inicio en 0,0
        foreach (var s in segments)
        {
            minX = Math.Min(minX, Math.Min(s.X0, s.X1));
            maxX = Math.Max(maxX, Math.Max(s.X0, s.X1));
            minY = Math.Min(minY, Math.Min(s.Y0, s.Y1));
            maxY = Math.Max(maxY, Math.Max(s.Y0, s.Y1));
        }
        MinX = minX; MinY = minY; MaxX = maxX; MaxY = maxY;
    }

    public static ToolpathModel Build(GCodeProgram program)
    {
        var segs = new List<ToolpathSegment>();
        var stream = new GCodeStream(program);
        double x = 0, y = 0, z = 0;

        void Add(double nx, double ny, double nz, bool rapid, int src)
        {
            if (nx == x && ny == y && nz == z) return; // sin movimiento
            segs.Add(new ToolpathSegment(x, y, nx, ny, z, nz, rapid, src));
            x = nx; y = ny; z = nz;
        }

        GCodeLine? line;
        while ((line = stream.Next()) != null)
        {
            switch (line.Command)
            {
                case "G00":
                case "G01":
                    Add(line.X ?? x, line.Y ?? y, line.Z ?? z, line.Command == "G00", line.SourceIndex);
                    break;
                case "G02":
                case "G03":
                {
                    double z0 = z, z1 = line.Z ?? z;
                    var points = ArcTessellator
                        .Tessellate(x, y, line.X ?? x, line.Y ?? y, line.I!.Value, line.J!.Value, line.Command == "G02")
                        .ToList();
                    for (int k = 0; k < points.Count; k++)
                        Add(points[k].X, points[k].Y, z0 + (z1 - z0) * (k + 1) / points.Count, false, line.SourceIndex);
                    break;
                }
                case "M47": // el trabajo vuelve a empezar: con una pasada basta para la vista
                case "M02":
                case "M30":
                    return new ToolpathModel(segs.ToArray());
            }
        }
        return new ToolpathModel(segs.ToArray());
    }

    /// <summary>Número de tramos con SourceIndex &lt; sourceIndex (búsqueda binaria).</summary>
    public int DoneCountFor(int sourceIndex)
    {
        int lo = 0, hi = _segments.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >>> 1;
            if (_segments[mid].SourceIndex < sourceIndex) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }
}
