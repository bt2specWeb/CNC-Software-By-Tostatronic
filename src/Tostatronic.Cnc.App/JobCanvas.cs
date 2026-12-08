using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Tostatronic.Cnc.Core.GCode;

namespace Tostatronic.Cnc.App;

/// <summary>
/// Vista en vivo del trabajo: dibuja el recorrido del G-code (cortes, rápidos, bajadas en Z),
/// lo ya hecho en otro color, la posición de la herramienta y los puntos de calibración de
/// altura. Mover con arrastrar, zoom con la rueda, doble clic ajusta. Coordenadas en mm de
/// trabajo, Y hacia arriba como en la CNC. La geometría se arma una vez por modelo, en mm, y
/// se dibuja con una transformación; la herramienta va en una capa aparte para no redibujar
/// todo con cada actualización de posición.
/// </summary>
public sealed class JobCanvas : FrameworkElement
{
    private const int Chunk = 2048; // tramos por bloque de geometría "hecha" (los bloques completos se reutilizan)

    private ToolpathModel? _model;
    private StreamGeometry? _cutsGeo;    // todos los cortes (pendientes)
    private StreamGeometry? _rapidsGeo;  // todos los G00 con movimiento XY
    private readonly List<(Point P, int Seg)> _dots = new(); // bajadas/taladros: XY y primer tramo en Z
    private readonly List<StreamGeometry> _doneChunks = new();
    private StreamGeometry? _donePartial;
    private int _done;

    private IReadOnlyList<Point>? _probe;
    private int _probeDone;

    private double _toolX, _toolY;
    private bool _toolVisible;
    private readonly DrawingVisual _toolLayer = new();

    private double _scale = 4;   // px por mm
    private double _ox = 40;     // origen (0,0) en px
    private double _oy = 40;
    private bool _pendingFit;

    private Point? _dragStart;
    private double _dragOx, _dragOy;

