using System.Globalization;
using System.IO.Compression;
using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Gerber;
using Tostatronic.Cnc.Cam.Jobs;
using Tostatronic.Cnc.Core.GCode;
using Tostatronic.Cnc.Core.TwoSided;

namespace Tostatronic.Cnc.Tests;

public class RigidTransformTests
{
    private static (double X, double Y) Move((double X, double Y) p, double deg, double tx, double ty)
    {
        double r = deg * Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        return (c * p.X - s * p.Y + tx, s * p.X + c * p.Y + ty);
    }

    // los barrenos A B C D de la báscula (bascula_cnc.py), vistos desde la cara superior
    private static readonly (double X, double Y)[] Cal = { (3.5, 3.5), (76.5, 3.5), (3.5, 52.5), (76.5, 52.5) };

    [Fact]
    public void RecuperaUnGiroYDesplazamientoConocidos()
    {
        var dst = Cal.Select(p => Move(p, 1.25, 2.3, -0.8)).ToArray();
        var t = RigidTransform.Fit(Cal, dst);
        Assert.Equal(1.25, t.AngleDeg, 6);
        for (int i = 0; i < Cal.Length; i++)
        {
            var (x, y) = t.Apply(Cal[i].X, Cal[i].Y);
            Assert.Equal(dst[i].X, x, 9);
            Assert.Equal(dst[i].Y, y, 9);
        }
    }

    [Fact]
    public void UnSoloPuntoEsDesplazamientoPuro()
    {
        var t = RigidTransform.Fit(new[] { (3.5, 3.5) }, new[] { (5.0, 3.0) });
        Assert.Equal(0, t.AngleDeg, 9);
        Assert.Equal((11.5, 9.5), t.Apply(10, 10));
    }

    [Fact]
    public void ConRuidoPromediaComoElScriptDeLaBascula()
    {
        // mismo cálculo que bascula_cnc.py: th = atan2(Σ cruz, Σ punto) sobre puntos centrados
        var dst = Cal.Select(p => Move(p, -0.6, 1.0, 0.5)).ToArray();
        dst[0] = (dst[0].X + 0.08, dst[0].Y - 0.05);
        dst[3] = (dst[3].X - 0.04, dst[3].Y + 0.07);
        int n = Cal.Length;
        double sx = Cal.Average(p => p.X), sy = Cal.Average(p => p.Y), dx = dst.Average(p => p.X), dy = dst.Average(p => p.Y);
        double num = 0, den = 0;
        for (int i = 0; i < n; i++)
        {
            num += (Cal[i].X - sx) * (dst[i].Y - dy) - (Cal[i].Y - sy) * (dst[i].X - dx);
            den += (Cal[i].X - sx) * (dst[i].X - dx) + (Cal[i].Y - sy) * (dst[i].Y - dy);
        }
        double th = Math.Atan2(num, den);

        var t = RigidTransform.Fit(Cal, dst);
        Assert.Equal(th * 180 / Math.PI, t.AngleDeg, 9);
        var (cx, cy) = t.Apply(sx, sy); // el centroide de diseño cae en el centroide medido
        Assert.Equal(dx, cx, 9);
        Assert.Equal(dy, cy, 9);
    }

    [Fact]
    public void LaCalibracionPrediceElSiguienteBarreno()
    {
        // se capturan 4, 3, 2, 1; la placa quedó girada 0.8° y corrida (1.5, −0.7)
        var nominal = new[] { (4, 3.5, 3.5), (3, 3.5, 52.5), (2, 76.5, 52.5), (1, 76.5, 3.5) };
        var cal = new TwoSidedCalibration(nominal);
        (double X, double Y) Real(int i) => Move((nominal[i].Item2, nominal[i].Item3), 0.8, 1.5, -0.7);

        Assert.Equal(0, cal.NextIndex);
        Assert.Equal((3.5, 3.5), cal.Predict(0)); // sin capturas: la posición nominal
        Assert.False(cal.IsUsable);

        cal.Capture(0, Real(0).X, Real(0).Y);
        var p1 = cal.Predict(1); // con un punto: solo desplazamiento, falla por el giro (49 mm · sin 0.8° ≈ 0.68)
        Assert.InRange(double.Hypot(p1.X - Real(1).X, p1.Y - Real(1).Y), 0.5, 0.9);
        Assert.Null(cal.ErrorMm(0));

        cal.Capture(1, Real(1).X, Real(1).Y);
        Assert.True(cal.IsUsable);
        var p2 = cal.Predict(2); // con dos: giro + desplazamiento, exacto
        Assert.Equal(Real(2).X, p2.X, 6);
        Assert.Equal(Real(2).Y, p2.Y, 6);

        cal.Capture(2, Real(2).X, Real(2).Y);
        cal.Capture(3, Real(3).X + 0.3, Real(3).Y); // el último, mal centrado
        Assert.Equal(-1, cal.NextIndex);
        Assert.False(cal.WithinTolerance);
        Assert.Equal(3, cal.WorstIndex);
        var d = cal.Distances().Single(x => x.A == 4 && x.B == 3);
        Assert.Equal(49.0, d.DesignMm, 6);
        Assert.Equal(49.0, d.MeasuredMm, 6);

        cal.Capture(3, Real(3).X, Real(3).Y); // recaptura
        Assert.True(cal.WithinTolerance);
        Assert.Equal(0.8, cal.Current.AngleDeg, 6);
    }
}

