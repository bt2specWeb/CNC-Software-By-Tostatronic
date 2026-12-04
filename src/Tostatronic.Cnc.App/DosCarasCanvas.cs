using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Tostatronic.Cnc.Cam.Jobs;

namespace Tostatronic.Cnc.App;

public enum CalMarkerState { Pending, Current, Done, Bad }

/// <summary>Un barreno de calibración sobre el dibujo: número, posición de trabajo (mm) y estado.</summary>
public readonly record struct CalMarker(int Number, Point At, CalMarkerState State);

/// <summary>
/// Dibujo del asistente de dos caras: la cara que toca (cobre, aislamiento, barrenos,
/// contorno) como se ve sobre la CNC, los barrenos de calibración con su número y la posición
/// de la herramienta. Rueda = zoom, arrastrar = mover, doble clic = ajustar; un clic avisa
/// con <see cref="PointClicked"/> (para poner o quitar barrenos de calibración).
/// </summary>
public sealed class DosCarasCanvas : FrameworkElement
{
    private StreamGeometry? _copper, _isolation, _contour;
    private Geometry? _drills;
    private double _toolMm = 0.2, _contourToolMm = 1.0;
    private bool _contourIsCut;
    private Rect _bounds = new(0, 0, 10, 10);
    private bool _clickEnabled;
    private IReadOnlyList<CalMarker> _markers = Array.Empty<CalMarker>();

    private double _toolX, _toolY;
    private bool _toolVisible;
    private readonly DrawingVisual _toolLayer = new();

    private double _scale = 4, _ox = 40, _oy = 40;
    private bool _pendingFit = true;
    private bool _userView; // el usuario hizo zoom o movió el dibujo: ya no se reajusta solo
    private Point? _dragStart;
    private double _dragOx, _dragOy;
    private bool _dragged;

