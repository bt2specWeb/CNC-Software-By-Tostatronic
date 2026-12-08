using Tostatronic.Cnc.Core;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Tostatronic.Cnc.Core.Motion;

namespace Tostatronic.Cnc.Core.Protocol;

/// <summary>
/// Firmware GRBL 1.1 falso para trabajar sin la CNC: entiende el subconjunto que usa la
/// aplicación (G0/G1/G2/G3, G4, G10 L2/L20, G38.2/G38.3, G53, G90/G91, M3/M5, jog "$J=",
/// "$$", "$I", "$X", consultas '?', pausa '!' / '~', reinicio 0x18, cancelar jog 0x85 y
/// porcentajes de avance), mueve la posición a la velocidad programada, tiene un búfer de
/// planeador de 15 bloques (el "ok" se retiene cuando está lleno) y simula la sonda de Z
/// contra una superficie configurable.
/// </summary>
public sealed class SimulatedGrbl : ISerialLink
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const int PlannerBlocks = 15;

    private sealed record Block(double X, double Y, double Z, double Feed, bool Rapid, bool Jog);

    private readonly object _lock = new();
    private readonly Queue<Block> _queue = new();
    private Block? _current;
    private Channel<string> _lines = Channel.CreateUnbounded<string>();
    private readonly StringBuilder _rx = new();
    private CancellationTokenSource? _cts;
    private int _epoch;                // cambia con cada reinicio: aborta la línea en proceso

    // posición de máquina (mm) y la última posición planeada
    private double _mx, _my, _mz;
    private double _px, _py, _pz;
    private double _wcoX, _wcoY, _wcoZ;
    private bool _absolute = true;
    private int _motion;               // 0 = G0, 1 = G1, 2/3 = arcos
    private double _feed;
    private bool _locked;
    private bool _hold;
    private int _feedOv = 100, _rapidOv = 100;

    public string Name => "Simulador GRBL";
    public bool IsOpen { get; private set; }
    public event Action<byte[]>? DataReceived;

    /// <summary>Los movimientos se completan al instante (pruebas).</summary>
    public bool Instant { get; set; }

    /// <summary>Multiplicador de velocidad del movimiento simulado (1 = tiempo real).</summary>
    public double SpeedFactor { get; set; } = 1.0;

    /// <summary>Arranca en alarma, como una máquina con homing habilitado ($22=1).</summary>
    public bool StartLocked { get; set; }

    /// <summary>Si es true la máquina deja de contestar (simula el cuelgue del USB).</summary>
    public bool Silent { get; set; }

    /// <summary>Superficie de la "placa" en mm de máquina: z = f(x, y). null = la sonda nunca toca.</summary>
    public Func<double, double, double>? SurfaceZMm { get; set; }

    public double RapidMmMin { get; set; } = 1500;
    public double MaxRpm { get; set; } = 1000;

    public bool SpindleOn { get; private set; }
    public double SpindleRpm { get; private set; }
    public double MachineX { get { lock (_lock) return _mx; } }
    public double MachineY { get { lock (_lock) return _my; } }
    public double MachineZ { get { lock (_lock) return _mz; } }
    public double WorkX { get { lock (_lock) return _mx - _wcoX; } }
    public double WorkY { get { lock (_lock) return _my - _wcoY; } }
    public double WorkZ { get { lock (_lock) return _mz - _wcoZ; } }
    public int FeedOverride => _feedOv;

    /// <summary>Todas las líneas recibidas (para las pruebas).</summary>
    public List<string> ReceivedLines { get; } = new();

    /// <summary>Z de trabajo más baja alcanzada con el husillo encendido (para verificar la compensación).</summary>
    public List<(double X, double Y, double Z)> CutTrace { get; } = new();

    public void Open()
    {
        if (IsOpen) return;
        IsOpen = true;
        _cts = new CancellationTokenSource();
        _locked = StartLocked;
        var ct = _cts.Token;
        _ = Task.Run(() => LineWorkerAsync(ct));
        _ = Task.Run(() => MotionWorkerAsync(ct));
        _ = Task.Run(async () =>
        {
            // como un Arduino: tarda un momento en arrancar tras abrir el puerto
            try { await Task.Delay(Instant ? 5 : 150, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
            SendWelcome();
        });
    }

    public void Close()
    {
        if (!IsOpen) return;
        IsOpen = false;
        _cts?.Cancel();
    }

    public void Dispose() => Close();

    private void Respond(string line)
    {
        if (Silent || !IsOpen) return;
        DataReceived?.Invoke(Encoding.ASCII.GetBytes(line + "\r\n"));
    }

    private void SendWelcome()
    {
        Respond("");
        Respond("Grbl 1.1h ['$' for help]");
        if (_locked) Respond("[MSG:'$H'|'$X' to unlock]");
    }

    // ---- entrada ----

    public void Write(byte[] data)
    {
        if (!IsOpen) throw new InvalidOperationException(DiagnosticLanguage.Text("Simulador no abierto.", "Simulator not open."));
        foreach (byte b in data)
        {
            switch (b)
            {
                case (byte)'?': Respond(StatusReport()); break;
                case (byte)'!':
                    lock (_lock)
                    {
                        // en jog la pausa cancela el jog; en cualquier otro estado GRBL queda en Hold
                        if (_current is { Jog: true } || _queue.Any(q => q.Jog))
                        {
                            _queue.Clear();
                            _current = null;
                            _px = _mx; _py = _my; _pz = _mz;
                        }
                        else if (!_locked) _hold = true;
                    }
                    break;
                case (byte)'~': lock (_lock) _hold = false; break;
                case 0x18: Reset(); break;
                case 0x85:
                    lock (_lock)
                    {
                        if (_current is { Jog: true } || _queue.Any(q => q.Jog))
                        {
                            _queue.Clear();
                            _current = null;
                            _px = _mx; _py = _my; _pz = _mz;
                        }
                    }
                    break;
                case 0x90: _feedOv = 100; break;
                case 0x91: _feedOv = Math.Min(200, _feedOv + 10); break;
                case 0x92: _feedOv = Math.Max(10, _feedOv - 10); break;
                case 0x93: _feedOv = Math.Min(200, _feedOv + 1); break;
                case 0x94: _feedOv = Math.Max(10, _feedOv - 1); break;
                case 0x95: _rapidOv = 100; break;
                case 0x96: _rapidOv = 50; break;
                case 0x97: _rapidOv = 25; break;
                case (byte)'\n':
                {
                    string line;
                    lock (_rx) { line = _rx.ToString(); _rx.Clear(); }
                    _lines.Writer.TryWrite(line);
                    break;
                }
                case (byte)'\r': break;
                default:
                    if (b < 0x80) lock (_rx) _rx.Append((char)b);
                    break;
            }
        }
    }

    private void Reset()
    {
        lock (_lock)
        {
            _epoch++;
            _queue.Clear();
            _current = null;
            _hold = false;
            _px = _mx; _py = _my; _pz = _mz;
            _absolute = true;
            _motion = 0;
            _feed = 0;
            _feedOv = _rapidOv = 100;
            SpindleOn = false;
            SpindleRpm = 0;
            if (StartLocked) _locked = true;
            // las líneas que aún no se procesan se descartan, como el búfer serial de GRBL
            var old = _lines;
            _lines = Channel.CreateUnbounded<string>();
            old.Writer.TryComplete();
        }
        lock (_rx) _rx.Clear();
        SendWelcome();
    }

    private string StatusReport()
    {
        lock (_lock)
        {
            string state =
                _locked ? "Alarm" :
                _hold ? "Hold:0" :
                _current != null || _queue.Count > 0
                    ? ((_current ?? _queue.Peek()).Jog ? "Jog" : "Run")
                    : "Idle";
            bool pin = SurfaceZMm != null && _mz <= SurfaceZMm(_mx, _my) + 1e-9;
            return string.Create(Inv,
                $"<{state}|MPos:{_mx:F3},{_my:F3},{_mz:F3}|FS:0,{SpindleRpm:F0}|WCO:{_wcoX:F3},{_wcoY:F3},{_wcoZ:F3}|Ov:{_feedOv},{_rapidOv},100{(pin ? "|Pn:P" : "")}>");
        }
    }

    // ---- ejecución de movimiento ----

    private async Task MotionWorkerAsync(CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        double last = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(4, ct).ConfigureAwait(false);
                double now = sw.Elapsed.TotalSeconds;
                double dt = now - last;
                last = now;
                lock (_lock)
                {
                    if (_hold) continue;
                    double budget = dt * SpeedFactor; // segundos de máquina por avanzar
                    while (budget > 1e-9)
                    {
                        if (_current == null)
                        {
                            if (_queue.Count == 0) break;
                            _current = _queue.Dequeue();
                        }
                        budget = Advance(_current, budget, out bool done);
                        if (done) _current = null;
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Avanza el bloque durante <paramref name="seconds"/>; devuelve el tiempo que sobró.</summary>
    private double Advance(Block b, double seconds, out bool done)
    {
        double dx = b.X - _mx, dy = b.Y - _my, dz = b.Z - _mz;
        double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        double speed = b.Rapid ? RapidMmMin * _rapidOv / 100.0
            : b.Jog ? b.Feed
            : b.Feed * _feedOv / 100.0;
        speed = Math.Max(speed, 1.0) / 60.0; // mm/s
        if (Instant || dist <= speed * seconds)
        {
            _mx = b.X; _my = b.Y; _mz = b.Z;
            done = true;
            Trace();
            return Instant ? seconds : seconds - dist / speed;
        }
        double t = speed * seconds / dist;
        _mx += dx * t; _my += dy * t; _mz += dz * t;
        done = false;
        return 0;
    }

    private void Trace()
    {
        if (SpindleOn && CutTrace.Count < 200000)
            CutTrace.Add((_mx - _wcoX, _my - _wcoY, _mz - _wcoZ));
    }

    private bool MotionIdle()
    {
        lock (_lock) return _current == null && _queue.Count == 0;
    }

    private async Task<bool> WaitAsync(Func<bool> condition, int epoch, CancellationToken ct)
    {
        while (!condition())
        {
            if (epoch != _epoch) return false;
            await Task.Delay(2, ct).ConfigureAwait(false);
        }
        return epoch == _epoch;
    }

    /// <summary>Encola un bloque (en modo instantáneo lo ejecuta ya). false si hubo un reinicio.</summary>
    private async Task<bool> EnqueueAsync(Block b, int epoch, CancellationToken ct)
    {
        if (Instant)
        {
            lock (_lock)
            {
                if (epoch != _epoch) return false;
                _mx = b.X; _my = b.Y; _mz = b.Z;
                _px = b.X; _py = b.Y; _pz = b.Z;
                Trace();
            }
            return true;
        }
        if (!await WaitAsync(() => { lock (_lock) return _queue.Count < PlannerBlocks; }, epoch, ct).ConfigureAwait(false))
            return false;
        lock (_lock)
        {
            if (epoch != _epoch) return false;
            _queue.Enqueue(b);
            _px = b.X; _py = b.Y; _pz = b.Z;
        }
        return true;
    }

    // ---- intérprete de líneas ----

    private async Task LineWorkerAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var reader = _lines.Reader;
                while (await reader.WaitToReadAsync(ct).ConfigureAwait(false))
                {
                    while (reader.TryRead(out var raw))
                    {
                        if (Silent) continue;
                        int epoch = _epoch;
                        string? reply;
                        try { reply = await ExecuteAsync(raw, epoch, ct).ConfigureAwait(false); }
                        catch (FormatException) { reply = "error:2"; }
                        if (reply != null && epoch == _epoch)
                            Respond(reply);
                    }
                }
                // el canal se cerró por un reinicio: seguir con el nuevo
                await Task.Delay(1, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private static Dictionary<char, List<double>> Words(string s)
    {
        var words = new Dictionary<char, List<double>>();
        int i = 0;
        while (i < s.Length)
        {
            char letter = s[i++];
            if (!char.IsLetter(letter)) throw new FormatException();
            int start = i;
            while (i < s.Length && (char.IsDigit(s[i]) || s[i] is '.' or '-' or '+')) i++;
            if (i == start) throw new FormatException();
            double v = double.Parse(s.AsSpan(start, i - start), NumberStyles.Float, Inv);
            if (!words.TryGetValue(letter, out var list)) words[letter] = list = new List<double>();
            list.Add(v);
        }
        return words;
    }

    private static string Clean(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        bool comment = false;
        foreach (char c in raw)
        {
            if (c == '(') comment = true;
            else if (c == ')') comment = false;
            else if (c == ';') break;
            else if (!comment && !char.IsWhiteSpace(c)) sb.Append(char.ToUpperInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>Ejecuta una línea y devuelve la respuesta ("ok" / "error:N"), o null si un reinicio la abortó.</summary>
    private async Task<string?> ExecuteAsync(string raw, int epoch, CancellationToken ct)
    {
        string s = Clean(raw);
        lock (ReceivedLines) ReceivedLines.Add(s);
        if (s.Length == 0) return "ok";

        if (s[0] == '$')
        {
            if (s == "$$")
            {
                foreach (var line in new[]
                {
                    "$10=1", "$13=0", "$20=0", "$21=0", "$22=" + (StartLocked ? "1" : "0"),
                    "$30=" + MaxRpm.ToString("0", Inv), "$31=0", "$32=0",
                    "$110=1500.000", "$111=1500.000", "$112=600.000",
                    "$130=300.000", "$131=180.000", "$132=45.000",
                })
                    Respond(line);
                return "ok";
            }
            if (s == "$I")
            {
                Respond("[VER:1.1h.SIM:]");
                Respond("[OPT:V,15,128]");
                return "ok";
            }
            if (s == "$X")
            {
                if (_locked)
                {
                    _locked = false;
                    Respond("[MSG:Caution: Unlocked]");
                }
                return "ok";
            }
            if (s == "$H") return "error:5";
            if (s.StartsWith("$J=", StringComparison.Ordinal))
            {
                if (_locked) return "error:9";
                bool busyWithProgram;
                lock (_lock) busyWithProgram = (_current is { Jog: false }) || _queue.Any(q => !q.Jog) || _hold;
                if (busyWithProgram) return "error:8";
                var w = Words(s.Substring(3));
                if (!w.TryGetValue('F', out var f)) return "error:22";
                bool abs = _absolute, machine = false;
                if (w.TryGetValue('G', out var gs))
                    foreach (double g in gs)
                    {
                        if (g == 90) abs = true;
                        else if (g == 91) abs = false;
                        else if (g == 53) machine = true;
                        else if (g != 21) return "error:16";
                    }
                var (x, y, z) = Target(w, abs, machine);
                return await EnqueueAsync(new Block(x, y, z, f[^1], false, true), epoch, ct).ConfigureAwait(false) ? "ok" : null;
            }
            return "error:3";
        }

        if (_locked) return "error:9";

        var words = Words(s);
        bool machineCoords = false, probe = false, probeNoError = false, dwell = false, g10 = false;
        int? motion = null;
        if (words.TryGetValue('G', out var gcodes))
        {
            foreach (double g in gcodes)
            {
                switch (g)
                {
                    case 0: case 1: case 2: case 3: motion = (int)g; break;
                    case 4: dwell = true; break;
                    case 10: g10 = true; break;
                    case 17: case 21: case 54: case 94: case 40: case 49: case 80: break;
                    case 38.2: probe = true; break;
                    case 38.3: probe = true; probeNoError = true; break;
                    case 53: machineCoords = true; break;
                    case 90: _absolute = true; break;
                    case 91: _absolute = false; break;
                    default: return "error:20";
                }
            }
        }
        if (words.TryGetValue('F', out var feeds)) _feed = feeds[^1];
        if (words.TryGetValue('S', out var speeds)) SpindleRpm = SpindleOn ? speeds[^1] : SpindleRpm;

        if (words.TryGetValue('M', out var mcodes))
        {
            foreach (double m in mcodes)
            {
                switch (m)
                {
                    case 3: case 4:
                        if (!await WaitAsync(MotionIdle, epoch, ct).ConfigureAwait(false)) return null;
                        SpindleOn = true;
                        SpindleRpm = speeds != null ? speeds[^1] : 0;
                        break;
                    case 5:
                        if (!await WaitAsync(MotionIdle, epoch, ct).ConfigureAwait(false)) return null;
                        SpindleOn = false;
                        SpindleRpm = 0;
                        break;
                    case 0: case 2: case 30: case 8: case 9: break;
                    default: return "error:20";
                }
            }
        }

        if (dwell)
        {
            if (!await WaitAsync(MotionIdle, epoch, ct).ConfigureAwait(false)) return null;
            double p = words.TryGetValue('P', out var ps) ? ps[^1] : 0;
            if (!Instant && p > 0)
                await Task.Delay(TimeSpan.FromSeconds(p / Math.Max(SpeedFactor, 0.01)), ct).ConfigureAwait(false);
            return epoch == _epoch ? "ok" : null;
        }

        if (g10)
        {
            if (!await WaitAsync(MotionIdle, epoch, ct).ConfigureAwait(false)) return null;
            double l = words.TryGetValue('L', out var ls) ? ls[^1] : 0;
            lock (_lock)
            {
                if (l == 20)
                {
                    if (words.TryGetValue('X', out var v)) _wcoX = _mx - v[^1];
                    if (words.TryGetValue('Y', out v)) _wcoY = _my - v[^1];
                    if (words.TryGetValue('Z', out v)) _wcoZ = _mz - v[^1];
                }
                else if (l == 2)
                {
                    if (words.TryGetValue('X', out var v)) _wcoX = v[^1];
                    if (words.TryGetValue('Y', out v)) _wcoY = v[^1];
                    if (words.TryGetValue('Z', out v)) _wcoZ = v[^1];
                }
                else return "error:20";
            }
            return "ok";
        }

        bool hasAxis = words.ContainsKey('X') || words.ContainsKey('Y') || words.ContainsKey('Z');

        if (probe)
        {
            if (!hasAxis) return "error:26";
            if (_feed <= 0) return "error:22";
            if (!await WaitAsync(MotionIdle, epoch, ct).ConfigureAwait(false)) return null;
            return await ProbeAsync(words, probeNoError, epoch, ct).ConfigureAwait(false);
        }

        if (motion is int mm) _motion = mm;
        if (!hasAxis) return "ok";

        if (_motion != 0 && _feed <= 0) return "error:22";
        var (tx, ty, tz) = Target(words, _absolute, machineCoords);
        if (_motion is 2 or 3)
        {
            if (!words.ContainsKey('I') && !words.ContainsKey('J')) return "error:33";
            double i = words.TryGetValue('I', out var iv) ? iv[^1] : 0;
            double j = words.TryGetValue('J', out var jv) ? jv[^1] : 0;
            double sx, sy, sz;
            lock (_lock) { sx = _px; sy = _py; sz = _pz; }
            var pts = ArcTessellator.Tessellate(sx, sy, tx, ty, i, j, _motion == 2, 0.01).ToList();
            for (int k = 0; k < pts.Count; k++)
            {
                double zk = sz + (tz - sz) * (k + 1) / pts.Count;
                if (!await EnqueueAsync(new Block(pts[k].X, pts[k].Y, zk, _feed, false, false), epoch, ct).ConfigureAwait(false))
                    return null;
            }
            return "ok";
        }
        return await EnqueueAsync(new Block(tx, ty, tz, _feed, _motion == 0, false), epoch, ct).ConfigureAwait(false) ? "ok" : null;
    }

    /// <summary>Destino en coordenadas de máquina a partir de las palabras X/Y/Z de la línea.</summary>
    private (double X, double Y, double Z) Target(Dictionary<char, List<double>> w, bool absolute, bool machine)
    {
        lock (_lock)
        {
            double x = _px, y = _py, z = _pz;
            if (w.TryGetValue('X', out var v)) x = machine ? v[^1] : absolute ? v[^1] + _wcoX : _px + v[^1];
            if (w.TryGetValue('Y', out v)) y = machine ? v[^1] : absolute ? v[^1] + _wcoY : _py + v[^1];
            if (w.TryGetValue('Z', out v)) z = machine ? v[^1] : absolute ? v[^1] + _wcoZ : _pz + v[^1];
            return (x, y, z);
        }
    }

    private async Task<string?> ProbeAsync(Dictionary<char, List<double>> words, bool noError, int epoch, CancellationToken ct)
    {
        var (tx, ty, tz) = Target(words, _absolute, false);
        double Surface() => SurfaceZMm != null ? SurfaceZMm(_mx, _my) : double.NegativeInfinity;

        lock (_lock)
        {
            if (_mz <= Surface() + 1e-9)
            {
                _locked = true;
                Respond("ALARM:4");
                return "ok";
            }
        }

        bool touched = false;
        var sw = Stopwatch.StartNew();
        double last = 0;
        while (true)
        {
            if (epoch != _epoch) return null;
            double dt;
            if (Instant) dt = double.MaxValue;
            else
            {
                await Task.Delay(3, ct).ConfigureAwait(false);
                double now = sw.Elapsed.TotalSeconds;
                dt = (now - last) * SpeedFactor;
                last = now;
            }
            bool finished;
            lock (_lock)
            {
                if (_hold) continue;
                double dx = tx - _mx, dy = ty - _my, dz = tz - _mz;
                double dist = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                double step = Instant ? dist : Math.Min(dist, _feed / 60.0 * dt);
                finished = step >= dist - 1e-12;
                if (dist > 1e-12)
                {
                    double t = step / dist;
                    double nx = _mx + dx * t, ny = _my + dy * t, nz = _mz + dz * t;
                    double surf = SurfaceZMm != null ? SurfaceZMm(nx, ny) : double.NegativeInfinity;
                    if (nz <= surf)
                    {
                        // el contacto ocurre al cruzar la superficie (los sondeos de la app son solo en Z)
                        nz = surf;
                        touched = true;
                    }
                    _mx = nx; _my = ny; _mz = nz;
                    _px = nx; _py = ny; _pz = nz;
                }
            }
            if (touched || finished) break;
        }

        string pos;
        lock (_lock) pos = string.Create(Inv, $"{_mx:F3},{_my:F3},{_mz:F3}");
        if (touched)
        {
            Respond($"[PRB:{pos}:1]");
            return "ok";
        }
        if (noError)
        {
            Respond($"[PRB:{pos}:0]");
            return "ok";
        }
        _locked = true;
        Respond("ALARM:5");
        return "ok";
    }
}