public class TwoSidedJobTests
{
    private const string OutlineGko = """
        %FSLAX34Y34*%
        %MOMM*%
        %ADD10C,0.100000*%
        D10*
        X0Y0D02*
        X400000Y0D01*
        X400000Y300000D01*
        X0Y300000D01*
        X0Y0D01*
        M02*
        """;

    // pads en las 4 esquinas y uno al centro; pista inferior a lo largo de abajo
    private const string BottomGbl = """
        %FSLAX34Y34*%
        %MOMM*%
        %ADD10C,1.800000*%
        %ADD11C,0.800000*%
        D10*
        X40000Y40000D03*
        X40000Y260000D03*
        X360000Y260000D03*
        X360000Y40000D03*
        X220000Y150000D03*
        D11*
        X40000Y40000D02*
        X360000Y40000D01*
        M02*
        """;

    // la cara superior: mismos pads y una pista vertical a la izquierda
    private const string TopGtl = """
        %FSLAX34Y34*%
        %MOMM*%
        %ADD10C,1.800000*%
        %ADD11C,0.800000*%
        D10*
        X40000Y40000D03*
        X40000Y260000D03*
        X360000Y260000D03*
        X360000Y40000D03*
        X220000Y150000D03*
        D11*
        X40000Y40000D02*
        X40000Y260000D01*
        M02*
        """;

    private const string DrillFile = """
        M48
        METRIC,LZ
        T01C0.900
        %
        T01
        X4.0Y4.0
        X4.0Y26.0
        X36.0Y26.0
        X36.0Y4.0
        X22.0Y15.0
        M30
        """;

