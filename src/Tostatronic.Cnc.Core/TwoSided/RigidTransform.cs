using Tostatronic.Cnc.Core;
namespace Tostatronic.Cnc.Core.TwoSided;

/// <summary>
/// Giro + desplazamiento en el plano (sin escala ni espejo):
/// x' = Cos·x − Sin·y + Tx,  y' = Sin·x + Cos·y + Ty. Es la corrección que se aplica a la
/// segunda cara de una placa después de voltearla, igual que en bascula_cnc.py.
/// </summary>
public readonly record struct RigidTransform(double Cos, double Sin, double Tx, double Ty)
{
    public static RigidTransform Identity => new(1, 0, 0, 0);

    public static RigidTransform Translation(double dx, double dy) => new(1, 0, dx, dy);

    public bool IsIdentity => Cos == 1 && Sin == 0 && Tx == 0 && Ty == 0;

    /// <summary>Giro en grados (positivo = antihorario).</summary>
    public double AngleDeg => Math.Atan2(Sin, Cos) * 180.0 / Math.PI;

    public (double X, double Y) Apply(double x, double y) =>
        (Cos * x - Sin * y + Tx, Sin * x + Cos * y + Ty);

    /// <summary>
    /// Ajuste por mínimos cuadrados de los puntos de diseño (src) a los medidos (dst). Con un
    /// solo punto es un desplazamiento puro; con dos o más, giro + desplazamiento.
    /// </summary>
    public static RigidTransform Fit(IReadOnlyList<(double X, double Y)> src, IReadOnlyList<(double X, double Y)> dst)
    {
        if (src.Count != dst.Count)
            throw new ArgumentException(DiagnosticLanguage.Text("Las listas de puntos deben tener el mismo tamaño.", "Point lists must be the same size."));
        int n = src.Count;
        if (n == 0) return Identity;

        double sx = 0, sy = 0, dx = 0, dy = 0;
        for (int i = 0; i < n; i++)
        {
            sx += src[i].X; sy += src[i].Y;
            dx += dst[i].X; dy += dst[i].Y;
        }
        sx /= n; sy /= n; dx /= n; dy /= n;
        if (n == 1) return Translation(dx - sx, dy - sy);

        double num = 0, den = 0;
        for (int i = 0; i < n; i++)
        {
            double ax = src[i].X - sx, ay = src[i].Y - sy;
            double bx = dst[i].X - dx, by = dst[i].Y - dy;
            num += ax * by - ay * bx;
            den += ax * bx + ay * by;
        }
        if (Math.Abs(num) < 1e-12 && Math.Abs(den) < 1e-12)
            return Translation(dx - sx, dy - sy); // todos los puntos coinciden: no hay giro que medir
        double th = Math.Atan2(num, den);
        double c = Math.Cos(th), s = Math.Sin(th);
        return new RigidTransform(c, s, dx - (c * sx - s * sy), dy - (s * sx + c * sy));
    }
}
