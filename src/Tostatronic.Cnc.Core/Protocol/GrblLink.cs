using Tostatronic.Cnc.Core;
using System.Globalization;
using System.Text;

namespace Tostatronic.Cnc.Core.Protocol;

public enum GrblState { Unknown, Idle, Run, Hold, Jog, Alarm, Door, Check, Home, Sleep }

/// <summary>Reporte de estado de GRBL (respuesta a '?'), ya en mm.</summary>
public readonly record struct GrblStatus(
    GrblState State, int SubState,
    double Mx, double My, double Mz,
    double Wx, double Wy, double Wz,
    int? FeedOverride, int? RapidOverride, bool ProbePin);

/// <summary>Resultado de un sondeo G38: posición de MÁQUINA del contacto (mm) y si hubo contacto.</summary>
public readonly record struct GrblProbeResult(double X, double Y, double Z, bool Success);

/// <summary>GRBL contestó "error:N" a una línea.</summary>
public sealed class GrblErrorException : Exception
{
    public int Code { get; }
    public string Line { get; }
    public GrblErrorException(int code, string line)
        : base((DiagnosticLanguage.English ? $"GRBL rejected \"{line}\": error {code} ({GrblMessages.Error(code)})." : $"GRBL rechazó \"{line}\": error {code} ({GrblMessages.Error(code)})."))
    {
        Code = code;
        Line = line;
    }
}

/// <summary>GRBL entró en alarma mientras se esperaba una respuesta.</summary>
public sealed class GrblAlarmException : Exception
{
    public int Code { get; }
    public GrblAlarmException(int code) : base((DiagnosticLanguage.English ? $"GRBL alarm {code}: {GrblMessages.Alarm(code)}." : $"GRBL en alarma {code}: {GrblMessages.Alarm(code)}.")) => Code = code;
}

/// <summary>GRBL se reinició (mensaje de bienvenida) mientras se esperaba una respuesta.</summary>
public sealed class GrblResetException : Exception
{
    public GrblResetException() : base(DiagnosticLanguage.Text("GRBL se reinició.", "GRBL reset.")) { }
}

public static class GrblMessages
{
    public static string Error(int code) => code switch
    {
        1 => DiagnosticLanguage.Text("falta la letra del comando", "missing command letter"),
        2 => DiagnosticLanguage.Text("número mal escrito", "invalid number format"),
        3 => DiagnosticLanguage.Text("comando '$' no reconocido", "unrecognised '$' command"),
        5 => DiagnosticLanguage.Text("el homing no está habilitado ($22)", "homing is not enabled ($22)"),
        8 => DiagnosticLanguage.Text("ese comando solo se acepta con la máquina en reposo", "command only accepted while machine is idle"),
        9 => DiagnosticLanguage.Text("máquina bloqueada por alarma o paro: desbloquéala", "machine locked by alarm or stop: unlock it"),
        15 => DiagnosticLanguage.Text("el jog se sale del recorrido de la máquina (límites por software)", "jog exceeds machine travel (soft limits)"),
        16 => DiagnosticLanguage.Text("comando de jog no válido", "invalid jog command"),
        20 => DiagnosticLanguage.Text("código G no soportado por GRBL", "G-code not supported by GRBL"),
        22 => DiagnosticLanguage.Text("falta el avance F", "missing feed rate F"),
        24 => DiagnosticLanguage.Text("dos comandos que usan los mismos ejes en la misma línea", "two commands use the same axes on one line"),
        33 => DiagnosticLanguage.Text("arco con radio o destino no válido", "arc with invalid radius or destination"),
        _ => DiagnosticLanguage.Text("ver la tabla de errores de GRBL", "see the GRBL error table"),
    };

    public static string Alarm(int code) => code switch
    {
        1 => DiagnosticLanguage.Text("límite físico (hard limit) activado; la posición se perdió", "physical hard limit triggered; position lost"),
        2 => DiagnosticLanguage.Text("el movimiento se sale del recorrido (límites por software)", "movement exceeds travel (soft limits)"),
        3 => DiagnosticLanguage.Text("reinicio en pleno movimiento; la posición pudo perderse", "reset during motion; position may be lost"),
        4 => DiagnosticLanguage.Text("la sonda ya estaba en contacto antes de bajar", "probe was already in contact before descending"),
        5 => DiagnosticLanguage.Text("la sonda no tocó la placa en el recorrido programado", "probe did not touch the board within the programmed travel"),
        6 => DiagnosticLanguage.Text("homing interrumpido por un reinicio", "homing interrupted by reset"),
        7 => DiagnosticLanguage.Text("homing interrumpido por la puerta de seguridad", "homing interrupted by safety door"),
        8 => DiagnosticLanguage.Text("homing: el interruptor no se liberó", "homing: switch did not release"),
        9 => DiagnosticLanguage.Text("homing: no se encontró el interruptor", "homing: switch not found"),
        _ => DiagnosticLanguage.Text("máquina bloqueada", "machine locked"),
    };
}

