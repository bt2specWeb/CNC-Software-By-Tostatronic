using Tostatronic.Cnc.Core;
using System.Globalization;
using Clipper2Lib;
using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Geometry;
using Tostatronic.Cnc.Cam.Gerber;
using Tostatronic.Cnc.Core.TwoSided;

namespace Tostatronic.Cnc.Cam.Jobs;

/// <summary>
/// Un barreno de calibración de dos caras: dónde va en el diseño, su número y dónde queda
/// sobre la CNC en la primera cara y (si el volteo fuera perfecto) en la segunda.
/// </summary>
public sealed record CalibrationHole(int Number, DrillHole Hole, PointD First, PointD SecondNominal);

/// <summary>
/// PCB de dos caras como en bascula_cnc.py: la primera cara lleva su aislamiento y TODOS los
/// barrenos; se voltea la placa de izquierda a derecha sin mover el cero X/Y, se miden con la
/// máquina los barrenos de calibración y la segunda cara (aislamiento y contorno) sale ya
/// corregida con el giro y el desplazamiento medidos. Los barrenos de calibración se AGREGAN
/// al diseño (no son de ningún componente): uno cerca de cada esquina, en un lugar libre de
/// cobre en las dos caras. Se numeran vistos en la primera cara: 1 = el más cercano a X0 Y0 y
/// los demás en el sentido de las manecillas (2 arriba-izq, 3 arriba-der, 4 abajo-der).
/// </summary>
public static class TwoSidedJob
{
    public const int MaxHoles = 4;

    /// <summary>Con los barrenos más juntos que esto el giro se mide mal (mm).</summary>
    public const double MinSpreadMm = 15.0;

    /// <summary>Broca por defecto de los barrenos de calibración (mm).</summary>
    public const double DefaultDiameterMm = 1.0;

    /// <summary>Distancia del centro del barreno a la orilla de la placa al colocarlos solos (mm).</summary>
    public const double EdgeInsetMm = 3.0;

    /// <summary>Espacio libre que se pide entre la orilla del barreno y el cobre (mm): deja pasar el aislamiento.</summary>
    public const double CopperClearanceMm = 0.8;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static BoardFace Other(BoardFace face) => face == BoardFace.Bottom ? BoardFace.Top : BoardFace.Bottom;

    private static CamOptions Options(CamOptions o, bool second, RigidTransform? align, IEnumerable<CalibrationHole>? holes = null)
    {
        var options = new CamOptions
        {
            Rotation = o.Rotation,
            TravelXMm = o.TravelXMm,
            TravelYMm = o.TravelYMm,
            SecondSide = second,
            Alignment = second ? align : null,
        };
        if (holes != null)
            options.ExtraDrills.AddRange(holes.Select(h => h.Hole));
        return options;
    }

    /// <summary>Cobre de las dos caras más los barrenos del diseño, crecido lo que ocupa el barreno de
    /// calibración más el espacio libre: un centro que caiga dentro queda demasiado cerca.</summary>
    private static Paths64 KeepOut(BoardModel board, double diameterMm)
    {
        var all = new Paths64();
        if (board.CopperTop != null) all.AddRange(board.CopperTop);
        if (board.CopperBottom != null) all.AddRange(board.CopperBottom);
        foreach (var d in board.Drills)
            all.Add(Geo.Circle(d.X, d.Y, d.Diameter / 2, 16));
        return Geo.Offset(Geo.Union(all), diameterMm / 2 + CopperClearanceMm);
    }

    /// <summary>Zona de la placa donde cabe el centro de un barreno sin acercarse a la orilla; vacío si no hay contorno.</summary>
    private static Paths64 SafeInside(BoardModel board, double diameterMm) =>
        board.Outline.Count > 0 ? Geo.Offset(Geo.Union(board.Outline), -(diameterMm / 2 + 1.0)) : new Paths64();

    /// <summary>
    /// Coloca hasta 4 barrenos de calibración, uno por esquina de la placa: a <see cref="EdgeInsetMm"/>
    /// de las orillas si ahí no hay cobre; si lo hay, en el lugar libre más cercano a esa esquina
    /// dentro de su cuadrante. Coordenadas de diseño. Una esquina sin lugar libre se queda sin barreno.
    /// </summary>
    public static List<DrillHole> PlaceHoles(BoardModel board, double diameterMm = DefaultDiameterMm)
    {
        var keepOut = KeepOut(board, diameterMm);
        var inside = SafeInside(board, diameterMm);
        double w = board.WidthMm, h = board.HeightMm;
        double maxU = Math.Max(EdgeInsetMm, w / 2 - 1), maxV = Math.Max(EdgeInsetMm, h / 2 - 1);
        const double step = 0.5;

        var placed = new List<DrillHole>();
        foreach (var (cx, cy, sx, sy) in new[]
                 {
                     (board.MinX, board.MinY, 1, 1), (board.MinX, board.MaxY, 1, -1),
                     (board.MaxX, board.MaxY, -1, -1), (board.MaxX, board.MinY, -1, 1),
                 })
        {
            DrillHole? best = null;
            double bestD = double.MaxValue;
            for (double u = EdgeInsetMm; u <= maxU + 1e-9; u += step)
                for (double v = EdgeInsetMm; v <= maxV + 1e-9; v += step)
                {
                    double d = double.Hypot(u, v);
                    if (d >= bestD) continue;
                    double x = cx + sx * u, y = cy + sy * v;
                    var pt = Geo.Pt(x, y);
                    if (Geo.InsideFilled(pt, keepOut)) continue;
                    if (inside.Count > 0 && !Geo.InsideFilled(pt, inside)) continue;
                    best = new DrillHole(Math.Round(x, 3), Math.Round(y, 3), diameterMm);
                    bestD = d;
                }
            if (best is { } hole && !placed.Any(p => double.Hypot(p.X - hole.X, p.Y - hole.Y) < 2 * diameterMm))
                placed.Add(hole);
        }
        return placed;
    }