    private static BoardModel LoadBoard()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"dos_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "Gerber_DosCaras.zip");
        using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var (name, content) in new[]
                     {
                         ("Gerber_BottomLayer.GBL", BottomGbl), ("Gerber_TopLayer.GTL", TopGtl),
                         ("Gerber_BoardOutlineLayer.GKO", OutlineGko), ("Drill_PTH_Through.DRL", DrillFile),
                     })
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open());
                w.Write(content);
            }
        }
        try { return BoardLoader.LoadZip(path); }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void UnArchivoBinarioConNombreDeCapaSeIgnoraConAvisoYElGmEsContorno()
    {
        // caso real: un documento de CAMtastic guardado como .GBL junto a los Gerber de Altium
        string binary = "N" + (char)1 + (char)0 + (char)0 + "$C:/PROGRAM FILES/ALTIUM/AD23/System" + (char)0 + "pcb.gbl" + (char)0;
        string dir = Path.Combine(Path.GetTempPath(), $"dos_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        BoardModel board;
        try
        {
            File.WriteAllText(Path.Combine(dir, "PCB x.GTL"), TopGtl);
            File.WriteAllText(Path.Combine(dir, "PCB x.GBL"), binary);
            File.WriteAllText(Path.Combine(dir, "PCB x.GM"), OutlineGko);
            board = BoardLoader.LoadFolder(dir);
        }
        finally { Directory.Delete(dir, true); }
        Assert.NotNull(board.CopperTop);
        Assert.Null(board.CopperBottom);
        Assert.NotEmpty(board.Outline);
        Assert.Contains(board.Warnings, w => w.Contains("PCB x.GBL") && w.Contains("NO es un archivo Gerber"));
        Assert.Equal(BoardLoader.FileKind.Outline, BoardLoader.Classify("PCB carrito.GM", () => ""));
    }

    private static CamOptions Opt(RotationMode rotation) => new() { Rotation = rotation };

    /// <summary>Barrenos de calibración agregados a mano en las esquinas (coordenadas de diseño).</summary>
    private static readonly DrillHole[] Added =
    {
        new(2.0, 2.0, 1.0), new(2.0, 28.0, 1.0), new(38.0, 28.0, 1.0), new(38.0, 2.0, 1.0),
    };

    [Theory]
    [InlineData(RotationMode.None, BoardFace.Bottom)]
    [InlineData(RotationMode.Rotate90, BoardFace.Bottom)]
    [InlineData(RotationMode.None, BoardFace.Top)]
    [InlineData(RotationMode.Rotate90, BoardFace.Top)]
    public void LaSegundaCaraEsLaPrimeraVolteadaDeIzquierdaADerecha(RotationMode rotation, BoardFace firstFace)
    {
        var board = LoadBoard();
        var o = Opt(rotation);
        double width = rotation == RotationMode.Rotate90 ? 30 : 40;
        var holes = TwoSidedJob.Number(board, firstFace, o, board.Drills);
        Assert.Equal(5, holes.Count);
        foreach (var h in holes)
        {
            Assert.Equal(width - h.First.x, h.SecondNominal.x, 3);
            Assert.Equal(h.First.y, h.SecondNominal.y, 3);
        }

        // y el cobre de la segunda cara sigue rodeando a sus barrenos
        var second = TwoSidedJob.GenerateSecond(board, firstFace, new CamPreset(), o, holes, null);
        Assert.Equal(width, second.WidthMm, 3);
        foreach (var (_, at) in second.CalibrationHoles)
            Assert.Contains(second.Copper, path => Clipper2Lib.Clipper.PointInPolygon(at, path) == Clipper2Lib.PointInPolygonResult.IsInside);
    }

    [Fact]
    public void ColocaUnBarrenoPorEsquinaEnLugarLibreDeCobre()
    {
        var board = LoadBoard();
        var placed = TwoSidedJob.PlaceHoles(board);
        Assert.Equal(4, placed.Count);
        // uno en cada cuadrante de la placa de 40 × 30, cerca de su esquina
        Assert.Equal(4, placed.Select(h => (h.X < 20, h.Y < 15)).Distinct().Count());
        Assert.All(placed, h => Assert.True(Math.Min(h.X, 40 - h.X) < 10 && Math.Min(h.Y, 30 - h.Y) < 10));
        Assert.All(placed, h => Assert.Equal(TwoSidedJob.DefaultDiameterMm, h.Diameter));
        // lejos de los barrenos del diseño y sin avisos
        Assert.All(placed, h => Assert.All(board.Drills, d => Assert.True(double.Hypot(d.X - h.X, d.Y - h.Y) > 1.5)));
        var holes = TwoSidedJob.Number(board, BoardFace.Bottom, Opt(RotationMode.None), placed);
        Assert.Empty(TwoSidedJob.HoleProblems(board, holes));

        // uno puesto encima de un pad sí se avisa
        var bad = TwoSidedJob.Number(board, BoardFace.Bottom, Opt(RotationMode.None),
                                     new[] { new DrillHole(4.0, 4.0, 1.0), new DrillHole(38.0, 28.0, 1.0) });
        Assert.Contains(TwoSidedJob.HoleProblems(board, bad), w => w.Contains("encima"));
    }

    [Theory]
    [InlineData(RotationMode.None, BoardFace.Bottom)]
    [InlineData(RotationMode.Rotate90, BoardFace.Bottom)]
    [InlineData(RotationMode.None, BoardFace.Top)]
    [InlineData(RotationMode.Rotate90, BoardFace.Top)]
    public void UnClicSobreElDibujoRegresaAlMismoPuntoDelDiseno(RotationMode rotation, BoardFace face)
    {
        var board = LoadBoard();
        var o = Opt(rotation);
        var w = CamGenerator.DesignToWork(board, face, o, 7.3, 21.4);
        var d = CamGenerator.WorkToDesign(board, face, o, w.x, w.y);
        Assert.Equal(7.3, d.x, 3);
        Assert.Equal(21.4, d.y, 3);
    }

    [Fact]
    public void NumeraLosBarrenosEnSentidoHorarioDesdeElOrigen()
    {
        var board = LoadBoard();
        var o = Opt(RotationMode.None);
        var holes = TwoSidedJob.Number(board, BoardFace.Bottom, o, Added);
        // cara inferior en espejo: X de trabajo = 40 − X de diseño
        Assert.Equal(new[] { (2.0, 2.0), (2.0, 28.0), (38.0, 28.0), (38.0, 2.0) },
                     holes.Select(h => (Math.Round(h.First.x, 3), Math.Round(h.First.y, 3))));
        Assert.Equal(new[] { 1, 2, 3, 4 }, holes.Select(h => h.Number));
        Assert.Null(TwoSidedJob.CheckHoles(holes));

        // tras el volteo se capturan 4, 3, 2, 1 y el 4 queda junto al origen
        var order = TwoSidedJob.CaptureOrder(holes);
        Assert.Equal(new[] { 4, 3, 2, 1 }, order.Select(p => p.Number));
        Assert.Equal(2.0, order[0].X, 3);
        Assert.Equal(2.0, order[0].Y, 3);

        Assert.NotNull(TwoSidedJob.CheckHoles(holes.Take(1).ToList()));
    }

    [Fact]
    public void LaPrimeraCaraLlevaAislamientoYBarrenosYLaSegundaAislamientoYContorno()
    {
        var board = LoadBoard();
        var o = Opt(RotationMode.None);
        var p = new CamPreset { DrillSingleBit = true };
        var holes = TwoSidedJob.Number(board, BoardFace.Bottom, o, Added);

        var first = TwoSidedJob.GenerateFirst(board, BoardFace.Bottom, p, o, holes);
        Assert.Equal(new[] { "DosCaras_2caras_1_bottom_aislamiento.nc", "DosCaras_2caras_2_barrenos_1_0mm.nc" },
                     first.Files.Select(f => f.FileName));
        Assert.Contains("Barrenos de calibracion: 1 X2.000 Y2.000", first.Files[1].Content);
        Assert.Equal(9, first.DrillCount); // los 5 del diseño más los 4 de calibración agregados
        Assert.Contains("X2.000 Y2.000", first.Files[1].Content.Split("Barrenos de calibracion")[1].Split('\n', 2)[1]);

        var second = TwoSidedJob.GenerateSecond(board, BoardFace.Bottom, p, o, holes, null);
        Assert.Equal(new[] { "DosCaras_2caras_3_top_aislamiento.nc", "DosCaras_2caras_4_contorno.nc" },
                     second.Files.Select(f => f.FileName));
        Assert.Contains("SIN CORREGIR", second.Files[0].Content);
        foreach (var (_, content) in first.Files.Concat(second.Files))
            Assert.NotNull(GCodeProgram.FromText(content)); // todos se pueden cargar en la máquina
    }

    [Fact]
    public void LaCorreccionMueveLaSegundaCaraPeroNoElRegresoAlOrigen()
    {
        var board = LoadBoard();
        var o = Opt(RotationMode.None);
        var p = new CamPreset();
        var holes = TwoSidedJob.Number(board, BoardFace.Bottom, o, Added);

        // la placa quedó girada 1° y corrida: se "miden" los barrenos donde realmente están
        double r = Math.PI / 180, c = Math.Cos(r), s = Math.Sin(r);
        var real = new RigidTransform(c, s, 2.0, -1.5);
        var cal = new TwoSidedCalibration(TwoSidedJob.CaptureOrder(holes));
        for (int i = 0; i < cal.Points.Count; i++)
        {
            var (x, y) = real.Apply(cal.Points[i].NominalX, cal.Points[i].NominalY);
            cal.Capture(i, x, y);
        }
        Assert.True(cal.WithinTolerance);

        var nominal = TwoSidedJob.GenerateSecond(board, BoardFace.Bottom, p, o, holes, null);
        var fixedUp = TwoSidedJob.GenerateSecond(board, BoardFace.Bottom, p, o, holes, cal.Current);

        // los barrenos de calibración quedan donde se midieron
        foreach (var pt in cal.Points)
        {
            var at = fixedUp.CalibrationHoles.Single(h => h.Number == pt.Number).At;
            Assert.Equal(pt.MeasuredX, at.x, 3);
            Assert.Equal(pt.MeasuredY, at.y, 3);
        }
        // el contorno gira con la placa: la esquina (0, 0) nominal va a (2.0, −1.5) más el offset de la fresa
        Assert.Equal(nominal.Contour.Min(q => q.x) + 2.0 - 30 * s, fixedUp.Contour.Min(q => q.x), 1);

        string gcode = fixedUp.Files[0].Content;
        Assert.Contains("giro 1.000 grados, desplazamiento X2.000 Y-1.500", gcode);
        var lines = gcode.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.Equal("G0 X0 Y0", lines[^2]); // el regreso al cero de trabajo no se corrige
        // y los cortes sí: mismos anillos, corridos
        Assert.Equal(nominal.Isolation.Count, fixedUp.Isolation.Count);
        Assert.Equal(nominal.IsolationLengthMm, fixedUp.IsolationLengthMm, 1);
        double x0 = double.Parse(lines.First(l => l.StartsWith("G0 X")).Split(' ')[1][1..], CultureInfo.InvariantCulture);
        Assert.NotEqual(nominal.Isolation[0][0].x, x0, 2);
    }

    [Fact]
    public void SinUnaDeLasCarasNoSePuedeHacerDeDosCaras()
    {
        var board = LoadBoard();
        board.CopperTop = null;
        var o = Opt(RotationMode.None);
        var holes = TwoSidedJob.Number(board, BoardFace.Bottom, o, board.Drills);
        Assert.Throws<InvalidOperationException>(() =>
            TwoSidedJob.GenerateSecond(board, BoardFace.Bottom, new CamPreset(), o, holes, null));
    }
}
