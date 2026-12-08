using Tostatronic.Cnc.Core;
namespace Tostatronic.Cnc.Core.TwoSided;

/// <summary>Un barreno de calibración: dónde debería estar tras el volteo y dónde se midió.</summary>
public sealed class CalibrationPoint
{
    public required int Number { get; init; }
    /// <summary>Posición esperada tras un volteo perfecto (mm de trabajo).</summary>
    public required double NominalX { get; init; }
    public required double NominalY { get; init; }
    public double MeasuredX { get; internal set; }
    public double MeasuredY { get; internal set; }
    public bool IsCaptured { get; internal set; }
}

/// <summary>
/// Calibración después de voltear la placa: se van capturando los centros de los barrenos de
/// calibración con la máquina y, con lo capturado hasta el momento, se predice dónde está el
/// siguiente (sin puntos: la posición nominal; con uno: solo desplazamiento; con dos o más:
/// giro + desplazamiento por mínimos cuadrados). Al final da el error por punto y la
/// comparación de distancias medidas contra las de diseño.
/// </summary>
public sealed class TwoSidedCalibration
{
    /// <summary>Error por punto a partir del cual conviene volver a capturar (mm).</summary>
    public const double ToleranceMm = 0.10;

    private readonly List<CalibrationPoint> _points;

    /// <param name="nominal">Barrenos en el orden en que se capturan.</param>
    public TwoSidedCalibration(IEnumerable<(int Number, double X, double Y)> nominal)
    {
        _points = nominal.Select(n => new CalibrationPoint { Number = n.Number, NominalX = n.X, NominalY = n.Y }).ToList();
        if (_points.Count < 2)
            throw new ArgumentException(DiagnosticLanguage.Text("Hacen falta al menos 2 barrenos de calibración.", "At least 2 registration holes are required."));
    }

    public IReadOnlyList<CalibrationPoint> Points => _points;

    public int CapturedCount => _points.Count(p => p.IsCaptured);

    /// <summary>Con 2 puntos ya se puede corregir giro y desplazamiento.</summary>
    public bool IsUsable => CapturedCount >= 2;

    /// <summary>Índice del primer barreno sin capturar; -1 si ya están todos.</summary>
    public int NextIndex => _points.FindIndex(p => !p.IsCaptured);

    public void Capture(int index, double xMm, double yMm)
    {
        var p = _points[index];
        p.MeasuredX = xMm;
        p.MeasuredY = yMm;
        p.IsCaptured = true;
    }

    public void Clear(int index) => _points[index].IsCaptured = false;

    public void ClearAll()
    {
        foreach (var p in _points) p.IsCaptured = false;
    }

    /// <summary>La mejor corrección con lo capturado hasta ahora.</summary>
    public RigidTransform Current
    {
        get
        {
            var captured = _points.Where(p => p.IsCaptured).ToList();
            return RigidTransform.Fit(
                captured.Select(p => (p.NominalX, p.NominalY)).ToList(),
                captured.Select(p => (p.MeasuredX, p.MeasuredY)).ToList());
        }
    }

    /// <summary>Dónde debería estar el barreno según lo capturado hasta ahora.</summary>
    public (double X, double Y) Predict(int index)
    {
        var p = _points[index];
        return Current.Apply(p.NominalX, p.NominalY);
    }

    /// <summary>Distancia entre lo medido y lo que da el ajuste (mm); null si el punto no se ha
    /// capturado o aún no hay 2 puntos.</summary>
    public double? ErrorMm(int index)
    {
        var p = _points[index];
        if (!p.IsCaptured || !IsUsable) return null;
        var (x, y) = Current.Apply(p.NominalX, p.NominalY);
        return double.Hypot(x - p.MeasuredX, y - p.MeasuredY);
    }

    public double MaxErrorMm
    {
        get
        {
            double max = 0;
            for (int i = 0; i < _points.Count; i++)
                if (ErrorMm(i) is double e && e > max) max = e;
            return max;
        }
    }

    /// <summary>Índice del punto capturado con más error; -1 si aún no hay ajuste.</summary>
    public int WorstIndex
    {
        get
        {
            int worst = -1;
            double max = -1;
            for (int i = 0; i < _points.Count; i++)
                if (ErrorMm(i) is double e && e > max) { max = e; worst = i; }
            return worst;
        }
    }

    public bool WithinTolerance => IsUsable && MaxErrorMm <= ToleranceMm + 1e-9;

    /// <summary>Distancia entre cada par de barrenos capturados: medida contra diseño. Si no
    /// coinciden, algún centro quedó mal capturado (el volteo no cambia las distancias).</summary>
    public IEnumerable<(int A, int B, double MeasuredMm, double DesignMm)> Distances()
    {
        for (int i = 0; i < _points.Count; i++)
            for (int j = i + 1; j < _points.Count; j++)
            {
                var a = _points[i];
                var b = _points[j];
                if (!a.IsCaptured || !b.IsCaptured) continue;
                yield return (a.Number, b.Number,
                    double.Hypot(a.MeasuredX - b.MeasuredX, a.MeasuredY - b.MeasuredY),
                    double.Hypot(a.NominalX - b.NominalX, a.NominalY - b.NominalY));
            }
    }
}