/// <summary>
/// Capa de protocolo de GRBL 1.1 sobre el enlace serial: arma las líneas que llegan, manda
/// G-code con control de flujo simple (una línea → se espera su "ok"/"error"), comandos de
/// tiempo real de un byte, y consulta el estado con '?' varias veces por segundo. El "ok" de
/// un movimiento puede tardar minutos (búfer del planeador lleno), así que no hay un timeout
/// fijo por línea: la máquina se da por perdida cuando deja de llegar CUALQUIER dato —los
/// reportes de estado incluidos— durante <see cref="TimeoutMs"/>.
/// </summary>
public sealed class GrblLink : IDisposable
{
    public const byte SoftReset = 0x18;
    public const byte JogCancel = 0x85;
    public const byte FeedHold = (byte)'!';
    public const byte CycleStart = (byte)'~';
    public const byte StatusQuery = (byte)'?';

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly ISerialLink _link;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly StringBuilder _rx = new();
    private readonly object _rxLock = new();
    private readonly object _writeLock = new();
    private volatile TaskCompletionSource<bool>? _pending;
    private string _pendingLine = "";
    private volatile TaskCompletionSource<string>? _welcomeWaiter;
    private volatile TaskCompletionSource<GrblStatus>? _statusWaiter;
    private System.Threading.Timer? _poll;
    private long _lastRxTicks = Environment.TickCount64;
    private double _wcoX, _wcoY, _wcoZ;
    private volatile bool _disposed;

    public GrblLink(ISerialLink link)
    {
        _link = link;
        _link.DataReceived += OnData;
    }

    public ISerialLink Serial => _link;

    /// <summary>Silencio máximo de la máquina antes de darla por perdida (ms).</summary>
    public int TimeoutMs { get; set; } = 2000;

    /// <summary>GRBL reporta en pulgadas ($13=1): los valores se convierten a mm.</summary>
    public bool ReportInches { get; set; }

    public GrblStatus? LastStatus { get; private set; }

    /// <summary>Último [PRB:…] recibido; el que llama lo pone en null antes de sondear.</summary>
    public GrblProbeResult? LastProbe { get; set; }

    public event Action<GrblStatus>? StatusReceived;
    public event Action<int>? AlarmReceived;
    /// <summary>Mensaje de bienvenida: GRBL acaba de arrancar o de reiniciarse.</summary>
    public event Action<string>? WelcomeReceived;
    /// <summary>Línea "$N=valor" de la lista de ajustes.</summary>
    public event Action<int, double>? SettingReceived;
    /// <summary>Mensajes entre corchetes ([MSG:…], [VER:…], [GC:…]…) y cualquier otra línea suelta.</summary>
    public event Action<string>? MessageReceived;
    /// <summary>(texto, esSalida) — todo el tráfico menos las consultas y reportes de estado.</summary>
    public event Action<string, bool>? Traffic;

    // ---- envío ----

    public void SendRealtime(byte b)
    {
        if (_disposed) return;
        if (b != StatusQuery)
            Traffic?.Invoke(b switch
            {
                SoftReset => "[reinicio 0x18]",
                JogCancel => "[cancelar jog 0x85]",
                FeedHold => "!",
                CycleStart => "~",
                _ => $"[0x{b:X2}]",
            }, true);
        try { lock (_writeLock) _link.Write(new[] { b }); }
        catch (Exception) { /* puerto cerrado: lo detecta el flujo normal */ }
    }