    /// <summary>Numera los barrenos: 1 = el más cercano a X0 Y0 de la primera cara, y los demás
    /// en el sentido de las manecillas alrededor del centro del grupo.</summary>
    public static List<CalibrationHole> Number(BoardModel board, BoardFace firstFace, CamOptions o, IEnumerable<DrillHole> chosen)
    {
        var first = Options(o, false, null);
        var second = Options(o, true, null);
        var items = chosen.Distinct().Select(hole => (
            Hole: hole,
            First: CamGenerator.DesignToWork(board, firstFace, first, hole.X, hole.Y),
            Second: CamGenerator.DesignToWork(board, Other(firstFace), second, hole.X, hole.Y))).ToList();
        if (items.Count == 0) return new List<CalibrationHole>();

        double cx = items.Average(i => i.First.x), cy = items.Average(i => i.First.y);
        var start = items.OrderBy(i => double.Hypot(i.First.x, i.First.y)).First();
        double a0 = Math.Atan2(start.First.y - cy, start.First.x - cx);
        double Clockwise((DrillHole Hole, PointD First, PointD Second) i)
        {
            if (i.Hole == start.Hole) return -1; // el 1 siempre va primero
            double d = (a0 - Math.Atan2(i.First.y - cy, i.First.x - cx)) % (2 * Math.PI);
            return d < 0 ? d + 2 * Math.PI : d;
        }
        return items.OrderBy(Clockwise)
            .Select((i, k) => new CalibrationHole(k + 1, i.Hole, i.First, i.Second))
            .ToList();
    }

    /// <summary>¿Faltan barrenos para poder calibrar? null si hay suficientes.</summary>
    public static string? CheckHoles(IReadOnlyList<CalibrationHole> holes) =>
        holes.Count < 2 ? DiagnosticLanguage.Text("Hacen falta al menos 2 barrenos de calibración (lo mejor son 4, cerca de las esquinas).", "At least 2 registration holes are required (ideally 4 near the corners).") : null;

    /// <summary>Todo lo que conviene revisar de los barrenos de calibración: pocos, muy juntos,
    /// encima o muy cerca del cobre o de otro barreno, o fuera de la placa.</summary>
    public static List<string> HoleProblems(BoardModel board, IReadOnlyList<CalibrationHole> holes)
    {
        var problems = new List<string>();
        if (CheckHoles(holes) is { } few) { problems.Add(few); return problems; }

        double spread = 0;
        foreach (var a in holes)
            foreach (var b in holes)
                spread = Math.Max(spread, double.Hypot(a.First.x - b.First.x, a.First.y - b.First.y));
        if (spread < MinSpreadMm)
            problems.Add((DiagnosticLanguage.English ? $"Registration holes are too close together ({spread.ToString("0.0", Inv)} mm): " : $"Los barrenos de calibración están muy juntos ({spread.ToString("0.0", Inv)} mm): ") +
                         DiagnosticLanguage.Text("el giro de la placa se mediría mal. Sepáralos más.", "board rotation would be measured inaccurately. Move them further apart."));

        foreach (var h in holes)
        {
            var pt = Geo.Pt(h.Hole.X, h.Hole.Y);
            if (Geo.InsideFilled(pt, KeepOut(board, h.Hole.Diameter)))
                problems.Add((DiagnosticLanguage.English ? $"Registration hole {h.Number} overlaps or is closer than " : $"El barreno de calibración {h.Number} queda encima o a menos de ") +
                             (DiagnosticLanguage.English ? $"{CopperClearanceMm.ToString("0.0", Inv)} mm to copper or another hole: move it to a clear area." : $"{CopperClearanceMm.ToString("0.0", Inv)} mm del cobre o de otro barreno: muévelo a un lugar libre."));
            else if (board.Outline.Count > 0 && !Geo.InsideFilled(pt, Geo.Union(board.Outline)))
                problems.Add((DiagnosticLanguage.English ? $"Registration hole {h.Number} is OUTSIDE the board: usable, but the material " : $"El barreno de calibración {h.Number} queda FUERA de la placa: sirve, pero el material ") +
                             DiagnosticLanguage.Text("tiene que llegar hasta ahí y no debe moverse al cortar el contorno.", "must extend to that point and must not move when cutting the outline."));
        }
        return problems;
    }