    private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)));
    private static readonly Brush CopperBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xC2, 0x84, 0x3C)));
    private static readonly Brush IsoBrush = Freeze(new SolidColorBrush(Color.FromArgb(0xCC, 0x4F, 0xC3, 0xF7)));
    private static readonly Brush ContourBrush = Freeze(new SolidColorBrush(Color.FromArgb(0x99, 0xE5, 0x39, 0x35)));
    private static readonly Brush DrillBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)));
    private static readonly Brush DrillEdgeBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9B, 0xA6)));
    private static readonly Brush LabelBg = Freeze(new SolidColorBrush(Color.FromArgb(0xE0, 0x10, 0x12, 0x16)));
    private static readonly Color PendingColor = Color.FromRgb(0xFF, 0x52, 0x52);
    private static readonly Color CurrentColor = Color.FromRgb(0xFF, 0xEB, 0x3B);
    private static readonly Color DoneColor = Color.FromRgb(0x7B, 0xC6, 0x7E);
    private static readonly Color BadColor = Color.FromRgb(0xFF, 0xB7, 0x4D);
    private static readonly Pen OriginPen = Freeze(new Pen(Brushes.White, 1.5));
    private static readonly Pen ToolPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)), 2));
    private static readonly Pen ToolHaloPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0x10, 0x12, 0x16)), 4));
    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    /// <summary>Se hizo clic (sin arrastrar) en ese punto, en mm de trabajo.</summary>
    public event Action<Point>? PointClicked;

    public DosCarasCanvas()
    {
        ClipToBounds = true;
        AddVisualChild(_toolLayer);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _toolLayer : throw new ArgumentOutOfRangeException(nameof(index));

    // ---- API ----

    /// <summary>Cambia lo que se dibuja. Con <paramref name="clickEnabled"/> un clic avisa por
    /// <see cref="PointClicked"/> (para poner o quitar barrenos de calibración).</summary>
    public void SetScene(CamResult? r, CamPreset? preset, bool clickEnabled,
                         IReadOnlyList<CalMarker> markers, bool refit)
    {
        // el contorno solo se corta en la cara que trae su archivo; en la otra es la orilla de la placa, de referencia
        _contourIsCut = r != null && r.Files.Any(f => f.FileName.Contains("contorno", StringComparison.OrdinalIgnoreCase));
        _clickEnabled = clickEnabled;
        Cursor = clickEnabled ? Cursors.Cross : null;
        _markers = markers;
        _copper = _isolation = _contour = null;
        _drills = null;
        if (r != null)
        {
            _toolMm = Math.Max(0.05, preset?.ToolMm ?? 0.2);
            _contourToolMm = Math.Max(0.2, preset?.ContourToolMm ?? 1.0);
            double minX = 0, minY = 0, maxX = 0, maxY = 0;
            void Grow(double x, double y)
            {
                minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
            }

            _copper = new StreamGeometry { FillRule = FillRule.EvenOdd };
            using (var ctx = _copper.Open())
                foreach (var path in r.Copper)
                {
                    if (path.Count < 3) continue;
                    ctx.BeginFigure(new Point(path[0].x, path[0].y), true, true);
                    for (int i = 1; i < path.Count; i++)
                        ctx.LineTo(new Point(path[i].x, path[i].y), false, false);
                    foreach (var pt in path) Grow(pt.x, pt.y);
                }
            _copper.Freeze();

            _isolation = new StreamGeometry();
            using (var ctx = _isolation.Open())
                foreach (var ring in r.Isolation)
                {
                    if (ring.Count < 2) continue;
                    ctx.BeginFigure(new Point(ring[0].x, ring[0].y), false, true);
                    for (int i = 1; i < ring.Count; i++)
                        ctx.LineTo(new Point(ring[i].x, ring[i].y), true, true);
                }
            _isolation.Freeze();

            if (r.Contour.Count >= 2)
            {
                _contour = new StreamGeometry();
                using (var ctx = _contour.Open())
                {
                    ctx.BeginFigure(new Point(r.Contour[0].x, r.Contour[0].y), false, true);
                    for (int i = 1; i < r.Contour.Count; i++)
                        ctx.LineTo(new Point(r.Contour[i].x, r.Contour[i].y), true, true);
                }
                _contour.Freeze();
                foreach (var pt in r.Contour) Grow(pt.x, pt.y);
            }

            var drills = new GeometryGroup { FillRule = FillRule.Nonzero };
            foreach (var (bit, pts) in r.DrillGroups)
                foreach (var p in pts)
                    drills.Children.Add(new EllipseGeometry(new Point(p.x, p.y), bit / 2, bit / 2));
            drills.Freeze();
            _drills = drills;
            _bounds = new Rect(minX, minY, Math.Max(1, maxX - minX), Math.Max(1, maxY - minY));
        }
        if (refit) Fit();
        InvalidateVisual();
    }

    public void SetTool(double xMm, double yMm, bool visible)
    {
        if (visible == _toolVisible && (!visible || (xMm == _toolX && yMm == _toolY))) return;
        _toolX = xMm; _toolY = yMm; _toolVisible = visible;
        RenderTool();
    }

    public void Fit()
    {
        if (ActualWidth < 10 || ActualHeight < 10) { _pendingFit = true; return; }
        _pendingFit = false;
        _userView = false;
        const double m = 36;
        _scale = Math.Clamp(Math.Min((ActualWidth - 2 * m) / _bounds.Width, (ActualHeight - 2 * m) / _bounds.Height), 0.2, 400);
        _ox = (ActualWidth - (_bounds.Left + _bounds.Right) * _scale) / 2;
        _oy = (ActualHeight + (_bounds.Top + _bounds.Bottom) * _scale) / 2;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        // al cambiar de tamaño (p. ej. cuando aparece la tabla de barrenos) el dibujo se vuelve a centrar
        if (_pendingFit || !_userView)
        {
            Fit();
            RenderTool();
        }
    }

    private Point ToScreen(double x, double y) => new(_ox + x * _scale, _oy - y * _scale);
    private Point ToScreen(Point p) => ToScreen(p.X, p.Y);

    // ---- dibujo ----

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));

        // la geometría está en mm con Y hacia arriba
        dc.PushTransform(new MatrixTransform(_scale, 0, 0, -_scale, _ox, _oy));
        if (_copper != null) dc.DrawGeometry(CopperBrush, null, _copper);
        if (_isolation != null)
            dc.DrawGeometry(null, new Pen(IsoBrush, _toolMm) { LineJoin = PenLineJoin.Round }, _isolation);
        if (_contour != null)
            dc.DrawGeometry(null, new Pen(ContourBrush, _contourIsCut ? _contourToolMm : 1.5 / _scale) { LineJoin = PenLineJoin.Round }, _contour);
        if (_drills != null)
            dc.DrawGeometry(DrillBrush, new Pen(DrillEdgeBrush, 1.0 / _scale), _drills);
        dc.Pop();

        // origen X0 Y0
        var o = ToScreen(0, 0);
        dc.DrawLine(OriginPen, new Point(o.X - 9, o.Y), new Point(o.X + 9, o.Y));
        dc.DrawLine(OriginPen, new Point(o.X, o.Y - 9), new Point(o.X, o.Y + 9));
        DrawLabel(dc, "X0 Y0", new Point(o.X + 6, o.Y + 6), Brushes.White, 11);

        // barrenos de calibración
        double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var mk in _markers)
        {
            var c = ToScreen(mk.At);
            var color = mk.State switch
            {
                CalMarkerState.Current => CurrentColor,
                CalMarkerState.Done => DoneColor,
                CalMarkerState.Bad => BadColor,
                _ => PendingColor,
            };
            var brush = new SolidColorBrush(color);
            double r = Math.Max(9, 1.4 * _scale);
            dc.DrawEllipse(null, new Pen(brush, mk.State == CalMarkerState.Current ? 3.5 : 2.2), c, r, r);
            string text = mk.Number.ToString(CultureInfo.InvariantCulture) + (mk.State == CalMarkerState.Done ? " ✔" : "");
            DrawLabel(dc, text, new Point(c.X + r + 3, c.Y - r - 14), brush, 18, dip);
        }
    }

    private void DrawLabel(DrawingContext dc, string text, Point at, Brush brush, double size, double dip = 0)
    {
        if (dip == 0) dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, LabelFace, size, brush, dip);
        dc.DrawRoundedRectangle(LabelBg, null, new Rect(at.X - 3, at.Y - 1, ft.Width + 6, ft.Height + 2), 3, 3);
        dc.DrawText(ft, at);
    }

    private void RenderTool()
    {
        using var dc = _toolLayer.RenderOpen();
        if (!_toolVisible) return;
        var p = ToScreen(_toolX, _toolY);
        foreach (var pen in new[] { ToolHaloPen, ToolPen })
        {
            dc.DrawLine(pen, new Point(p.X - 14, p.Y), new Point(p.X - 4, p.Y));
            dc.DrawLine(pen, new Point(p.X + 4, p.Y), new Point(p.X + 14, p.Y));
            dc.DrawLine(pen, new Point(p.X, p.Y - 14), new Point(p.X, p.Y - 4));
            dc.DrawLine(pen, new Point(p.X, p.Y + 4), new Point(p.X, p.Y + 14));
        }
        dc.DrawEllipse(null, ToolPen, p, 7, 7);
    }

    private void Redraw()
    {
        InvalidateVisual();
        RenderTool();
    }

    // ---- ratón ----

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var pos = e.GetPosition(this);
        double factor = e.Delta > 0 ? 1.25 : 0.8;
        double ns = Math.Clamp(_scale * factor, 0.2, 400);
        // el punto bajo el cursor se queda en su lugar
        _ox = pos.X - (pos.X - _ox) * ns / _scale;
        _oy = pos.Y - (pos.Y - _oy) * ns / _scale;
        _scale = ns;
        _userView = true;
        Redraw();
        e.Handled = true;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            Fit();
            RenderTool();
            return;
        }
        _dragStart = e.GetPosition(this);
        _dragOx = _ox; _dragOy = _oy;
        _dragged = false;
        CaptureMouse();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragStart is not { } start) return;
        var pos = e.GetPosition(this);
        if (!_dragged && Math.Abs(pos.X - start.X) < 4 && Math.Abs(pos.Y - start.Y) < 4) return;
        _dragged = true;
        _userView = true;
        _ox = _dragOx + pos.X - start.X;
        _oy = _dragOy + pos.Y - start.Y;
        Redraw();
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_dragStart == null) return;
        _dragStart = null;
        ReleaseMouseCapture();
        if (_dragged || !_clickEnabled) return;
        var pos = e.GetPosition(this);
        PointClicked?.Invoke(new Point((pos.X - _ox) / _scale, (_oy - pos.Y) / _scale));
    }
}
