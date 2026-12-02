using Tostatronic.Cnc.Core.GCode;

namespace Tostatronic.Cnc.Tests;

public class ToolpathModelTests
{
    private static ToolpathModel Build(string gcode) => ToolpathModel.Build(GCodeProgram.FromText(gcode));

    [Fact]
    public void ProgramaSimple_UnTramoPorMovimientoYRapidoMarcado()
    {
        var m = Build("""
            G21
            G00 Z2
            G00 X10 Y5
            G01 Z-0.1 F100
            G01 X20
            G01 X20
            M05
            """);
        Assert.Equal(4, m.Segments.Count); // el G01 X20 repetido no mueve
        Assert.True(m.Segments[0].Rapid);
        Assert.True(m.Segments[1].Rapid);
        Assert.False(m.Segments[2].Rapid);
        Assert.False(m.Segments[3].Rapid);

        // bajada solo en Z
        var plunge = m.Segments[2];
        Assert.True(plunge.IsPureZ);
        Assert.Equal(10, plunge.X0); Assert.Equal(5, plunge.Y0);
        Assert.Equal(2, plunge.Z0); Assert.Equal(-0.1, plunge.Z1);

        // posición modal: Y y Z se conservan
        var cut = m.Segments[3];
        Assert.Equal((10.0, 5.0, 20.0, 5.0, -0.1, -0.1), (cut.X0, cut.Y0, cut.X1, cut.Y1, cut.Z0, cut.Z1));
        Assert.Equal(4, cut.SourceIndex);
    }

    [Fact]
    public void SourceIndex_NoDecrece()
    {
        var m = Build("""
            G00 Z1
            G00 X5 Y5
            G01 Z-0.1
            G02 X15 Y5 I5 J0
            G81 X20 Y20 Z-1 R0.5
            G01 X0 Y0
            """);
        for (int i = 1; i < m.Segments.Count; i++)
            Assert.True(m.Segments[i].SourceIndex >= m.Segments[i - 1].SourceIndex);
    }

    [Fact]
    public void CicloG81_SeExpandeEnCuatroTramos()
    {
        var m = Build("""
            G00 Z2
            G81 X10 Y5 Z-1.5 R0.5 F100
            M30
            """);
        Assert.Equal(5, m.Segments.Count);
        var c = m.Segments.Skip(1).ToList();
        Assert.All(c, s => Assert.Equal(1, s.SourceIndex));

        // XY en rápido a la altura actual
        Assert.True(c[0].Rapid);
        Assert.Equal((10.0, 5.0, 2.0), (c[0].X1, c[0].Y1, c[0].Z1));
        // rápido a R, taladro a Z con avance, regreso a la Z previa
        Assert.True(c[1].Rapid && c[1].IsPureZ && c[1].Z1 == 0.5);
        Assert.True(!c[2].Rapid && c[2].IsPureZ && c[2].Z1 == -1.5);
        Assert.True(c[3].Rapid && c[3].IsPureZ && c[3].Z1 == 2);
    }

    [Fact]
    public void Arco_VariosTramosQueTerminanEnElFinal()
    {
        var m = Build("""
            G00 X10 Y0
            G03 X-10 Y0 I-10 J0 Z-1
            """);
        var arc = m.Segments.Where(s => s.SourceIndex == 1).ToList();
        Assert.True(arc.Count > 5);
        Assert.All(arc, s => Assert.False(s.Rapid));
        Assert.Equal(-10, arc[^1].X1, 9);
        Assert.Equal(0, arc[^1].Y1, 9);
        Assert.Equal(-1, arc[^1].Z1, 9);
        for (int i = 1; i < arc.Count; i++)
        {
            Assert.Equal(arc[i - 1].X1, arc[i].X0);
            Assert.Equal(arc[i - 1].Y1, arc[i].Y0);
        }
        // semicírculo antihorario por arriba: llega a Y = 10
        Assert.Equal(10, m.MaxY, 2);
    }

    [Fact]
    public void Limites_IncluyenElOrigen()
    {
        var m = Build("""
            G00 X5 Y7
            G01 X30 Y12
            """);
        Assert.Equal(0, m.MinX);
        Assert.Equal(0, m.MinY);
        Assert.Equal(30, m.MaxX);
        Assert.Equal(12, m.MaxY);

        var neg = Build("G00 X-4 Y-3");
        Assert.Equal(-4, neg.MinX);
        Assert.Equal(-3, neg.MinY);
        Assert.Equal(0, neg.MaxX);
        Assert.Equal(0, neg.MaxY);
    }

    [Fact]
    public void ProgramaSinMovimientos_EstaVacio()
    {
        var m = Build("M03\nM05");
        Assert.True(m.IsEmpty);
        Assert.Equal(0, m.DoneCountFor(5));
    }

    [Fact]
    public void DoneCountFor_CuentaTramosAnteriores()
    {
        var m = Build("""
            G00 X1
            G00 X2
            G01 X3
            G01 X4
            """);
        Assert.Equal(4, m.Segments.Count);
        Assert.Equal(0, m.DoneCountFor(0));
        Assert.Equal(2, m.DoneCountFor(2));
        Assert.Equal(4, m.DoneCountFor(4));
        Assert.Equal(4, m.DoneCountFor(1000));
    }

    [Fact]
    public void M30_TerminaElRecorrido()
    {
        var m = Build("""
            G00 X1
            M30
            G00 X50 Y50
            """);
        Assert.Single(m.Segments);
        Assert.Equal(1, m.MaxX);
    }

    [Fact]
    public void M47_TerminaElRecorrido()
    {
        var m = Build("""
            G01 X1
            M47
            G01 X9
            """);
        Assert.Single(m.Segments);
    }
}