    /// <summary>En qué orden se capturan tras el volteo: del último al primero (el último queda
    /// del lado de X0 Y0 al voltear), con su posición esperada.</summary>
    public static List<(int Number, double X, double Y)> CaptureOrder(IReadOnlyList<CalibrationHole> holes) =>
        holes.OrderByDescending(h => h.Number).Select(h => (h.Number, h.SecondNominal.x, h.SecondNominal.y)).ToList();

    private static string BaseName(BoardModel board, CamResult r) => board.Name + "_2caras" + (r.Rotated ? "_girada" : "");

    private static string Tag(BoardFace face) => face == BoardFace.Bottom ? "bottom" : "top";

    private static string N(double v) => v.ToString("0.000", Inv);

    /// <summary>Primera cara: aislamiento y todos los barrenos (los del diseño y los de calibración).</summary>
    public static CamResult GenerateFirst(BoardModel board, BoardFace firstFace, CamPreset p, CamOptions o,
                                          IReadOnlyList<CalibrationHole> holes)
    {
        var r = CamGenerator.Generate(board, firstFace, p, Options(o, false, null, holes));
        foreach (var h in holes)
            r.CalibrationHoles.Add((h.Number, h.First));
        r.HeaderNotes.Add(DiagnosticLanguage.Text("DOS CARAS - cara 1 de 2. No mover el cero X Y hasta terminar la cara 2", "DOUBLE-SIDED - side 1 of 2. Do not change X Y zero until side 2 is complete"));
        if (holes.Count > 0)
            r.HeaderNotes.Add(DiagnosticLanguage.Text("Barrenos de calibracion: ", "Registration holes: ") +
                              string.Join("  ", holes.Select(h => $"{h.Number} X{N(h.First.x)} Y{N(h.First.y)}")));
        r.Warnings.AddRange(HoleProblems(board, holes));

        string name = BaseName(board, r);
        r.Files.Clear();
        r.Files.Add(($"{name}_1_{Tag(firstFace)}_aislamiento.nc", GCodeEmitter.Isolation(r, p)));
        foreach (var (bit, pts) in r.DrillGroups)
        {
            string bitText = bit.ToString("0.0#", Inv).Replace('.', '_');
            r.Files.Add(($"{name}_2_barrenos_{bitText}mm.nc", GCodeEmitter.Drill(r, bit, pts, p)));
        }
        return r;
    }

    /// <summary>Segunda cara: aislamiento y contorno, ya con la corrección medida (null = volteo
    /// perfecto, para la vista previa antes de calibrar).</summary>
    public static CamResult GenerateSecond(BoardModel board, BoardFace firstFace, CamPreset p, CamOptions o,
                                           IReadOnlyList<CalibrationHole> holes, RigidTransform? align)
    {
        var face = Other(firstFace);
        var options = Options(o, true, align, holes);
        var r = CamGenerator.Generate(board, face, p, options);
        foreach (var h in holes)
            r.CalibrationHoles.Add((h.Number, CamGenerator.DesignToWork(board, face, options, h.Hole.X, h.Hole.Y)));
        r.OriginNote = DiagnosticLanguage.Text("mm, GRBL. X0 Y0 = el MISMO cero de la cara 1, no moverlo. Z0 = cobre de esta cara, volver a tocar Z", "mm, GRBL. X0 Y0 = the SAME zero as side 1, do not change it. Z0 = copper on this side, probe Z again");
        r.HeaderNotes.Add(DiagnosticLanguage.Text("DOS CARAS - cara 2 de 2, placa volteada de izquierda a derecha", "DOUBLE-SIDED - side 2 of 2, board flipped left to right"));
        r.HeaderNotes.Add(align is { } t
            ? (DiagnosticLanguage.English ? $"Corrected with registration holes: rotation {t.AngleDeg.ToString("0.000", Inv)} degrees, " : $"Corregida con los barrenos de calibracion: giro {t.AngleDeg.ToString("0.000", Inv)} grados, ") +
              (DiagnosticLanguage.English ? $"offset X{N(t.Tx)} Y{N(t.Ty)}" : $"desplazamiento X{N(t.Tx)} Y{N(t.Ty)}")
            : DiagnosticLanguage.Text("SIN CORREGIR: falta medir los barrenos de calibracion", "UNCORRECTED: registration holes have not been measured"));

        string name = BaseName(board, r);
        r.Files.Clear();
        r.Files.Add(($"{name}_3_{Tag(face)}_aislamiento.nc", GCodeEmitter.Isolation(r, p)));
        if (r.Contour.Count > 0)
            r.Files.Add(($"{name}_4_contorno.nc", GCodeEmitter.Contour(r, p)));
        return r;
    }
}
