namespace Tostatronic.Cnc.Core.Leveling;

/// <summary>Celda de la rejilla de calibración (columna desde xmin, fila desde ymax, como Wegstr).</summary>
public readonly record struct GridCell(int Col, int Row);

/// <summary>Un punto a sondear: la celda y la posición exacta (en pasos) donde el corte la pisa primero.</summary>
public readonly record struct LevelingPoint(GridCell Cell, long XSteps, long YSteps);

/// <summary>
/// Mapa de calibración de altura estilo Wegstr (ver docs/wegstr-analisis.md §4): una rejilla
/// sobre el bounding box del programa cuyos puntos de sondeo son el primer punto donde la
/// trayectoria de corte pisa cada celda, en el orden del recorrido. Tras sondear guarda el
/// desnivel medido por celda en pasos de Z, con signo positivo = superficie más alta que la
/// referencia en X0 Y0.
/// </summary>
public sealed class LevelingMap
{
    private readonly Dictionary<GridCell, int> _offsets = new();
    private readonly Dictionary<GridCell, (long X, long Y)> _samplePos = new();
    private readonly HashSet<GridCell> _seen = new();
    private readonly List<LevelingPoint> _points = new();

    public LevelingMap(double rasterMm, long cellStepsX, long cellStepsY, long minXSteps, long maxYSteps, double mmPerStepZ)
    {
        RasterMm = rasterMm;
        CellStepsX = Math.Max(1, cellStepsX);
        CellStepsY = Math.Max(1, cellStepsY);
        MinXSteps = minXSteps;
        MaxYSteps = maxYSteps;
        MmPerStepZ = mmPerStepZ;
    }

    public double RasterMm { get; }
    public long CellStepsX { get; }
    public long CellStepsY { get; }
    public long MinXSteps { get; }
    public long MaxYSteps { get; }
    public double MmPerStepZ { get; }

    /// <summary>Puntos a sondear, en el orden en que el G-code recorre la placa.</summary>
    public IReadOnlyList<LevelingPoint> ProbePoints => _points;

    public int OffsetCount => _offsets.Count;
    public bool HasOffsets => _offsets.Count > 0;
    public double MinOffsetMm { get; private set; }
    public double MaxOffsetMm { get; private set; }

    public GridCell CellOf(long xSteps, long ySteps) =>
        new((int)((xSteps - MinXSteps) / CellStepsX), (int)((MaxYSteps - ySteps) / CellStepsY));

    /// <summary>Registra la posición de un micro-comando de corte; la primera por celda queda como punto de sondeo.</summary>
    public void RegisterCutPoint(long xSteps, long ySteps)
    {
        var cell = CellOf(xSteps, ySteps);
        if (_seen.Add(cell))
            _points.Add(new LevelingPoint(cell, xSteps, ySteps));
    }

    /// <summary>Registra el desnivel de una celda sin posición exacta: se toma el centro de la celda.</summary>
    public void SetOffset(GridCell cell, int steps) =>
        SetOffset(cell, steps,
            MinXSteps + cell.Col * CellStepsX + CellStepsX / 2,
            MaxYSteps - cell.Row * CellStepsY - CellStepsY / 2);

    /// <summary>Registra el desnivel medido en una celda y la posición exacta (pasos) donde se sondeó.</summary>
    public void SetOffset(GridCell cell, int steps, long xSteps, long ySteps)
    {
        _offsets[cell] = steps;
        _samplePos[cell] = (xSteps, ySteps);
        double mm = steps * MmPerStepZ;
        if (mm < MinOffsetMm) MinOffsetMm = mm;
        if (mm > MaxOffsetMm) MaxOffsetMm = mm;
    }

    public bool TryGetOffset(GridCell cell, out int steps) => _offsets.TryGetValue(cell, out steps);

    /// <summary>Posición (pasos) donde se midió el desnivel de una celda.</summary>
    public bool TryGetSamplePosition(GridCell cell, out long xSteps, out long ySteps)
    {
        bool ok = _samplePos.TryGetValue(cell, out var p);
        (xSteps, ySteps) = p;
        return ok;
    }

    /// <summary>Desniveles medidos por celda (para guardar el mapa).</summary>
    public IReadOnlyDictionary<GridCell, int> Offsets => _offsets;

    /// <summary>Radio de influencia de un punto medido, en celdas.</summary>
    private const double InfluenceCells = 2.0;

    /// <summary>
    /// Desnivel interpolado en (x, y), en pasos de Z. A diferencia de Wegstr (un valor fijo por
    /// celda), ajusta un plano local por mínimos cuadrados ponderados a los puntos medidos en
    /// un radio de 2 celdas: pasa exactamente por cada punto medido, reproduce una placa
    /// inclinada sin escalones y cambia de forma continua, lo que permite separar los puntos
    /// varios mm. El resultado nunca sale del rango de los puntos vecinos (no extrapola de más).
    /// Devuelve false si no hay ningún punto medido dentro del radio.
    /// </summary>
    public bool TryInterpolate(long xSteps, long ySteps, out int steps)
    {
        steps = 0;
        var c = CellOf(xSteps, ySteps);
        const int reach = 2;
        // sumas del ajuste a + b·u + c·v con u, v en celdas respecto al punto consultado
        double sw = 0, su = 0, sv = 0, suu = 0, suv = 0, svv = 0, sz = 0, suz = 0, svz = 0;
        double zMin = double.MaxValue, zMax = double.MinValue;
        int n = 0;
        for (int dc = -reach; dc <= reach; dc++)
        {
            for (int dr = -reach; dr <= reach; dr++)
            {
                var cell = new GridCell(c.Col + dc, c.Row + dr);
                if (!_offsets.TryGetValue(cell, out int z)) continue;
                var (px, py) = _samplePos[cell];
                double u = (double)(px - xSteps) / CellStepsX;
                double v = (double)(py - ySteps) / CellStepsY;
                double d = Math.Sqrt(u * u + v * v);
                if (d >= InfluenceCells) continue;
                if (d < 1e-6) { steps = z; return true; } // justo sobre un punto medido
                // peso de Shepard modificado: infinito en el punto, cero en el borde del radio
                double w = (InfluenceCells - d) / (InfluenceCells * d);
                w *= w;
                sw += w; su += w * u; sv += w * v;
                suu += w * u * u; suv += w * u * v; svv += w * v * v;
                sz += w * z; suz += w * u * z; svz += w * v * z;
                if (z < zMin) zMin = z;
                if (z > zMax) zMax = z;
                n++;
            }
        }
        if (n == 0) return false;

        double value = sz / sw; // promedio ponderado: respaldo y caso de un solo punto
        if (n >= 2)
        {
            // regularización de la pendiente: con puntos alineados (una pista recta) la
            // pendiente perpendicular no se puede conocer y se queda en cero
            double reg = 1e-3 * sw;
            double a11 = sw, a12 = su, a13 = sv;
            double a22 = suu + reg, a23 = suv, a33 = svv + reg;
            double det = a11 * (a22 * a33 - a23 * a23)
                       - a12 * (a12 * a33 - a23 * a13)
                       + a13 * (a12 * a23 - a22 * a13);
            if (Math.Abs(det) > 1e-12 * sw * sw * sw)
            {
                double detA = sz * (a22 * a33 - a23 * a23)
                            - a12 * (suz * a33 - a23 * svz)
                            + a13 * (suz * a23 - a22 * svz);
                value = detA / det; // el plano evaluado en el punto consultado (u = v = 0)
            }
        }
        steps = (int)Math.Round(Math.Clamp(value, zMin, zMax));
        return true;
    }
}