    private static readonly Brush BgBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)));
    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x24, 0x27, 0x2E)), 1));
    private static readonly Pen AxisPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x4A, 0x4F, 0x57)), 1));
    private static readonly Pen OriginPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x4F, 0xC3, 0xF7)), 1.5));
    private static readonly Color CutColor = Color.FromRgb(0x4F, 0x8F, 0xD8);
    private static readonly Color DoneColor = Color.FromRgb(0x7B, 0xC6, 0x7E);
    private static readonly Color RapidColor = Color.FromRgb(0x6A, 0x6F, 0x7A);
    private static readonly Brush DotBrush = Freeze(new SolidColorBrush(CutColor));
    private static readonly Brush DotDoneBrush = Freeze(new SolidColorBrush(DoneColor));
    private static readonly Pen ProbePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x9A, 0x9B, 0xA6)), 1.2));
    private static readonly Brush ProbeDoneBrush = Freeze(new SolidColorBrush(DoneColor));
    private static readonly Pen ToolPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xFF, 0xB7, 0x4D)), 2));
    private static readonly Pen ToolHaloPen = Freeze(new Pen(new SolidColorBrush(Color.FromArgb(0xC0, 0x10, 0x12, 0x16)), 4));
    private static readonly Brush HintBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x9A, 0x9B, 0xA6)));
    private static readonly Typeface HintFace = new("Segoe UI");

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }

    public JobCanvas()
    {
        ClipToBounds = true;
        Focusable = true;
        AddVisualChild(_toolLayer);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) =>
        index == 0 ? _toolLayer : throw new ArgumentOutOfRangeException(nameof(index));

    // ---- API ----

    /// <summary>Cambia el programa mostrado (null = ninguno). Reinicia el progreso y ajusta la vista.</summary>
    public void SetModel(ToolpathModel? model)
    {
        _model = model;
        _dots.Clear();
        _doneChunks.Clear();
        _donePartial = null;
        _done = 0;
        _cutsGeo = _rapidsGeo = null;
        if (model != null && !model.IsEmpty)
        {
            var segs = model.Segments;
            _cutsGeo = BuildGeo(segs, 0, segs.Count, rapid: false);
            _rapidsGeo = BuildGeo(segs, 0, segs.Count, rapid: true);
            double lx = double.NaN, ly = double.NaN;
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                if (!s.IsPureZ) continue;
                if (s.X0 == lx && s.Y0 == ly) continue; // misma XY que el anterior en Z (bajar/taladrar/subir)
                lx = s.X0; ly = s.Y0;
                _dots.Add((new Point(s.X0, s.Y0), i));
            }
        }
        Fit();
        InvalidateVisual();
    }

    /// <summary>Tramos [0, done) se dibujan como hechos.</summary>
    public void SetProgress(int doneSegmentCount)
    {
        int total = _model?.Segments.Count ?? 0;
        int done = Math.Clamp(doneSegmentCount, 0, total);
        if (done == _done) return;
        _done = done;
        if (_model != null)
        {
            int full = done / Chunk;
            if (_doneChunks.Count > full) _doneChunks.RemoveRange(full, _doneChunks.Count - full);
            while (_doneChunks.Count < full)
            {
                int k = _doneChunks.Count;
                _doneChunks.Add(BuildGeo(_model.Segments, k * Chunk, (k + 1) * Chunk, rapid: false));
            }
            _donePartial = done > full * Chunk ? BuildGeo(_model.Segments, full * Chunk, done, rapid: false) : null;
        }
        InvalidateVisual();
    }

    /// <summary>Posición de la herramienta en mm de trabajo.</summary>
    public void SetTool(double xMm, double yMm, bool visible)
    {
        if (visible == _toolVisible && (!visible || (xMm == _toolX && yMm == _toolY))) return;
        _toolX = xMm; _toolY = yMm; _toolVisible = visible;
        RenderTool();
    }

    /// <summary>Puntos de calibración de altura (mm); los primeros doneCount ya medidos.</summary>
    public void SetProbePoints(IReadOnlyList<Point>? pointsMm, int doneCount)
    {
        if (ReferenceEquals(pointsMm, _probe) && doneCount == _probeDone) return;
        _probe = pointsMm;
        _probeDone = doneCount;
        InvalidateVisual();
    }

    public void Fit()
    {
        if (ActualWidth < 10 || ActualHeight < 10) { _pendingFit = true; return; }
        _pendingFit = false;
        if (_model == null || _model.IsEmpty) return;
        double x0 = _model.MinX, y0 = _model.MinY, x1 = _model.MaxX, y1 = _model.MaxY;
        const double m = 30;
        _scale = Math.Clamp(Math.Min((ActualWidth - 2 * m) / Math.Max(5, x1 - x0), (ActualHeight - 2 * m) / Math.Max(5, y1 - y0)), 0.2, 400);
        _ox = (ActualWidth - (x0 + x1) * _scale) / 2;
        _oy = (ActualHeight + (y0 + y1) * _scale) / 2;
        InvalidateVisual();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if ((_pendingFit || sizeInfo.PreviousSize.Width < 10) && sizeInfo.NewSize.Width >= 10 && sizeInfo.NewSize.Height >= 10)
            Fit();
    }

    // ---- vista ----

    private Point ToScreen(double x, double y) => new(_ox + x * _scale, _oy - y * _scale);
    private Point ToWorld(Point s) => new((s.X - _ox) / _scale, (_oy - s.Y) / _scale);

    /// <summary>Geometría en mm de los tramos [from, to): cortes (rapid=false) o rápidos; sin los de solo Z.</summary>
    private static StreamGeometry BuildGeo(IReadOnlyList<ToolpathSegment> segs, int from, int to, bool rapid)
    {
        to = Math.Min(to, segs.Count);
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            double lx = double.NaN, ly = double.NaN;
            for (int i = from; i < to; i++)
            {
                var s = segs[i];
                if (s.Rapid != rapid || s.IsPureZ) continue;
                if (s.X0 != lx || s.Y0 != ly)
                    ctx.BeginFigure(new Point(s.X0, s.Y0), false, false);
                ctx.LineTo(new Point(s.X1, s.Y1), true, true);
                lx = s.X1; ly = s.Y1;
            }
        }
        g.Freeze();
        return g;
    }

    private static Pen MakePen(Color c, double width, DashStyle? dash = null)
    {
        var p = new Pen(Freeze(new SolidColorBrush(c)), width)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        if (dash != null) { p.DashStyle = dash; p.DashCap = PenLineCap.Flat; }
        return Freeze(p);
    }

    // ---- dibujo ----

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(BgBrush, null, new Rect(0, 0, w, h)); // pintado: así recibe el ratón

        // rejilla cada 10 mm (50 mm si queda muy apretada) y ejes
        double step = 10 * _scale < 6 ? 50 : 10;
        var wTopLeft = ToWorld(new Point(0, 0));
        var wBottomRight = ToWorld(new Point(w, h));
        for (double x = Math.Floor(wTopLeft.X / step) * step; x <= wBottomRight.X; x += step)
        {
            double sx = Math.Round(_ox + x * _scale) + 0.5;
            dc.DrawLine(GridPen, new Point(sx, 0), new Point(sx, h));
        }
        for (double y = Math.Floor(wBottomRight.Y / step) * step; y <= wTopLeft.Y; y += step)
        {
            double sy = Math.Round(_oy - y * _scale) + 0.5;
            dc.DrawLine(GridPen, new Point(0, sy), new Point(w, sy));
        }
        dc.DrawLine(AxisPen, new Point(Math.Round(_ox) + 0.5, 0), new Point(Math.Round(_ox) + 0.5, h));
        dc.DrawLine(AxisPen, new Point(0, Math.Round(_oy) + 0.5), new Point(w, Math.Round(_oy) + 0.5));

        if (_model == null || _model.IsEmpty)
        {
            double dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var ft = new FormattedText(Ui.Text("Carga un G-code para ver la trayectoria", "Load G-code to view the toolpath"), CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, HintFace, 14, HintBrush, dip);
            dc.DrawText(ft, new Point((w - ft.Width) / 2, (h - ft.Height) / 2));
        }
        else
        {
            // trayectoria en mm con la transformación de la vista; grosores compensados por la escala
            double px = 1 / _scale;
            dc.PushTransform(new MatrixTransform(_scale, 0, 0, -_scale, _ox, _oy));
            if (_rapidsGeo != null)
                dc.DrawGeometry(null, MakePen(RapidColor, 1 * px, new DashStyle(new[] { 4.0, 4.0 }, 0)), _rapidsGeo);
            if (_cutsGeo != null)
                dc.DrawGeometry(null, MakePen(CutColor, 1.5 * px), _cutsGeo);
            if (_doneChunks.Count > 0 || _donePartial != null)
            {
                var donePen = MakePen(DoneColor, 2.5 * px);
                foreach (var g in _doneChunks) dc.DrawGeometry(null, donePen, g);
                if (_donePartial != null) dc.DrawGeometry(null, donePen, _donePartial);
            }
            dc.Pop();

            // bajadas en Z / taladros como puntos (solo los visibles)
            foreach (var (p, seg) in _dots)
            {
                var s = ToScreen(p.X, p.Y);
                if (s.X < -5 || s.Y < -5 || s.X > w + 5 || s.Y > h + 5) continue;
                dc.DrawEllipse(seg < _done ? DotDoneBrush : DotBrush, null, s, 2.5, 2.5);
            }
        }

        // cruz del origen
        var o = ToScreen(0, 0);
        dc.DrawLine(OriginPen, new Point(o.X - 8, o.Y), new Point(o.X + 8, o.Y));
        dc.DrawLine(OriginPen, new Point(o.X, o.Y - 8), new Point(o.X, o.Y + 8));

        // puntos de calibración de altura
        if (_probe != null)
        {
            for (int i = 0; i < _probe.Count; i++)
            {
                var s = ToScreen(_probe[i].X, _probe[i].Y);
                if (s.X < -5 || s.Y < -5 || s.X > w + 5 || s.Y > h + 5) continue;
                if (i < _probeDone) dc.DrawEllipse(ProbeDoneBrush, null, s, 3.5, 3.5);
                else dc.DrawEllipse(null, ProbePen, s, 3, 3);
            }
        }

        RenderTool(); // la capa de la herramienta depende de la vista
    }

    /// <summary>Redibuja solo la capa de la herramienta (cruz + círculo), encima de todo.</summary>
    private void RenderTool()
    {
        using var dc = _toolLayer.RenderOpen();
        if (!_toolVisible) return;
        var c = ToScreen(_toolX, _toolY);
        foreach (var pen in new[] { ToolHaloPen, ToolPen })
        {
            dc.DrawEllipse(null, pen, c, 7, 7);
            dc.DrawLine(pen, new Point(c.X - 13, c.Y), new Point(c.X - 4, c.Y));
            dc.DrawLine(pen, new Point(c.X + 4, c.Y), new Point(c.X + 13, c.Y));
            dc.DrawLine(pen, new Point(c.X, c.Y - 13), new Point(c.X, c.Y - 4));
            dc.DrawLine(pen, new Point(c.X, c.Y + 4), new Point(c.X, c.Y + 13));
        }
    }

    // ---- interacción: arrastrar mueve, rueda hace zoom, doble clic ajusta ----

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Left) return;
        if (e.ClickCount == 2) { Fit(); return; }
        Focus();
        CaptureMouse();
        _dragStart = e.GetPosition(this);
        _dragOx = _ox; _dragOy = _oy;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_dragStart is not { } ds) return;
        var s = e.GetPosition(this);
        _ox = _dragOx + (s.X - ds.X);
        _oy = _dragOy + (s.Y - ds.Y);
        InvalidateVisual();
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != MouseButton.Left || _dragStart == null) return;
        _dragStart = null;
        ReleaseMouseCapture();
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        _dragStart = null;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        var s = e.GetPosition(this);
        var wpt = ToWorld(s);
        double k = e.Delta > 0 ? 1.2 : 1 / 1.2;
        _scale = Math.Clamp(_scale * k, 0.2, 400);
        _ox = s.X - wpt.X * _scale;
        _oy = s.Y + wpt.Y * _scale;
        InvalidateVisual();
        e.Handled = true;
    }
}