    /// <summary>
    /// Manda una línea y espera su "ok". Lanza <see cref="GrblErrorException"/> si GRBL la
    /// rechaza, <see cref="GrblAlarmException"/> / <see cref="GrblResetException"/> si entra en
    /// alarma o se reinicia, y <see cref="MachineTimeoutException"/> si deja de dar señales.
    /// Con <paramref name="watchdog"/> en false se espera sin límite (p. ej. homing, que no
    /// contesta consultas de estado mientras corre).
    /// </summary>
    public async Task SendLineAsync(string line, CancellationToken ct = default, bool watchdog = true)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pendingLine = line;
            _pending = tcs;
            Traffic?.Invoke(line, true);
            Interlocked.Exchange(ref _lastRxTicks, Environment.TickCount64);
            lock (_writeLock) _link.Write(Encoding.ASCII.GetBytes(line + "\n"));
            while (true)
            {
                var done = await Task.WhenAny(tcs.Task, Task.Delay(100, ct)).ConfigureAwait(false);
                if (done == tcs.Task)
                {
                    await tcs.Task.ConfigureAwait(false); // propaga error/alarma/reinicio
                    return;
                }
                ct.ThrowIfCancellationRequested();
                if (watchdog && Environment.TickCount64 - Interlocked.Read(ref _lastRxTicks) > TimeoutMs)
                    throw new MachineTimeoutException();
            }
        }
        finally
        {
            _pending = null;
            try { _gate.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Pide el estado ('?') y devuelve el siguiente reporte que llegue.</summary>
    public async Task<GrblStatus> QueryStatusAsync(CancellationToken ct = default, int timeoutMs = 0)
    {
        var tcs = new TaskCompletionSource<GrblStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        _statusWaiter = tcs;
        SendRealtime(StatusQuery);
        try
        {
            return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs > 0 ? timeoutMs : TimeoutMs), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new MachineTimeoutException();
        }
    }

    /// <summary>Consulta el estado cada <paramref name="periodMs"/> (0 = dejar de consultar).</summary>
    public void SetPolling(int periodMs)
    {
        _poll?.Dispose();
        _poll = null;
        if (periodMs > 0)
            _poll = new System.Threading.Timer(_ => SendRealtime(StatusQuery), null, periodMs, periodMs);
    }

    /// <summary>
    /// Comprueba que al otro lado hay un GRBL: espera el mensaje de bienvenida (un Arduino se
    /// reinicia al abrir el puerto y tarda 1–2 s en arrancar) y, si no llega, pregunta el estado
    /// por si la placa no se reinició. Devuelve el texto de bienvenida ("" si contestó sin
    /// bienvenida) o null si ahí no hay un GRBL.
    /// </summary>
    public async Task<string?> HandshakeAsync(int bootWaitMs = 2500, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _welcomeWaiter = tcs;
        try
        {
            try
            {
                return await tcs.Task.WaitAsync(TimeSpan.FromMilliseconds(bootWaitMs), ct).ConfigureAwait(false);
            }
            catch (TimeoutException) { }
            try
            {
                await QueryStatusAsync(ct, 700).ConfigureAwait(false);
                return tcs.Task.IsCompletedSuccessfully ? tcs.Task.Result : "";
            }
            catch (MachineTimeoutException)
            {
                return tcs.Task.IsCompletedSuccessfully ? tcs.Task.Result : null;
            }
        }
        finally
        {
            _welcomeWaiter = null;
        }
    }

    // ---- recepción ----

    private void OnData(byte[] data)
    {
        Interlocked.Exchange(ref _lastRxTicks, Environment.TickCount64);
        List<string>? lines = null;
        lock (_rxLock)
        {
            foreach (byte b in data)
            {
                if (b == '\n')
                {
                    string line = _rx.ToString().Trim();
                    _rx.Clear();
                    if (line.Length > 0) (lines ??= new List<string>()).Add(line);
                }
                else if (b != '\r' && b < 0x80)
                {
                    if (_rx.Length < 512) _rx.Append((char)b);
                }
            }
        }
        if (lines == null) return;
        foreach (var line in lines)
        {
            try { HandleLine(line); }
            catch (Exception) { /* una línea rara no debe tumbar la lectura */ }
        }
    }

    private void HandleLine(string line)
    {
        if (line[0] == '<')
        {
            if (TryParseStatus(line, out var st))
            {
                LastStatus = st;
                _statusWaiter?.TrySetResult(st);
                StatusReceived?.Invoke(st);
            }
            return;
        }

        Traffic?.Invoke(line, false);

        if (line == "ok")
        {
            _pending?.TrySetResult(true);
        }
        else if (line.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
        {
            int.TryParse(line.AsSpan(6), NumberStyles.Integer, Inv, out int code);
            _pending?.TrySetException(new GrblErrorException(code, _pendingLine));
        }
        else if (line.StartsWith("ALARM:", StringComparison.OrdinalIgnoreCase))
        {
            int.TryParse(line.AsSpan(6), NumberStyles.Integer, Inv, out int code);
            AlarmReceived?.Invoke(code); // primero el estado: quien espera la línea ya lo verá en alarma
            _pending?.TrySetException(new GrblAlarmException(code));
        }
        else if (line.StartsWith("Grbl ", StringComparison.OrdinalIgnoreCase))
        {
            // los ceros de trabajo viven en la EEPROM de GRBL: sobreviven al reinicio
            _pending?.TrySetException(new GrblResetException());
            _welcomeWaiter?.TrySetResult(line);
            WelcomeReceived?.Invoke(line);
        }
        else if (line.StartsWith("[PRB:", StringComparison.OrdinalIgnoreCase))
        {
            // [PRB:x,y,z:1]
            var body = line.Substring(5).TrimEnd(']');
            var parts = body.Split(':');
            if (parts.Length >= 1 && TryParseTriple(parts[0], out double x, out double y, out double z))
                LastProbe = new GrblProbeResult(x, y, z, parts.Length < 2 || parts[1].Trim() == "1");
            MessageReceived?.Invoke(line);
        }
        else if (line[0] == '$' && line.IndexOf('=') is int eq and > 1
                 && int.TryParse(line.AsSpan(1, eq - 1), NumberStyles.Integer, Inv, out int n)
                 && TryParseNumber(line.AsSpan(eq + 1), out double v))
        {
            SettingReceived?.Invoke(n, v);
        }
        else
        {
            MessageReceived?.Invoke(line);
        }
    }

    private static bool TryParseNumber(ReadOnlySpan<char> text, out double value)
    {
        // "$N=valor" puede traer una descripción entre paréntesis en builds viejos
        int end = 0;
        while (end < text.Length && (char.IsDigit(text[end]) || text[end] is '.' or '-' or '+')) end++;
        return double.TryParse(text[..end], NumberStyles.Float, Inv, out value);
    }

    private bool TryParseTriple(string text, out double x, out double y, out double z)
    {
        x = y = z = 0;
        var p = text.Split(',');
        if (p.Length < 3) return false;
        if (!double.TryParse(p[0], NumberStyles.Float, Inv, out x)) return false;
        if (!double.TryParse(p[1], NumberStyles.Float, Inv, out y)) return false;
        if (!double.TryParse(p[2], NumberStyles.Float, Inv, out z)) return false;
        if (ReportInches) { x *= 25.4; y *= 25.4; z *= 25.4; }
        return true;
    }

    /// <summary>&lt;Idle|MPos:0.000,0.000,0.000|FS:0,0|WCO:0.000,0.000,0.000|Ov:100,100,100|Pn:P&gt;</summary>
    private bool TryParseStatus(string line, out GrblStatus status)
    {
        status = default;
        int close = line.IndexOf('>');
        if (close < 2) return false;
        var fields = line.Substring(1, close - 1).Split('|');

        string stateText = fields[0];
        int sub = 0;
        int colon = stateText.IndexOf(':');
        if (colon > 0)
        {
            int.TryParse(stateText.AsSpan(colon + 1), NumberStyles.Integer, Inv, out sub);
            stateText = stateText[..colon];
        }
        var state = Enum.TryParse<GrblState>(stateText, true, out var s) ? s : GrblState.Unknown;

        bool hasM = false, hasW = false, pin = false;
        double mx = 0, my = 0, mz = 0, wx = 0, wy = 0, wz = 0;
        int? fov = null, rov = null;
        for (int i = 1; i < fields.Length; i++)
        {
            string f = fields[i];
            if (f.StartsWith("MPos:", StringComparison.Ordinal))
                hasM = TryParseTriple(f.Substring(5), out mx, out my, out mz);
            else if (f.StartsWith("WPos:", StringComparison.Ordinal))
                hasW = TryParseTriple(f.Substring(5), out wx, out wy, out wz);
            else if (f.StartsWith("WCO:", StringComparison.Ordinal))
            {
                if (TryParseTriple(f.Substring(4), out double ox, out double oy, out double oz))
                {
                    _wcoX = ox; _wcoY = oy; _wcoZ = oz;
                }
            }
            else if (f.StartsWith("Ov:", StringComparison.Ordinal))
            {
                var p = f.Substring(3).Split(',');
                if (p.Length >= 2 && int.TryParse(p[0], out int a) && int.TryParse(p[1], out int b))
                {
                    fov = a; rov = b;
                }
            }
            else if (f.StartsWith("Pn:", StringComparison.Ordinal))
                pin = f.IndexOf('P', 3) >= 0;
        }
        if (hasM) { wx = mx - _wcoX; wy = my - _wcoY; wz = mz - _wcoZ; }
        else if (hasW) { mx = wx + _wcoX; my = wy + _wcoY; mz = wz + _wcoZ; }
        else return false;

        status = new GrblStatus(state, sub, mx, my, mz, wx, wy, wz, fov, rov, pin);
        return true;
    }

    public void Dispose()
    {
        _disposed = true;
        _poll?.Dispose();
        _poll = null;
        _link.DataReceived -= OnData;
        _pending?.TrySetCanceled();
        _gate.Dispose();
    }
}
